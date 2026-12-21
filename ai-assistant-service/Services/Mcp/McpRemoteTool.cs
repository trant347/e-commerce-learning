using ai_assistant_service.Services.Contracts;
using ai_assistant_service.Services.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace ai_assistant_service.Services.Mcp;

/// <summary>
/// Wraps a remote MCP tool as a local <see cref="IToolDefinition{TArgument}"/>.
/// The tool metadata (name, description, schema) comes from the remote MCP server;
/// execution is forwarded via the server's <see cref="IMcpExecutor{TArgument}"/>.
/// </summary>
public sealed class McpRemoteTool<TArgument> : IToolDefinition<TArgument>, IParameterEnumConstrainable
{
    private readonly McpClientTool _mcpTool;
    private readonly object _schemaLock = new();
    private volatile object _parametersSchema;
    private readonly Dictionary<string, Dictionary<string, object>> _propertyOverrides = new();
    private readonly IMcpExecutor<TArgument> _executor;
    private readonly Func<IReadOnlyDictionary<string, TArgument>, IReadOnlyDictionary<string, TArgument>>? _bindArguments;

    public McpRemoteTool(
        McpClientTool mcpTool,
        IMcpExecutor<TArgument> executor,
        Func<IReadOnlyDictionary<string, TArgument>, IReadOnlyDictionary<string, TArgument>>? bindArguments = null)
    {
        _mcpTool = mcpTool;
        _executor = executor;
        _bindArguments = bindArguments;

        // Normalize the MCP JSON Schema into the simple format Ollama expects.
        // MCP/Spring AI schemas may include $schema, additionalProperties, etc.
        // that confuse smaller LLMs. Extract only type/properties/required.
        _parametersSchema = NormalizeSchema(mcpTool.JsonSchema);
    }

    public string Name => _mcpTool.Name;

    public string Description => _mcpTool.Description ?? string.Empty;

    public object ParametersSchema => _parametersSchema;

    /// <summary>
    /// Constrains a parameter to a fixed list of values by adding an <c>enum</c> entry
    /// to its schema. Used to bake the live category list into the search tool so small
    /// models (e.g. llama3.2:3b) pick a real value instead of guessing or sending null.
    /// Called periodically by the category refresher while chat requests read
    /// <see cref="ParametersSchema"/>, so the schema is rebuilt and swapped atomically.
    /// </summary>
    public void SetParameterEnum(string parameterName, IReadOnlyList<string> values)
    {
        if (string.IsNullOrWhiteSpace(parameterName) || values is null || values.Count == 0) return;

        lock (_schemaLock)
        {
            if (!_propertyOverrides.TryGetValue(parameterName, out var overrides))
            {
                overrides = new Dictionary<string, object>();
                _propertyOverrides[parameterName] = overrides;
            }
            overrides["enum"] = values.ToArray();

            _parametersSchema = NormalizeSchema(_mcpTool.JsonSchema);
        }
    }

    public async Task<string> ExecuteAsync(
        ToolExecutionContext executionContext,
        IReadOnlyDictionary<string, TArgument> arguments,
        CancellationToken cancellationToken)
    {
        var result = await _executor.ExecuteMcpToolAsync(
            toolName: _mcpTool.Name,
            arguments: _bindArguments is null ? arguments : _bindArguments(arguments),
            executionContext: executionContext,
            cancellationToken: cancellationToken);

        // Extract text content from the CallToolResult.
        return ExtractTextContent(result);
    }

    /// <summary>
    /// Strips MCP/JSON Schema metadata ($schema, additionalProperties, etc.)
    /// down to the minimal {type, properties, required} that Ollama expects.
    /// Applies any per-property overrides registered via <see cref="SetParameterEnum"/>.
    /// </summary>
    private object NormalizeSchema(JsonElement schema)
    {
        var properties = new Dictionary<string, object>();
        var required = new List<string>();

        if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in props.EnumerateObject())
            {
                var propDict = new Dictionary<string, object>();

                if (prop.Value.TryGetProperty("type", out var typeEl))
                    if (typeEl.ValueKind == JsonValueKind.Array)
                    {
                        var types = typeEl.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                            .Select(value => value.GetString()).Where(type => type != "null").ToArray();
                        propDict["type"] = types.Length == 1 ? types[0]! : typeEl.Clone();
                    }
                    else if (typeEl.ValueKind == JsonValueKind.String)
                        propDict["type"] = typeEl.GetString()!;

                if (prop.Value.TryGetProperty("description", out var descEl))
                    propDict["description"] = descEl.GetString() ?? string.Empty;

                if (prop.Value.TryGetProperty("enum", out var enumEl) && enumEl.ValueKind == JsonValueKind.Array)
                {
                    propDict["enum"] = enumEl.EnumerateArray()
                        .Select(e => e.GetString() ?? string.Empty)
                        .ToArray();
                }

                if (_propertyOverrides.TryGetValue(prop.Name, out var overrides))
                {
                    foreach (var kvp in overrides)
                    {
                        propDict[kvp.Key] = kvp.Value;
                    }
                }

                properties[prop.Name] = propDict;
            }
        }

        if (schema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in reqEl.EnumerateArray())
            {
                var name = item.GetString();
                if (name != null) required.Add(name);
            }
        }

        return new
        {
            type = "object",
            properties,
            required = required.ToArray()
        };
    }

    private static string ExtractTextContent(CallToolResult result)
    {
        if (result.Content is null || result.Content.Count == 0)
            return string.Empty;

        var textParts = result.Content
            .Where(c => c.Type == "text" || c is TextContentBlock)
            .Select(c => c switch
            {
                TextContentBlock text => text.Text ?? string.Empty,
                _ => c.ToString() ?? string.Empty
            })
            .ToList();

        return textParts.Count > 0
            ? string.Join("\n", textParts)
            : result.Content.First().ToString() ?? string.Empty;
    }
}
