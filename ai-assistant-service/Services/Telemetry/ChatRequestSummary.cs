using System.Text.Json;
using System.Text.Json.Serialization;

namespace ai_assistant_service.Services.Telemetry;

/// <summary>
/// Metadata-only summary logged once per chat request so live verification can attribute
/// tool calls to a request by its W3C trace ID. It holds registered tool names, declared
/// argument keys, catalog category IDs, bounded outcomes and counts only — never prompts,
/// argument values, tool results, completions, user identifiers or booking identifiers.
/// </summary>
public sealed class ChatRequestSummary
{
    public const string EventName = "ai.chat.summary";
    public const string UnrecognizedCategory = "unrecognized";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly List<ToolCallSummary> _tools = [];

    public string SearchFlow { get; set; } = "legacy";
    public string? SearchOutcome { get; set; }
    public string? ClarificationReason { get; set; }
    public int MentionCount { get; set; }
    public IReadOnlyList<ToolCallSummary> Tools => _tools;

    /// <param name="toolName">A registered tool name or <see cref="AiAssistantTelemetry.UnregisteredTool"/>.</param>
    /// <param name="argumentKeys">Argument keys declared by the tool schema or built by the application.</param>
    /// <param name="category">A known catalog category ID, <see cref="UnrecognizedCategory"/>, or null.</param>
    public void ToolCompleted(
        string toolName,
        IEnumerable<string> argumentKeys,
        bool succeeded,
        string? category = null) =>
        _tools.Add(new ToolCallSummary(
            toolName,
            succeeded ? AiAssistantTelemetry.Success : AiAssistantTelemetry.Failure,
            argumentKeys.Order(StringComparer.Ordinal).ToArray(),
            category));

    public string ToJson(
        string? traceId,
        string outcome,
        string? errorType,
        int rounds,
        bool roundLimitReached,
        IEnumerable<string> registeredTools) =>
        JsonSerializer.Serialize(new
        {
            traceId,
            outcome,
            errorType,
            searchFlow = SearchFlow,
            searchOutcome = SearchOutcome,
            clarificationReason = ClarificationReason,
            rounds,
            roundLimitReached,
            tools = _tools,
            registeredTools = registeredTools.Order(StringComparer.Ordinal).ToArray(),
            mentionCount = MentionCount
        }, JsonOptions);

    public sealed record ToolCallSummary(
        string Name,
        string Outcome,
        IReadOnlyList<string> ArgumentKeys,
        string? Category);
}
