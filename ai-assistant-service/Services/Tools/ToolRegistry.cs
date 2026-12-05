using System.Collections.Concurrent;
using System.Text.Json;
using ai_assistant_service.Services.Mcp;
using ai_assistant_service.Services.Contracts;

namespace ai_assistant_service.Services.Tools;

/// <summary>
/// Central registry of all available tools.
/// Inject IToolDefinition implementations via DI and this registry discovers them automatically.
/// Remote MCP tools can be added at runtime via <see cref="Register"/>.
/// </summary>
public sealed class ToolRegistry
{
    private static readonly HashSet<string> ReservedExecutionMetadataNames = new(
        [
            "actor",
            "scopes",
            "authorizedscopes",
            "correlationid",
            "correlationids",
            "traceid",
            "executioncontext",
            "toolexecutioncontext",
            "agentrunid",
            "actionid"
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, IToolDefinition> _tools;
    private readonly CategoryCatalogSnapshotStore? _categoryCatalogSnapshots;

    public ToolRegistry(
        IEnumerable<IToolDefinition> tools,
        CategoryCatalogSnapshotStore? categoryCatalogSnapshots = null)
    {
        _tools = new ConcurrentDictionary<string, IToolDefinition>(
            tools.ToDictionary(t => t.Name),
            StringComparer.OrdinalIgnoreCase);
        _categoryCatalogSnapshots = categoryCatalogSnapshots;
    }

    /// <summary>All registered tools — used to build shared model tool definitions.</summary>
    public IReadOnlyCollection<IToolDefinition> All => _tools.Values.ToList();

    /// <summary>Look up a tool by the name the LLM returned in its tool_call.</summary>
    public IToolDefinition? Get(string name)
        => _tools.TryGetValue(name, out var tool) ? tool : null;

    /// <summary>
    /// Dynamically register (or replace) a tool at runtime.
    /// Used by MCP tool discovery to add remotely-discovered tools.
    /// </summary>
    public void Register(IToolDefinition tool)
        => _tools[tool.Name] = tool;

    /// <summary>
    /// Execute a tool by name. Flattens JsonElement argument values to strings
    /// before passing them to the tool implementation.
    /// </summary>
    public async Task<string> ExecuteAsync(
        ToolExecutionContext executionContext,
        string toolName,
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executionContext);

        var tool = Get(toolName);
        if (tool is null)
            return $"Tool '{toolName}' is not registered.";

        var isCalendarRead = tool is McpRemoteTool && Auth.CalendarDelegationPolicy.RequiredScope(tool.Name) is not null;
        var reservedArgument = arguments.Keys.FirstOrDefault(IsReservedExecutionMetadata);
        if (reservedArgument is not null)
        {
            if (isCalendarRead)
                throw new CalendarToolFailure("INVALID_CALENDAR_ARGUMENTS");

            return JsonSerializer.Serialize(new
            {
                error = "reserved_execution_metadata",
                message = $"Tool argument '{reservedArgument}' is controlled by the application and cannot be supplied by the model."
            });
        }

        if (isCalendarRead)
        {
            var calendarArgs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in arguments)
            {
                if (value.ValueKind == JsonValueKind.Null)
                    continue;
                if (value.ValueKind != JsonValueKind.String)
                    throw new CalendarToolFailure("INVALID_CALENDAR_ARGUMENTS");
                calendarArgs.Add(name, value.GetString()!);
            }
            return await tool.ExecuteAsync(executionContext, calendarArgs, cancellationToken);
        }

        if (string.Equals(
                toolName,
                McpCategoryEnumRefresher.SearchToolName,
                StringComparison.OrdinalIgnoreCase)
            && arguments.TryGetValue(
                McpCategoryEnumRefresher.CategoryParameterName,
                out var categoryArgument)
            && !string.IsNullOrWhiteSpace(FlattenToString(categoryArgument))
            && _categoryCatalogSnapshots is not null
            && !_categoryCatalogSnapshots.TryCaptureUsable(out _, out _))
        {
            return JsonSerializer.Serialize(new
            {
                error = "category_catalog_unavailable",
                message = "Category search is temporarily unavailable."
            });
        }

        // Flatten JsonElement values → plain strings for the tool to consume
        var flatArgs = arguments.ToDictionary(
            kvp => kvp.Key,
            kvp => FlattenToString(kvp.Value),
            StringComparer.OrdinalIgnoreCase);

        return await tool.ExecuteAsync(executionContext, flatArgs, cancellationToken);
    }

    private static bool IsReservedExecutionMetadata(string name)
    {
        var normalized = name.Replace("_", string.Empty).Replace("-", string.Empty);
        return ReservedExecutionMetadataNames.Contains(normalized);
    }

    /// <summary>
    /// Coerces a JsonElement argument into the plain string the underlying tool expects.
    /// Small models (notably llama3.2:3b) often wrap scalar arguments in a single-element
    /// JSON array — e.g. {"category": ["tutoring"]} instead of {"category": "tutoring"}.
    /// Forwarding the raw text "[\"tutoring\"]" then never matches anything downstream.
    /// Unwrap single-element arrays, join multi-element string arrays with commas, and
    /// drop placeholders like null / "nil" / "none" so the tool receives a clean value.
    /// </summary>
    private static string FlattenToString(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return NormalizePlaceholder(value.GetString() ?? string.Empty);

            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return value.ToString();

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return string.Empty;

            case JsonValueKind.Array:
                var items = value.EnumerateArray()
                    .Select(FlattenToString)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                return items.Count switch
                {
                    0 => string.Empty,
                    1 => items[0],
                    _ => string.Join(",", items)
                };

            case JsonValueKind.Object:
                // Objects don't fit our string-arg contract; pass the raw JSON through
                // so the tool can decide what to do (or surface a clear error).
                return value.GetRawText();

            default:
                return value.ToString();
        }
    }

    private static string NormalizePlaceholder(string s)
    {
        var trimmed = s.Trim();
        if (trimmed.Length == 0) return string.Empty;
        if (trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (trimmed.Equals("nil", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        return trimmed;
    }
}
