using ai_assistant_service.Services.Tools;
using ModelContextProtocol.Protocol;

namespace ai_assistant_service.Services.Contracts
{
    public interface IMcpExecutor
    {
        public Task<CallToolResult> ExecuteMcpToolAsync(
            string toolName,
            IReadOnlyDictionary<string, string> arguments,
            ToolExecutionContext executionContext,
            CancellationToken cancellationToken);
    }
}
