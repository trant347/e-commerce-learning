using ai_assistant_service.Auth;
using ai_assistant_service.Services.Contracts;
using ai_assistant_service.Services.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ai_assistant_service.Services.Mcp;

public sealed class CalendarMcpExecutor(CalendarDelegationTokenIssuer tokenIssuer, McpServerConfig server) : IMcpExecutor
{
    public async Task<CallToolResult> ExecuteMcpToolAsync(
        string toolName,
        IReadOnlyDictionary<string, string> arguments,
        ToolExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CalendarDelegationPolicy.GetAuthorizedScope(toolName, executionContext) is not { } authorizedScope)
            throw new UnauthorizedAccessException("User is not authorized to call this calendar tool.");

        var options = server.CreateTransportOptions();
        options.AdditionalHeaders = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {tokenIssuer.CreateToken(executionContext, authorizedScope, toolName)}"
        };
        using var httpClient = new HttpClient(new CalendarOriginHandler(options.Endpoint));
        await using var transport = new HttpClientTransport(options, httpClient, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);

        return await client.CallToolAsync(
            toolName,
            arguments: arguments.ToDictionary(pair => pair.Key, pair => (object?)pair.Value),
            cancellationToken: cancellationToken);
    }

    private sealed class CalendarOriginHandler(Uri endpoint)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { } destination
                || Uri.Compare(endpoint, destination, UriComponents.SchemeAndServer,
                    UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) != 0)
            {
                throw new HttpRequestException("The delegated MCP request left the configured calendar origin.");
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
