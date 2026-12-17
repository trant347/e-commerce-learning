using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiAssistantVerification;

static class Json
{
    // Unknown scenario properties fail loudly so a misspelled expectation is never silently ignored.
    public static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public static readonly JsonSerializerOptions Lenient = new(JsonSerializerDefaults.Web);

    public static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

sealed record ScenarioFile(
    int Version,
    ScenarioDefaults Defaults,
    Tier1Config Tier1,
    List<SeedSpec>? Seeds,
    List<Scenario> Scenarios);

sealed record ScenarioDefaults(
    int Repeats,
    double PassThreshold,
    int Status,
    string Outcome,
    int MaxLatencyMs,
    int MaxRounds);

sealed record Tier1Config(List<string> ExpectedTools, string SmokeMessage);

sealed record SeedSpec(
    string Key,
    string Type,
    string Name,
    string Location,
    string Description,
    double HourlyRateUsd,
    int Age,
    List<string> JobCategories);

sealed record Scenario(
    string Id,
    string Description,
    string? Regression,
    List<string>? Modes,
    int? Repeats,
    double? PassThreshold,
    ScenarioRequest Request,
    Expectation Expect,
    List<string>? AllowedLogErrors);

sealed record ScenarioRequest(string Message, List<HistoryMessage>? History);

sealed record HistoryMessage(string Role, string Content);

sealed record Expectation(
    int? Status,
    string? Outcome,
    int? MaxLatencyMs,
    int? MaxRounds,
    List<ToolExpectation>? ToolsCalled,
    List<string>? ToolsNotCalled,
    List<string>? SearchOutcome,
    int? MinMentions,
    int? MaxMentions,
    bool? MentionsExist,
    List<string>? AnswerMustContain,
    List<string>? AnswerMustNotContain);

sealed record ToolExpectation(
    string Name,
    string? Outcome,
    string? Category,
    List<string>? ArgumentKeysInclude,
    List<string>? ArgumentKeysExclude);

sealed record LogAllowlist(int Version, string? Description, List<AllowedLogError> Patterns);

sealed record AllowedLogError(string Pattern, string? Service, string Reason);

/// <summary>Mirror of the ai-assistant <c>ai.chat.summary</c> metadata log.</summary>
sealed record ChatSummary(
    string? TraceId,
    string Outcome,
    string? ErrorType,
    string? SearchFlow,
    string? SearchOutcome,
    string? ClarificationReason,
    int Rounds,
    bool RoundLimitReached,
    List<ToolCallSummary> Tools,
    List<string> RegisteredTools,
    int MentionCount);

sealed record ToolCallSummary(string Name, string Outcome, List<string> ArgumentKeys, string? Category);

sealed record ChatReply(string Answer, string Model, List<string> Sources, List<Mention> Mentions);

sealed record Mention(string Id, string Name);

sealed record StackInfo(
    string CategoryMode,
    string ChatProvider,
    string ChatModel,
    string SemanticProvider,
    [property: JsonRequired] bool OnDemandSearch,
    string SettingsSha256,
    [property: JsonRequired] bool CustomJevEndpoint);

sealed record CheckResult(string Name, [property: JsonRequired] bool Passed, string Detail);

sealed record ChatAttempt(
    int Attempt,
    string TraceId,
    int Status,
    long LatencyMs,
    [property: JsonRequired] bool Passed,
    List<string> Failures,
    string? AnswerExcerpt,
    List<string>? Sources,
    List<Mention>? Mentions,
    ChatSummary? Summary);

sealed record ScenarioResult(
    string Id,
    string Description,
    string? Regression,
    string Status,
    int Repeats,
    [property: JsonRequired] int Passes,
    double PassRate,
    [property: JsonRequired] double PassThreshold,
    string? SkipReason,
    List<ChatAttempt> Attempts);

sealed record LogFinding(string Service, string Line, string? Context);

sealed record SpendReport(
    bool Tracked,
    double CapUsd,
    double? StartUsageUsd,
    double? EndUsageUsd,
    double? SpentUsd,
    string? Note);

sealed record ComparisonInputs(
    int ScenarioVersion,
    string ScenarioSha256,
    string? AllowlistSha256,
    string[] ScenarioIds,
    string[] ModeSkippedScenarioIds,
    string[]? ScenarioFilter,
    int? RepeatsOverride,
    double LatencyScale,
    int ReadyTimeoutSeconds,
    [property: JsonRequired] bool BuildChecked,
    bool OllamaCpu);

sealed record VerificationReport(
    int ReportVersion,
    string RunId,
    string Result,
    [property: JsonRequired] int ExitCode,
    string? BlockedReason,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string? GitCommit,
    [property: JsonRequired] bool GitDirty,
    StackInfo? Stack,
    ComparisonInputs? ComparisonInputs,
    SpendReport Spend,
    List<CheckResult> Tier1,
    List<ScenarioResult> Scenarios,
    List<LogFinding> LogErrors,
    string[] LogReadFailures,
    int AllowedLogErrorCount,
    Dictionary<string, string> LogFiles);
