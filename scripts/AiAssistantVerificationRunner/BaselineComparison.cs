using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiAssistantVerification;

static class BaselineComparison
{
    public const int ReportVersion = 2;

    private static readonly string[] Services =
        ["ai-assistant-service", "authentication-service", "calendar-service", "product-service"];
    private static readonly string[] SmokeChecks = [.. Services.Select(service => $"readiness {service}"),
        "anonymous chat is rejected", "fresh test account", "authenticated chat",
        "request correlation", "chat outcome", "MCP tool discovery"];

    public static int Run(string[] args)
    {
        if (args is not [_, _, _] and not [_, _, _, "--allow-baseline-failures"] ||
            !Regex.IsMatch(args[2], @"\A(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})\z"))
            return Write("incomparable", 2, ["Usage: compare <baseline-report.json> <candidate-report.json> " +
                "<full-pinned-main-sha> [--allow-baseline-failures]"]);

        try
        {
            var baseline = Read(args[0], "baseline");
            var candidate = Read(args[1], "candidate");
            if (IsBlocked(baseline) || IsBlocked(candidate))
                return Write("blocked", 2, new[] { (baseline, "baseline"), (candidate, "candidate") }
                    .Where(entry => IsBlocked(entry.Item1))
                    .Select(entry => $"{entry.Item2} verifier was blocked; see its report").ToArray());

            var before = Validate(baseline, "baseline");
            var after = Validate(candidate, "candidate");
            if (baseline.GitDirty || !string.Equals(baseline.GitCommit, args[2], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("baseline must be clean and match the pinned main SHA");
            if (baseline.ExitCode != 0 && args.Length != 4)
                throw new InvalidDataException("baseline failed standalone verification; use --allow-baseline-failures only for an accepted known failure");

            var coverage = new { baseline = before, candidate = after };
            var reasons = CompatibilityIssues(baseline, candidate);
            if (before.Filtered.Length > 0 || after.Filtered.Length > 0 ||
                baseline.ComparisonInputs!.ScenarioFilter is not null || candidate.ComparisonInputs!.ScenarioFilter is not null)
                reasons.Add("filtered runs are not comparable");
            if (Incomplete(before))
                reasons.Add("baseline coverage is incomplete");
            if (after.MissingLogs.Length > 0)
                reasons.Add("candidate log coverage is incomplete");
            if (reasons.Count > 0)
                return Write("incomparable", 2, reasons, coverage: coverage);

            var baselineScenarios = baseline.Scenarios.ToDictionary(item => item.Id, item => item.Status, StringComparer.Ordinal);
            var candidateScenarios = candidate.Scenarios.ToDictionary(item => item.Id, item => item.Status, StringComparer.Ordinal);
            if (baseline.Scenarios.Join(candidate.Scenarios, left => left.Id, right => right.Id, (left, right) => (left, right))
                .Any(pair => pair.left.Repeats != pair.right.Repeats || pair.left.PassThreshold != pair.right.PassThreshold))
                return Write("incomparable", 2, ["scenario repeats or pass thresholds differ"], coverage: coverage);

            var changes = new List<Change>();
            AddChanges("tier1", Tier1States(baseline), Tier1States(candidate), changes);
            AddChanges("scenario", baselineScenarios, candidateScenarios, changes);
            var logs = CompareLogs(baseline, candidate);
            var regression = changes.Any(change => change.Status == "new-regression") || logs.Any(log => log.New > 0);
            var failed = candidate.ExitCode == 1;
            // A smoke failure can prevent later checks. Keep the observed failure without calling the gaps passes.
            if (Incomplete(after) && !failed)
                return Write("incomparable", 2, ["candidate coverage is incomplete"], changes, logs, coverage);
            return Write(regression ? "regression" : failed ? "fail" : "pass", regression || failed ? 1 : 0,
                Incomplete(after) ? ["candidate coverage is incomplete"] : [], changes, logs, coverage);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Write("incomparable", 2, [exception.Message]);
        }
    }

    private static VerificationReport Read(string path, string side)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("reportVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != ReportVersion)
            throw new InvalidDataException($"{side} report version is missing or unsupported; regenerate with the comparison-aware verifier");
        return document.Deserialize<VerificationReport>(Json.Lenient)
            ?? throw new InvalidDataException($"{side} report is empty");
    }

    private static bool IsBlocked(VerificationReport report) =>
        report.ExitCode == 2 || report.Result == "blocked" || report.BlockedReason is not null;

    private static Coverage Validate(VerificationReport report, string side)
    {
        InvalidDataException Invalid(string field) => new($"{side} report has missing or invalid {field}");
        if (report.GitCommit is not { } commit || !Regex.IsMatch(commit, @"\A(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})\z"))
            throw Invalid("Git commit");
        if (report.Stack is not { } stack || stack.CategoryMode is not ("legacy" or "catalog-llm" or "hybrid") ||
            string.IsNullOrWhiteSpace(stack.ChatProvider) || string.IsNullOrWhiteSpace(stack.ChatModel) ||
            stack.ChatProvider == "unknown" || stack.ChatModel == "unknown" ||
            string.IsNullOrWhiteSpace(stack.SemanticProvider) || !IsHash(stack.SettingsSha256))
            throw Invalid("stack configuration");
        if (report.ComparisonInputs is not { } inputs || inputs.ScenarioVersion != 1 ||
            !IsHash(inputs.ScenarioSha256) || !IsHash(inputs.AllowlistSha256) ||
            !double.IsFinite(inputs.LatencyScale) || inputs.LatencyScale <= 0 ||
            inputs.ReadyTimeoutSeconds <= 0 || inputs.RepeatsOverride is <= 0 ||
            !UniqueIds(inputs.ScenarioIds) || !UniqueIds(inputs.ModeSkippedScenarioIds) ||
            !inputs.ModeSkippedScenarioIds.All(inputs.ScenarioIds.Contains) ||
            inputs.ScenarioIds.Length == inputs.ModeSkippedScenarioIds.Length ||
            (inputs.ScenarioFilter is { } filter && (!UniqueIds(filter) || !filter.All(inputs.ScenarioIds.Contains))))
            throw Invalid("comparison inputs");
        if (report.Tier1 is null || report.Tier1.Any(check => check is null) || !UniqueIds(report.Tier1.Select(check => check.Name)) ||
            report.Scenarios is null || report.Scenarios.Any(scenario => scenario is null) || !UniqueIds(report.Scenarios.Select(scenario => scenario.Id)) ||
            report.LogErrors is null || report.LogErrors.Any(log => log is null || !Services.Contains(log.Service) || string.IsNullOrEmpty(log.Line)) ||
            report.LogFiles is null || report.LogReadFailures is null || !UniqueIds(report.LogReadFailures) ||
            !report.LogReadFailures.All(Services.Contains))
            throw Invalid("check results");

        var failed = report.Tier1.Any(check => !check.Passed) || report.Scenarios.Any(scenario => scenario.Status == "failed") || report.LogErrors.Count > 0;
        if (report.ExitCode != (failed ? 1 : 0) || report.Result != (failed ? "fail" : "pass"))
            throw Invalid("standalone outcome");

        var selected = inputs.ScenarioFilter ?? inputs.ScenarioIds;
        foreach (var scenario in report.Scenarios)
        {
            var skipped = inputs.ModeSkippedScenarioIds.Contains(scenario.Id);
            if (!selected.Contains(scenario.Id) || scenario.Repeats < 1 || scenario.PassThreshold is not (>= 0 and <= 1) ||
                scenario.Attempts is null || scenario.Attempts.Any(attempt => attempt is null) ||
                scenario.Passes != scenario.Attempts.Count(attempt => attempt.Passed) ||
                scenario.Attempts.Count > scenario.Repeats ||
                (scenario.Status switch
                {
                    "skipped" => !skipped || scenario.Attempts.Count != 0,
                    "incomplete" => scenario.Attempts.Count >= scenario.Repeats,
                    "passed" or "failed" => skipped || scenario.Attempts.Count != scenario.Repeats ||
                        (scenario.Status == "passed") != ((double)scenario.Passes / scenario.Repeats >= scenario.PassThreshold - 1e-9),
                    _ => true
                }))
                throw Invalid($"result for scenario '{scenario.Id}'");
        }

        return new Coverage(
            report.Scenarios.Where(scenario => scenario.Status == "skipped").Select(scenario => scenario.Id).ToArray(),
            inputs.ScenarioIds.Except(selected).ToArray(),
            selected.Except(report.Scenarios.Select(scenario => scenario.Id)).ToArray(),
            report.Scenarios.Where(scenario => scenario.Status == "incomplete").Select(scenario => scenario.Id).ToArray(),
            SmokeChecks.Except(report.Tier1.Select(check => check.Name)).ToArray(),
            Services.Except(report.LogFiles.Keys).Union(report.LogReadFailures).ToArray());
    }

    private static List<string> CompatibilityIssues(VerificationReport baseline, VerificationReport candidate)
    {
        var before = baseline.ComparisonInputs!;
        var after = candidate.ComparisonInputs!;
        var stack = baseline.Stack!;
        var current = candidate.Stack!;
        var reasons = new List<string>();
        if (!before.BuildChecked || !after.BuildChecked) reasons.Add("both runs must check source image builds (no -SkipBuild)");
        if (stack.CustomJevEndpoint || current.CustomJevEndpoint) reasons.Add("custom Jev endpoints are not comparable");
        if (stack.CategoryMode != current.CategoryMode) reasons.Add("category mode differs");
        if (stack.SemanticProvider != current.SemanticProvider) reasons.Add("category semantic provider differs");
        if (stack.ChatProvider != current.ChatProvider || stack.ChatModel != current.ChatModel) reasons.Add("chat provider or model differs");
        if (stack.OnDemandSearch != current.OnDemandSearch) reasons.Add("eager/on-demand routing differs");
        if (stack.SettingsSha256 != current.SettingsSha256) reasons.Add("chat or Jev settings differ");
        if (before.ScenarioVersion != after.ScenarioVersion || before.ScenarioSha256 != after.ScenarioSha256 ||
            !before.ScenarioIds.SequenceEqual(after.ScenarioIds) || !before.ModeSkippedScenarioIds.SequenceEqual(after.ModeSkippedScenarioIds))
            reasons.Add("scenario manifest or mode coverage differs");
        if (before.AllowlistSha256 != after.AllowlistSha256) reasons.Add("log allowlist differs");
        if (before.OllamaCpu != after.OllamaCpu) reasons.Add("Ollama CPU-only mode differs");
        if (before.RepeatsOverride != after.RepeatsOverride || before.LatencyScale != after.LatencyScale ||
            before.ReadyTimeoutSeconds != after.ReadyTimeoutSeconds)
            reasons.Add("repeats, latency scale or readiness timeout differs");
        return reasons;
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool UniqueIds(IEnumerable<string>? ids) =>
        ids is not null && ids.All(id => !string.IsNullOrWhiteSpace(id)) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count();

    private static bool Incomplete(Coverage coverage) => coverage.Missing.Length > 0 || coverage.Incomplete.Length > 0 ||
        coverage.MissingTier1.Length > 0 || coverage.MissingLogs.Length > 0;

    private static Dictionary<string, string> Tier1States(VerificationReport report) =>
        report.Tier1.ToDictionary(check => check.Name, check => check.Passed ? "passed" : "failed", StringComparer.Ordinal);

    private static void AddChanges(string area, Dictionary<string, string> before, Dictionary<string, string> after, List<Change> changes)
    {
        foreach (var id in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var baseline = before.GetValueOrDefault(id, "missing");
            var candidate = after.GetValueOrDefault(id, "missing");
            var status = (baseline, candidate) switch
            {
                ("failed", "failed") => "existing-failure",
                ("passed", "failed") => "new-regression",
                ("missing", "failed") when area == "tier1" => "new-regression",
                ("failed", "passed") => "fixed",
                _ => null
            };
            if (status is not null) changes.Add(new(area, id, status, baseline, candidate));
        }
    }

    private static LogDelta[] CompareLogs(VerificationReport baseline, VerificationReport candidate)
    {
        var before = baseline.LogErrors.ToLookup(item => item);
        var after = candidate.LogErrors.ToLookup(item => item);
        return baseline.LogErrors.Union(candidate.LogErrors).GroupBy(error => error.Service).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new LogDelta(group.Key,
                group.Sum(error => Math.Max(0, after[error].Count() - before[error].Count())),
                group.Sum(error => Math.Min(before[error].Count(), after[error].Count())),
                group.Sum(error => Math.Max(0, before[error].Count() - after[error].Count())))).ToArray();
    }

    private static int Write(string result, int exitCode, IReadOnlyList<string> reasons,
        List<Change>? changes = null, LogDelta[]? logs = null, object? coverage = null)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { comparisonVersion = 1, result, exitCode, reasons, changes, logs, coverage }, Json.Lenient));
        return exitCode;
    }

    private sealed record Coverage(string[] Skipped, string[] Filtered, string[] Missing, string[] Incomplete, string[] MissingTier1, string[] MissingLogs);
    private sealed record Change(string Area, string Id, string Status, string Baseline, string Candidate);
    private sealed record LogDelta(string Service, int New, int Existing, int Fixed);
}
