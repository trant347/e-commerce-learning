using ai_assistant_service.Services.Contracts;
using ai_assistant_service.Services.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ai_assistant_service.Services.Mcp
{
    public class ProductMcpExecutor : IMcpExecutor<string>
    {
        private readonly McpClientTool client;
        public ProductMcpExecutor(McpClientTool client)
        {
            this.client = client;
        }

        public async Task<CallToolResult> ExecuteMcpToolAsync(
            string toolName,
            IReadOnlyDictionary<string, string> arguments,
            ToolExecutionContext executionContext,
            CancellationToken cancellationToken)
        {
            var convertedArguments = new Dictionary<string, object?>(arguments.Count);
            foreach (var pair in arguments)
            {
                convertedArguments[pair.Key] = pair.Value;
            }

            return await client.CallAsync(
                arguments: convertedArguments,
                cancellationToken: cancellationToken);
        }
    }
}
