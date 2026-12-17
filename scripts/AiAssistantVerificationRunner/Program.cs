using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiAssistantVerification;

const int Pass = 0, Fail = 1, Blocked = 2;
string[] knownModes = ["legacy", "catalog-llm", "hybrid"];

if (args is ["compare", ..])
    return BaselineComparison.Run(args[1..]);

Dictionary<string, string> options;
Dictionary<string, string> containers;
ServiceUrls urls;
try
{
    options = ParseArguments(args);
    if (options.Keys.Any(key => key.EndsWith("-url", StringComparison.OrdinalIgnoreCase)))
        throw new BlockedException("URL overrides are not allowed; endpoints come from the isolated Compose containers.");
    containers = ParseContainers(Required("containers"));
    urls = await IsolatedTarget.ResolveAsync(Required("isolated-project"), containers, Required("mongo-container"));
}
catch (Exception exception) when (exception is ArgumentException or BlockedException or JsonException
    or System.ComponentModel.Win32Exception or TimeoutException or KeyNotFoundException)
{
    Console.Error.WriteLine(exception.Message);
    PrintUsage();
    return Blocked;
}

var runId = options.GetValueOrDefault("run-id") ?? DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
var outputDirectory = Path.GetFullPath(Required("output"));
var scenarioPath = Path.GetFullPath(options.GetValueOrDefault("scenarios") ?? Path.Combine("evaluation", "assistant", "scenarios.v1.json"));
var allowlistPath = Path.GetFullPath(options.GetValueOrDefault("allowlist") ?? Path.Combine(Path.GetDirectoryName(scenarioPath)!, "log-allowlist.json"));
var maxSpendUsd = double.Parse(options.GetValueOrDefault("max-spend-usd") ?? "0.50", CultureInfo.InvariantCulture);
var latencyScale = double.Parse(options.GetValueOrDefault("latency-scale") ?? "1", CultureInfo.InvariantCulture);
var readyTimeoutSeconds = int.Parse(options.GetValueOrDefault("ready-timeout-seconds") ?? "300", CultureInfo.InvariantCulture);
var readyTimeout = TimeSpan.FromSeconds(readyTimeoutSeconds);
var repeatsOverride = options.TryGetValue("repeats", out var repeatsText) ? int.Parse(repeatsText, CultureInfo.InvariantCulture) : (int?)null;
var scenarioFilter = options.GetValueOrDefault("scenario")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
var runStart = options.TryGetValue("run-start", out var runStartText)
    ? DateTimeOffset.Parse(runStartText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
    : DateTimeOffset.UtcNow;

Directory.CreateDirectory(Path.Combine(outputDirectory, "logs"));
var startedAt = DateTimeOffset.UtcNow;
var tier1 = new List<CheckResult>();
var scenarioResults = new List<ScenarioResult>();
var extraAllowedPatterns = new List<string>();
string? blockedReason = null;
StackInfo? stack = null;
ComparisonInputs? comparisonInputs = null;
string? allowlistText = null;
string? spendNote = null;

using var marketplace = new Marketplace(urls);
using var spend = new SpendTracker(Environment.GetEnvironmentVariable("OPENROUTER_API_KEY"), maxSpendUsd);
string? chatUser = null;
string? adminToken = null;

try
{
    allowlistText = File.Exists(allowlistPath) ? File.ReadAllText(allowlistPath) : null;
    var scenarioText = File.ReadAllText(scenarioPath);
    var file = LoadScenarioFile(scenarioText, scenarioPath);
    stack = await Docker.InspectStackAsync(containers["ai-assistant-service"]);
    comparisonInputs = new(
        file.Version,
        HashText(scenarioText),
        allowlistText is null ? null : HashText(allowlistText),
        file.Scenarios.Select(scenario => scenario.Id).ToArray(),
        file.Scenarios.Where(scenario => scenario.Modes is { Count: > 0 } modes && !modes.Contains(stack.CategoryMode))
            .Select(scenario => scenario.Id).ToArray(),
        scenarioFilter?.Order(StringComparer.Ordinal).ToArray(),
        repeatsOverride,
        latencyScale,
        readyTimeoutSeconds,
        options.GetValueOrDefault("build-checked") == "true",
        options.GetValueOrDefault("ollama-cpu") == "true");
    Console.WriteLine($"[stack] mode={stack.CategoryMode} chat={stack.ChatProvider}/{stack.ChatModel} semantic={stack.SemanticProvider} onDemand={stack.OnDemandSearch}");

    var needsOpenRouter = stack.ChatProvider.Equals("OpenRouter", StringComparison.OrdinalIgnoreCase)
        || (stack.CategoryMode != "legacy" && stack.SemanticProvider.Equals("Jev", StringComparison.OrdinalIgnoreCase));
    if (needsOpenRouter && !spend.Tracked)
        throw new BlockedException("The stack calls OpenRouter but OPENROUTER_API_KEY is not available to enforce the spend cap.");
    if (spend.Tracked)
    {
        try { await spend.StartAsync(); }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            throw new BlockedException($"OpenRouter key usage could not be read ({exception.GetType().Name}); refusing to run without a spend cap.");
        }
    }
    else
    {
        spendNote = "No OpenRouter calls are configured; spend is not tracked.";
    }

    // ── Tier 1: live smoke ────────────────────────────────────────────────
    var readiness = await Task.WhenAll(
        ReadinessAsync("ai-assistant-service", $"{urls.Ai}/health/ready", status => status == System.Net.HttpStatusCode.OK),
        ReadinessAsync("authentication-service", $"{urls.Auth}/users", status => (int)status < 500),
        ReadinessAsync("product-service", $"{urls.Product}/products/categories/metadata", status => status == System.Net.HttpStatusCode.OK),
        ReadinessAsync("calendar-service", $"{urls.Calendar}/health", status => status == System.Net.HttpStatusCode.OK));
    foreach (var (name, ready, detail) in readiness) Check(name, ready, detail);

    if (tier1.All(check => check.Passed))
    {
        var (anonymousStatus, _, _) = await marketplace.ChatAsync(null, NewTraceId(), "hello", null, TimeSpan.FromSeconds(30));
        Check("anonymous chat is rejected", anonymousStatus == 401, $"HTTP {anonymousStatus}, expected 401");

        try
        {
            adminToken = await marketplace.AuthenticateAsync("admin", "admin");
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException)
        {
            throw new BlockedException($"The marketplace admin account could not sign in: {exception.Message}");
        }

        var chatPassword = Marketplace.NewPassword();
        var chatToken = await CreateUserAsync($"aiverify-{runId}-chat", chatPassword);
        chatUser = chatToken is null ? null : $"aiverify-{runId}-chat";
        marketplace.ReadToken = chatToken;

        if (chatToken is not null)
        {
            await SmokeChatAsync(file, chatToken);
        }

        if (tier1.All(check => check.Passed))
        {
            // ── Tier 2: behavioral scenarios ─────────────────────────────
            var seeds = await SeedAsync(file);
            var substitute = Substituter(seeds);
            foreach (var scenario in file.Scenarios)
            {
                if (scenarioFilter is not null && !scenarioFilter.Contains(scenario.Id)) continue;
                if (blockedReason is not null)
                {
                    scenarioResults.Add(Skipped(scenario, file.Defaults, "incomplete", blockedReason));
                    continue;
                }
                if (scenario.Modes is { Count: > 0 } modes && !modes.Contains(stack.CategoryMode))
                {
                    scenarioResults.Add(Skipped(scenario, file.Defaults, "skipped", $"runs only in mode(s) {string.Join(", ", modes)}"));
                    continue;
                }
                extraAllowedPatterns.AddRange(scenario.AllowedLogErrors ?? []);
                scenarioResults.Add(await RunScenarioAsync(scenario, file.Defaults, chatToken!, substitute));
            }
        }
    }
}
catch (BlockedException exception)
{
    blockedReason = exception.Message;
}
catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException)
{
    blockedReason = $"Invalid harness input: {exception.Message}";
}

// ── Logs and cleanup run even after failures so the agent always has evidence ──
var logFiles = new Dictionary<string, string>(StringComparer.Ordinal);
var logErrors = new List<LogFinding>();
var logReadFailures = new List<string>();
var allowedCount = 0;
var allowlist = LoadAllowlist(allowlistText, extraAllowedPatterns);
foreach (var (service, container) in containers)
{
    var (logExit, logs) = await Docker.ReadLogsAsync(container, runStart, timestamps: true);
    if (logExit != 0)
    {
        logReadFailures.Add(service);
        Console.WriteLine($"[logs] could not read {service} logs (docker exit {logExit}); comparison coverage is incomplete.");
    }
    var path = Path.Combine(outputDirectory, "logs", $"{service}.log");
    await File.WriteAllTextAsync(path, logs);
    logFiles[service] = Path.GetRelativePath(outputDirectory, path);
    var (errors, allowed) = LogScanner.Scan(service, logs, allowlist);
    logErrors.AddRange(errors);
    allowedCount += allowed;
}

if (adminToken is not null && chatUser is not null && !await marketplace.DeleteUserAsync(adminToken, chatUser))
    Console.WriteLine($"[cleanup] could not delete {chatUser}");

if (spend.Tracked) await spend.CheckAsync();
var failed = tier1.Any(check => !check.Passed)
    || scenarioResults.Any(result => result.Status == "failed")
    || logErrors.Count > 0;
var exitCode = failed ? Fail : blockedReason is not null ? Blocked : Pass;
var report = new VerificationReport(
    BaselineComparison.ReportVersion,
    runId,
    exitCode switch { Pass => "pass", Fail => "fail", _ => "blocked" },
    exitCode,
    blockedReason,
    startedAt,
    DateTimeOffset.UtcNow,
    options.GetValueOrDefault("git-commit"),
    options.GetValueOrDefault("git-dirty") != "false",
    stack,
    comparisonInputs,
    spend.Report(spendNote),
    tier1,
    scenarioResults,
    logErrors,
    logReadFailures.ToArray(),
    allowedCount,
    logFiles);

await File.WriteAllTextAsync(Path.Combine(outputDirectory, "report.json"), JsonSerializer.Serialize(report, Json.Output));
var markdown = RenderSummary(report);
await File.WriteAllTextAsync(Path.Combine(outputDirectory, "summary.md"), markdown);
Console.WriteLine();
Console.WriteLine(markdown);
return exitCode;

// ─────────────────────────────────────────────────────────────────────────────

async Task<(string Name, bool Ready, string Detail)> ReadinessAsync(
    string service, string url, Func<System.Net.HttpStatusCode, bool> isReady)
{
    var (ready, detail) = await marketplace.WaitReadyAsync(service, url, isReady, readyTimeout);
    return ($"readiness {service}", ready, detail);
}

void Check(string name, bool passed, string detail)
{
    tier1.Add(new CheckResult(name, passed, detail));
    Console.WriteLine($"[tier1] {(passed ? "PASS" : "FAIL")} {name}: {detail}");
}

async Task<string?> CreateUserAsync(string username, string password)
{
    try
    {
        await marketplace.RegisterAsync(username, password);
        var token = await marketplace.AuthenticateAsync(username, password);
        Check("fresh test account", true, $"registered and signed in {username}");
        return token;
    }
    catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException)
    {
        Check("fresh test account", false, exception.Message);
        return null;
    }
}

async Task SmokeChatAsync(ScenarioFile file, string token)
{
    // MCP discovery is asynchronous after startup, so allow a short settle period for missing tools.
    for (var attempt = 1; ; attempt++)
    {
        await EnsureBudgetAsync();
        var traceId = NewTraceId();
        var requestStart = DateTimeOffset.UtcNow;
        var (status, latency, reply) = await marketplace.ChatAsync(
            token, traceId, file.Tier1.SmokeMessage, null, ChatTimeout(file.Defaults.MaxLatencyMs));
        var summary = status == 200 ? await FindSummaryAsync(traceId, requestStart) : null;
        var missing = file.Tier1.ExpectedTools.Except(summary?.RegisteredTools ?? []).ToList();
        if (summary is not null && missing.Count > 0 && attempt < 3)
        {
            Console.WriteLine($"[tier1] waiting for MCP discovery; missing {string.Join(", ", missing)}");
            await Task.Delay(TimeSpan.FromSeconds(15));
            continue;
        }

        Check("authenticated chat", status == 200 && reply is not null,
            status == 200 ? $"HTTP 200 in {latency} ms" : status == 0 ? "timed out" : $"HTTP {status}");
        Check("request correlation", summary is not null,
            summary is null ? "no ai.chat.summary log line carried this request's trace ID" : $"trace {traceId} found");
        if (summary is null) return;
        Check("chat outcome", summary.Outcome == "success", $"outcome={summary.Outcome}{(summary.ErrorType is null ? "" : $" ({summary.ErrorType})")}");
        Check("MCP tool discovery", missing.Count == 0,
            missing.Count == 0
                ? $"{summary.RegisteredTools.Count} tools registered, including all {file.Tier1.ExpectedTools.Count} expected"
                : $"missing {string.Join(", ", missing)}; registered: {string.Join(", ", summary.RegisteredTools)}");
        return;
    }
}

async Task<Dictionary<string, (string Id, string Name)>> SeedAsync(ScenarioFile file)
{
    var seeds = new Dictionary<string, (string Id, string Name)>(StringComparer.Ordinal);
    foreach (var seed in file.Seeds ?? [])
    {
        var existing = await marketplace.FindTaskMasterAsync(seed);
        if (existing is not null)
        {
            seeds[seed.Key] = (existing, seed.Name);
            Console.WriteLine($"[seed] reusing {seed.Key} TaskMaster {existing}");
            continue;
        }

        // A fresh applicant avoids the one-pending-application rule; the account owns the fixture afterwards.
        var applicant = $"aiverify-fixture-{seed.Key}-{runId}";
        var password = Marketplace.NewPassword();
        try
        {
            await marketplace.RegisterAsync(applicant, password);
            var applicantToken = await marketplace.AuthenticateAsync(applicant, password);
            var id = await marketplace.CreateTaskMasterAsync(seed, applicantToken, adminToken!);
            seeds[seed.Key] = (id, seed.Name);
            Console.WriteLine($"[seed] created {seed.Key} TaskMaster {id} via application + admin acceptance");
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or JsonException or KeyNotFoundException)
        {
            Check($"seed {seed.Key}", false, exception.Message);
        }
    }
    return seeds;
}

async Task<ScenarioResult> RunScenarioAsync(
    Scenario scenario, ScenarioDefaults defaults, string token, Func<string, string> substitute)
{
    var repeats = repeatsOverride ?? scenario.Repeats ?? defaults.Repeats;
    var threshold = scenario.PassThreshold ?? defaults.PassThreshold;
    string message;
    List<HistoryMessage>? history;
    try
    {
        message = substitute(scenario.Request.Message);
        history = scenario.Request.History?.Select(item => item with { Content = substitute(item.Content) }).ToList();
    }
    catch (BlockedException exception)
    {
        return Skipped(scenario, defaults, "incomplete", exception.Message);
    }
    var attempts = new List<ChatAttempt>();
    string? stopReason = null;

    for (var attempt = 1; attempt <= repeats; attempt++)
    {
        stopReason = await spend.CheckAsync();
        if (stopReason is not null)
        {
            blockedReason = stopReason;
            break;
        }

        var traceId = NewTraceId();
        var requestStart = DateTimeOffset.UtcNow;
        var (status, latency, reply) = await marketplace.ChatAsync(
            token, traceId, message, history, ChatTimeout(scenario.Expect.MaxLatencyMs ?? defaults.MaxLatencyMs));
        var summary = status == 200 ? await FindSummaryAsync(traceId, requestStart) : null;
        var failures = await Evaluator.EvaluateAsync(
            scenario.Expect, defaults, latencyScale, status, latency, reply, summary, substitute, marketplace);
        attempts.Add(new ChatAttempt(
            attempt, traceId, status, latency, failures.Count == 0, failures,
            reply is null ? null : Excerpt(reply.Answer), reply?.Sources, reply?.Mentions, summary));
        Console.WriteLine($"[tier2] {scenario.Id} #{attempt}: {(failures.Count == 0 ? "PASS" : "FAIL")} ({latency} ms){(failures.Count == 0 ? "" : " - " + string.Join("; ", failures))}");
    }

    var passes = attempts.Count(attempt => attempt.Passed);
    var rate = attempts.Count == 0 ? 0 : (double)passes / repeats;
    var result = rate >= threshold - 1e-9 ? "passed"
        : stopReason is not null && (double)(passes + repeats - attempts.Count) / repeats >= threshold ? "incomplete"
        : "failed";
    return new ScenarioResult(
        scenario.Id, scenario.Description, scenario.Regression, result, repeats, passes,
        Math.Round(rate, 3), threshold, result == "incomplete" ? stopReason : null, attempts);
}

async Task EnsureBudgetAsync()
{
    var reason = await spend.CheckAsync();
    if (reason is not null) throw new BlockedException(reason);
}

async Task<ChatSummary?> FindSummaryAsync(string traceId, DateTimeOffset requestStart)
{
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (true)
    {
        var logs = await Docker.LogsSinceAsync(containers["ai-assistant-service"], requestStart.AddSeconds(-5), timestamps: false);
        var summary = LogScanner.FindSummary(logs, traceId);
        if (summary is not null || DateTime.UtcNow > deadline) return summary;
        await Task.Delay(TimeSpan.FromSeconds(1));
    }
}

TimeSpan ChatTimeout(int maxLatencyMs) => TimeSpan.FromMilliseconds(maxLatencyMs * latencyScale) + TimeSpan.FromSeconds(60);

ScenarioFile LoadScenarioFile(string text, string path)
{
    var file = JsonSerializer.Deserialize<ScenarioFile>(text, Json.Strict)
        ?? throw new InvalidDataException($"{path} is empty.");
    if (file.Version != 1) throw new InvalidDataException($"{path}: unsupported version {file.Version}.");
    var ids = new HashSet<string>(StringComparer.Ordinal);
    var seedKeys = (file.Seeds ?? []).Select(seed => seed.Key).ToHashSet(StringComparer.Ordinal);
    foreach (var scenario in file.Scenarios)
    {
        if (!ids.Add(scenario.Id)) throw new InvalidDataException($"Duplicate scenario id {scenario.Id}.");
        if ((scenario.Repeats ?? file.Defaults.Repeats) < 1) throw new InvalidDataException($"{scenario.Id}: repeats must be at least 1.");
        if ((scenario.PassThreshold ?? file.Defaults.PassThreshold) is < 0 or > 1)
            throw new InvalidDataException($"{scenario.Id}: passThreshold must be between 0 and 1.");
        foreach (var mode in scenario.Modes ?? [])
            if (!knownModes.Contains(mode)) throw new InvalidDataException($"{scenario.Id}: unknown mode {mode}.");
        foreach (Match match in Regex.Matches(JsonSerializer.Serialize(scenario), @"\{\{seed\.([^.}]+)\.(id|name)\}\}"))
            if (!seedKeys.Contains(match.Groups[1].Value))
                throw new InvalidDataException($"{scenario.Id}: unknown seed {match.Groups[1].Value}.");
    }
    if (scenarioFilter is not null && scenarioFilter.Except(ids).ToList() is { Count: > 0 } unknown)
        throw new InvalidDataException($"Unknown scenario id(s): {string.Join(", ", unknown)}.");
    return file;
}

List<(Regex Pattern, string? Service)> LoadAllowlist(string? text, IEnumerable<string> scenarioPatterns)
{
    var entries = new List<(Regex, string?)>();
    if (text is not null)
    {
        var file = JsonSerializer.Deserialize<LogAllowlist>(text, Json.Strict);
        entries.AddRange((file?.Patterns ?? []).Select(entry => (new Regex(entry.Pattern), entry.Service)));
    }
    entries.AddRange(scenarioPatterns.Select(pattern => (new Regex(pattern), (string?)null)));
    return entries;
}

static Func<string, string> Substituter(Dictionary<string, (string Id, string Name)> seeds) =>
    text => Regex.Replace(text, @"\{\{seed\.([^.}]+)\.(id|name)\}\}", match =>
    {
        if (!seeds.TryGetValue(match.Groups[1].Value, out var seed))
            throw new BlockedException($"Seed {match.Groups[1].Value} was not created.");
        return match.Groups[2].Value == "id" ? seed.Id : seed.Name;
    });

static ScenarioResult Skipped(Scenario scenario, ScenarioDefaults defaults, string status, string reason) =>
    new(scenario.Id, scenario.Description, scenario.Regression, status,
        scenario.Repeats ?? defaults.Repeats, 0, 0, scenario.PassThreshold ?? defaults.PassThreshold, reason, []);

static string NewTraceId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

static string Excerpt(string answer) => answer.Length <= 600 ? answer : answer[..600] + "…";

static string RenderSummary(VerificationReport report)
{
    var builder = new StringBuilder();
    builder.AppendLine($"# AI assistant live verification: {report.Result.ToUpperInvariant()}");
    builder.AppendLine();
    builder.AppendLine($"- Run: `{report.RunId}` (exit {report.ExitCode}), commit `{report.GitCommit ?? "unknown"}`{(report.GitDirty ? " + uncommitted changes" : "")}");
    if (report.Stack is { } stack)
        builder.AppendLine($"- Stack: mode `{stack.CategoryMode}`, chat `{stack.ChatProvider}/{stack.ChatModel}`, category semantic provider `{stack.SemanticProvider}`, on-demand search `{stack.OnDemandSearch}`");
    builder.AppendLine(report.Spend.Tracked
        ? $"- OpenRouter spend: ${report.Spend.SpentUsd ?? 0:0.0000} of ${report.Spend.CapUsd:0.00} cap"
        : $"- OpenRouter spend: not tracked. {report.Spend.Note}");
    if (report.BlockedReason is not null) builder.AppendLine($"- **Blocked:** {report.BlockedReason}");
    builder.AppendLine();

    builder.AppendLine("## Tier 1 smoke");
    builder.AppendLine();
    builder.AppendLine("| Check | Result | Detail |");
    builder.AppendLine("|---|---|---|");
    foreach (var check in report.Tier1)
        builder.AppendLine($"| {check.Name} | {(check.Passed ? "pass" : "**FAIL**")} | {Cell(check.Detail)} |");
    builder.AppendLine();

    if (report.Scenarios.Count > 0)
    {
        builder.AppendLine("## Tier 2 scenarios");
        builder.AppendLine();
        builder.AppendLine("| Scenario | Result | Pass rate | Notes |");
        builder.AppendLine("|---|---|---|---|");
        foreach (var scenario in report.Scenarios)
        {
            var notes = scenario.SkipReason
                ?? string.Join("; ", scenario.Attempts.SelectMany(attempt => attempt.Failures).Distinct().Take(3));
            builder.AppendLine(
                $"| {scenario.Id} | {(scenario.Status == "failed" ? "**FAILED**" : scenario.Status)} | " +
                $"{scenario.Passes}/{scenario.Repeats} (need {scenario.PassThreshold:P0}) | {Cell(notes)} |");
        }
        builder.AppendLine();
    }

    builder.AppendLine($"## Log scan ({report.LogErrors.Count} unexpected error lines, {report.AllowedLogErrorCount} allowlisted)");
    builder.AppendLine();
    foreach (var error in report.LogErrors.Take(15))
        builder.AppendLine($"- `{error.Service}`: {Cell(error.Line)}{(error.Context is null ? "" : $" — {Cell(error.Context)}")}");
    if (report.LogErrors.Count > 15) builder.AppendLine($"- …and {report.LogErrors.Count - 15} more in report.json");
    builder.AppendLine();
    builder.AppendLine($"Logs: {string.Join(", ", report.LogFiles.Values.Select(path => $"`{path}`"))}; details: `report.json`.");
    return builder.ToString();
}

static string Cell(string value) => value.Replace("|", "&#124;").Replace("\r", " ").Replace("\n", " ");

Dictionary<string, string> ParseArguments(string[] values)
{
    var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < values.Length; index++)
    {
        if (!values[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= values.Length)
            throw new ArgumentException($"Unexpected argument {values[index]}.");
        parsed[values[index][2..]] = values[++index];
    }
    return parsed;
}

string Required(string name) =>
    options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new ArgumentException($"--{name} is required.");

static Dictionary<string, string> ParseContainers(string value) =>
    value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .ToDictionary(pair => pair[0], pair => pair.Length == 2
            ? pair[1] : throw new ArgumentException("Invalid --containers entry."), StringComparer.Ordinal);

static void PrintUsage() => Console.Error.WriteLine(
    "Usage: AiAssistantVerificationRunner --output <dir> --isolated-project <project> --mongo-container <id> " +
    "--containers \"ai-assistant-service=<id>;product-service=<id>;...\" " +
    "[--scenarios <file>] [--allowlist <file>] [--run-id <id>] [--run-start <ISO time>] [--max-spend-usd 0.50] " +
    "[--repeats <n>] [--scenario <id,id>] [--latency-scale 1] [--ready-timeout-seconds 300] [--git-commit <sha>] [--git-dirty true|false] [--build-checked true|false]. " +
    "Normally invoked by scripts/verify-ai-assistant.ps1.");

sealed class BlockedException(string message) : Exception(message);
