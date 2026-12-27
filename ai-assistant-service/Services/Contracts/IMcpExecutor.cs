using ai_assistant_service.Services.Tools;
using ModelContextProtocol.Protocol;

namespace ai_assistant_service.Services.Contracts
{
    public interface IMcpExecutor<TArgument>
    {
        public Task<CallToolResult> ExecuteMcpToolAsync(
            string toolName,
            IReadOnlyDictionary<string, TArgument> arguments,
            ToolExecutionContext executionContext,
            CancellationToken cancellationToken);
    }
}
