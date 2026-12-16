using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiAssistantVerification;

static class Docker
{
    public static async Task<(int ExitCode, string Output)> RunAsync(
        IEnumerable<string> arguments,
        TimeSpan timeout,
        bool includeStderr = true)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start docker.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"docker {string.Join(' ', start.ArgumentList)} timed out.");
        }

        var output = await stdout;
        if (includeStderr)
        {
            var error = await stderr;
            if (error.Length > 0) output = output.Length == 0 ? error : output + error;
        }
        return (process.ExitCode, output);
    }

    public static async Task<StackInfo> InspectStackAsync(string aiContainer)
    {
        var (code, output) = await RunAsync(
            ["inspect", "--format", "{{json .Config.Env}}", aiContainer],
            TimeSpan.FromSeconds(30),
            includeStderr: false);
        if (code != 0) throw new InvalidOperationException($"docker inspect failed for {aiContainer}.");

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in JsonSerializer.Deserialize<string[]>(output) ?? [])
        {
            var separator = entry.IndexOf('=');
            if (separator > 0) env[entry[..separator]] = entry[(separator + 1)..];
        }

        string Get(string key, string fallback) =>
            env.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

        var mode = Get("CategoryResolution__Mode", "legacy");
        var semanticProvider = Get("CategoryResolution__SemanticProvider", "ChatModel");
        var hostedJev = mode != "legacy" && semanticProvider.Equals("Jev", StringComparison.OrdinalIgnoreCase);
        // Only allowlisted behavior settings enter the fingerprint; never include endpoints or credentials.
        string[] settings = ["AiChat__HistoryMessageLimit", "AiModels__Tasks__chat__MaxOutputTokens",
            "AiModels__Tasks__chat__RequestTimeoutSeconds", "AiModels__Tasks__chat__TimeoutSeconds"];
        if (hostedJev)
            settings = [.. settings, "CategoryResolution__Jev__Model", "CategoryResolution__Jev__TimeoutSeconds",
                "CategoryResolution__Jev__Policy__Version", "CategoryResolution__Jev__Policy__EvaluatedModel",
                "CategoryResolution__Jev__Policy__EvaluatedCatalogVersion", "CategoryResolution__Jev__Policy__MinimumConfidence",
                "CategoryResolution__Jev__Policy__MinimumProbability", "CategoryResolution__Jev__Policy__MinimumMargin",
                "CategoryResolution__Jev__Policy__DistributionTolerance"];
        var settingsHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            settings.ToDictionary(key => key, key => Get(key, ""), StringComparer.Ordinal))));

        return new StackInfo(
            mode,
            Get("AiModels__Tasks__chat__Provider", "unknown"),
            Get("AiModels__Tasks__chat__Model", "unknown"),
            semanticProvider,
            bool.TryParse(Get("AiChat__OnDemandSearchEnabled", "false"), out var onDemand) && onDemand,
            settingsHash,
            hostedJev && Get("CategoryResolution__Jev__Endpoint", "").Length > 0);
    }

    public static async Task<string> LogsSinceAsync(string container, DateTimeOffset since, bool timestamps) =>
        (await ReadLogsAsync(container, since, timestamps)).Output;

    public static Task<(int ExitCode, string Output)> ReadLogsAsync(string container, DateTimeOffset since, bool timestamps)
    {
        var arguments = new List<string> { "logs" };
        if (timestamps) arguments.Add("--timestamps");
        arguments.AddRange(["--since", since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), container]);
        return RunAsync(arguments, TimeSpan.FromMinutes(2));
    }
}

static class LogScanner
{
    private const string SummaryMarker = "ai.chat.summary ";

    // .NET console logger levels, Spring Boot's default ERROR column, and unhandled crashes.
    private static readonly Regex[] ErrorPatterns =
    [
        new(@"^\s*(fail|crit):\s", RegexOptions.Compiled),
        new(@"^\S+\s+ERROR\s+\d+\s+---", RegexOptions.Compiled),
        new(@"^\s*(Unhandled exception|Exception in thread)", RegexOptions.Compiled)
    ];

    private static readonly Regex DockerTimestamp =
        new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z\s", RegexOptions.Compiled);

    public static ChatSummary? FindSummary(string logs, string traceId)
    {
        foreach (var line in logs.Split('\n'))
        {
            var marker = line.IndexOf(SummaryMarker, StringComparison.Ordinal);
            if (marker < 0 || !line.Contains(traceId, StringComparison.Ordinal)) continue;
            var json = line[(marker + SummaryMarker.Length)..].Trim();
            try
            {
                var summary = JsonSerializer.Deserialize<ChatSummary>(json, Json.Lenient);
                if (summary?.TraceId == traceId) return summary;
            }
            catch (JsonException)
            {
                // Keep searching; a malformed line is reported as a missing summary.
            }
        }
        return null;
    }

    public static (List<LogFinding> Errors, int Allowed) Scan(
        string service,
        string logs,
        IReadOnlyList<(Regex Pattern, string? Service)> allowlist)
    {
        var errors = new List<LogFinding>();
        var allowed = 0;
        var lines = logs.Split('\n').Select(line => DockerTimestamp.Replace(line.TrimEnd('\r'), "")).ToArray();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (!ErrorPatterns.Any(pattern => pattern.IsMatch(line))) continue;

            // The .NET console logger writes the message on the line after "fail: Category[0]".
            var context = line.TrimStart().StartsWith("fail:", StringComparison.Ordinal)
                || line.TrimStart().StartsWith("crit:", StringComparison.Ordinal)
                ? index + 1 < lines.Length ? lines[index + 1].Trim() : null
                : null;
            var text = context is null ? line : line + " " + context;
            if (allowlist.Any(entry =>
                    (entry.Service is null || entry.Service == service) && entry.Pattern.IsMatch(text)))
            {
                allowed++;
                continue;
            }
            errors.Add(new LogFinding(service, Truncate(line.Trim(), 400), context is null ? null : Truncate(context, 400)));
        }
        return (errors, allowed);
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length] + "…";
}
