namespace ai_assistant_service.Services.Tools;

/// <summary>
/// Defines a single callable tool that the LLM can invoke (MCP-style tool-calling).
/// Each implementation represents one capability (e.g. search task masters, get bookings).
/// </summary>
public interface IToolDefinitionMetadata
{
    /// <summary>Unique machine-readable name sent to the LLM (e.g. "search_task_masters").</summary>
    string Name { get; }

    /// <summary>Human-readable description that helps the LLM decide when to use this tool.</summary>
    string Description { get; }

    /// <summary>
    /// JSON Schema object describing the tool's parameters.
    /// Converted to a typed shared definition before provider serialization.
    /// </summary>
    object ParametersSchema { get; }
}

public interface IToolDefinition<TArgument> : IToolDefinitionMetadata
{
    /// <summary>
    /// Execute the tool with trusted execution metadata and the separate arguments
    /// provided by the LLM.
    /// </summary>
    /// <param name="executionContext">Trusted actor and execution metadata created by application code.</param>
    /// <param name="arguments">Key-value pairs parsed from the LLM's tool_call arguments JSON.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>Plain-text result to feed back to the LLM as a tool message.</returns>
    Task<string> ExecuteAsync(
        ToolExecutionContext executionContext,
        IReadOnlyDictionary<string, TArgument> arguments,
        CancellationToken cancellationToken);
}

/// <summary>Legacy tool contract for existing string-based callers.</summary>
public interface IToolDefinition : IToolDefinition<string>;
