using ai_assistant_service.Auth;
using ai_assistant_service.Services.Tools;
using ModelContextProtocol.Client;
using Microsoft.Extensions.Options;
using ai_assistant_service.Configuration;
using System.Text.Json;

namespace ai_assistant_service.Services.Mcp;

/// <summary>
/// Background service that connects to configured MCP servers on startup,
/// discovers their tools, and registers them in the <see cref="ToolRegistry"/>.
/// Afterwards it periodically refreshes the search tool's category enum so
/// categories added by administrators become selectable without a restart.
/// The MCP SSE client does not reconnect on its own, so a failed refresh (for
/// example after product-service restarts) triggers rediscovery of the server
/// that owns <c>get_categories</c>, restoring both the enum and chat tool calls.
/// </summary>
public sealed class McpToolDiscoveryService : BackgroundService
{
    private const int MaxRetryAttempts = 10;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    // Replaced clients stay alive briefly so chat tool calls already in flight can finish.
    private static readonly TimeSpan RetiredClientGracePeriod = TimeSpan.FromSeconds(30);

    private readonly IConfiguration _configuration;
    private readonly McpDiscoveryOptions _discoveryOptions;
    private readonly ToolRegistry _toolRegistry;
    private readonly McpCategoryEnumRefresher _categoryRefresher;
    private readonly CalendarDelegationTokenIssuer _calendarTokenIssuer;
    private readonly ILogger<McpToolDiscoveryService> _logger;

    private readonly object _stateLock = new();
    private readonly Dictionary<string, McpClient> _clientsByServer = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _serverByTool = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(McpClient Client, DateTimeOffset RetiredAt)> _retiredClients = new();

    public McpToolDiscoveryService(
        IConfiguration configuration,
        IOptions<McpDiscoveryOptions> discoveryOptions,
        ToolRegistry toolRegistry,
        McpCategoryEnumRefresher categoryRefresher,
        CalendarDelegationTokenIssuer calendarTokenIssuer,
        ILogger<McpToolDiscoveryService> logger)
    {
        _configuration = configuration;
        _discoveryOptions = discoveryOptions.Value;
        _toolRegistry = toolRegistry;
        _categoryRefresher = categoryRefresher;
        _calendarTokenIssuer = calendarTokenIssuer;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var servers = _configuration.GetSection("McpServers").Get<McpServerConfig[]>() ?? [];

        if (servers.Length == 0)
        {
            _logger.LogInformation("[MCP Discovery] No MCP servers configured — skipping tool discovery");
            return;
        }

        _logger.LogInformation("[MCP Discovery] Discovering tools from {Count} MCP server(s)", servers.Length);

        await Task.WhenAll(servers.Select(server => DiscoverWithRetryAsync(server, stoppingToken)));

        await RefreshCategoriesPeriodicallyAsync(servers, stoppingToken);
    }

    private async Task RefreshCategoriesPeriodicallyAsync(
        McpServerConfig[] servers,
        CancellationToken stoppingToken)
    {
        var intervalSeconds = _discoveryOptions.CategoryRefreshIntervalSeconds;
        if (intervalSeconds <= 0)
        {
            _logger.LogInformation(
                "[MCP Discovery] Periodic category refresh and reconnect disabled ({Value})",
                intervalSeconds);
            return;
        }

        _logger.LogInformation(
            "[MCP Discovery] Refreshing search_task_masters categories every {Interval}s",
            intervalSeconds);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await DisposeExpiredRetiredClientsAsync();
                var result = await _categoryRefresher.RefreshAsync(stoppingToken);
                // NoUsableCategories means the session answered, so it stays connected.
                await ReconnectAsync(servers,
                    result is CategoryRefreshResult.Failed or CategoryRefreshResult.ToolsUnavailable, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Reconnects the server that provided the active category catalog tool (its
    /// session is presumed dead) and any server that has never connected. One attempt
    /// per server; the next timer tick retries if it still fails.
    /// </summary>
    private async Task ReconnectAsync(
        McpServerConfig[] servers, bool reconnectCatalog, CancellationToken stoppingToken)
    {
        string? catalogOwner;
        HashSet<string> connected;
        lock (_stateLock)
        {
            _serverByTool.TryGetValue(_categoryRefresher.ActiveCatalogToolName, out catalogOwner);
            connected = new HashSet<string>(_clientsByServer.Keys, StringComparer.OrdinalIgnoreCase);
        }

        var candidates = reconnectCatalog
            ? SelectServersToReconnect(servers, catalogOwner, connected)
            : servers.Where(server => !connected.Contains(server.Name));
        foreach (var server in candidates)
        {
            _logger.LogInformation(
                "[MCP Discovery] Reconnecting to '{Name}' at {Endpoint}",
                server.Name, server.Endpoint);
            await TryDiscoverOnceAsync(server, logFailureDetails: false, stoppingToken);
        }
    }

    /// <summary>
    /// Selects the active catalog tool's owner plus never-connected servers; with no
    /// known owner every server is selected, since any of them may provide the tool.
    /// </summary>
    internal static IReadOnlyList<McpServerConfig> SelectServersToReconnect(
        IEnumerable<McpServerConfig> servers,
        string? catalogOwner,
        IReadOnlySet<string> connectedServers)
    {
        return servers
            .Where(server => catalogOwner is null
                || string.Equals(server.Name, catalogOwner, StringComparison.OrdinalIgnoreCase)
                || !connectedServers.Contains(server.Name))
            .ToList();
    }

    private async Task DiscoverWithRetryAsync(McpServerConfig server, CancellationToken stoppingToken)
    {
        for (int attempt = 1; attempt <= MaxRetryAttempts && !stoppingToken.IsCancellationRequested; attempt++)
        {
            _logger.LogInformation(
                "[MCP Discovery] Connecting to '{Name}' at {Endpoint} (attempt {Attempt}/{Max})",
                server.Name, server.Endpoint, attempt, MaxRetryAttempts);

            if (await TryDiscoverOnceAsync(server, logFailureDetails: true, stoppingToken))
            {
                return;
            }

            if (attempt < MaxRetryAttempts && !stoppingToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(attempt * 3, 30));
                _logger.LogInformation("[MCP Discovery] Retrying in {Delay}s", delay.TotalSeconds);
                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        if (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(
                "[MCP Discovery] Exhausted startup retries for '{Name}' — will keep retrying on the category refresh interval",
                server.Name);
        }
    }

    /// <summary>
    /// Connects to one server, registers its tools (replacing any stale wrappers
    /// bound to a previous session), and re-applies the category enum.
    /// </summary>
    private async Task<bool> TryDiscoverOnceAsync(
        McpServerConfig server,
        bool logFailureDetails,
        CancellationToken stoppingToken)
    {
        McpClient? client = null;
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        connectCts.CancelAfter(ConnectTimeout);
        try
        {
            var transport = new HttpClientTransport(server.CreateTransportOptions());

            client = await McpClient.CreateAsync(transport, cancellationToken: connectCts.Token);
            var discovered = await client.ListToolsAsync(cancellationToken: connectCts.Token);
            var isCalendar = IsCalendarServer(server);
            // Until AH-16, never advertise this write, including a same-named tool from another server.
            var tools = discovered.Where(tool =>
                !string.Equals(tool.Name, CalendarDelegationPolicy.CancelNegotiationTool, StringComparison.OrdinalIgnoreCase)
                && (CalendarDelegationPolicy.RequiredScope(tool.Name.ToLowerInvariant()) is not null) == isCalendar)
                .ToArray();

            _logger.LogInformation(
                "[MCP Discovery] Discovered {ToolCount} tool(s) from '{Name}': {ToolNames}",
                tools.Length, server.Name,
                string.Join(", ", tools.Select(t => t.Name)));

            McpClient? previousClient;
            lock (_stateLock)
            {
                _clientsByServer.TryGetValue(server.Name, out previousClient);
                _clientsByServer[server.Name] = client;
                foreach (var mcpTool in tools)
                {
                    _serverByTool[mcpTool.Name] = server.Name;
                }
                if (previousClient is not null)
                {
                    _retiredClients.Add((previousClient, DateTimeOffset.UtcNow));
                }
            }

            foreach (var mcpTool in tools)
            {
                var remoteTool = CreateRemoteTool(server, mcpTool);
                if (remoteTool is IParameterEnumConstrainable searchTool
                    && string.Equals(remoteTool.Name, McpCategoryEnumRefresher.SearchToolName, StringComparison.OrdinalIgnoreCase))
                {
                    await _categoryRefresher.ApplyKnownCategoriesAsync(searchTool, stoppingToken);
                }
                _toolRegistry.Register(remoteTool);
                _logger.LogInformation(
                    "[MCP Discovery] Registered remote tool '{ToolName}' from '{ServerName}'",
                    remoteTool.Name, server.Name);
            }

            if (!isCalendar)
                await _categoryRefresher.RefreshAsync(stoppingToken);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            if (client is not null) await DisposeClientAsync(client);
            return false;
        }
        catch (Exception ex)
        {
            if (client is not null) await DisposeClientAsync(client);

            if (logFailureDetails)
            {
                _logger.LogWarning(ex, "[MCP Discovery] Failed to connect to '{Name}'", server.Name);
            }
            else
            {
                _logger.LogWarning(
                    "[MCP Discovery] Failed to connect to '{Name}' ({Error})",
                    server.Name, ex.Message.Length > 200 ? ex.Message[..200] + "…" : ex.Message);
            }
            return false;
        }
    }

    private IToolDefinitionMetadata CreateRemoteTool(McpServerConfig server, McpClientTool tool) =>
        IsCalendarServer(server)
            ? new McpRemoteTool<JsonElement>(tool, new CalendarMcpExecutor(_calendarTokenIssuer, server),
                CalendarMcpArguments.ValidateRead)
            : new McpRemoteTool<string>(tool, new ProductMcpExecutor(tool));

    private static bool IsCalendarServer(McpServerConfig server) =>
        string.Equals(server.Name, "calendar-service", StringComparison.OrdinalIgnoreCase);

    private async Task DisposeExpiredRetiredClientsAsync()
    {
        List<McpClient> expired;
        var cutoff = DateTimeOffset.UtcNow - RetiredClientGracePeriod;
        lock (_stateLock)
        {
            expired = _retiredClients.Where(r => r.RetiredAt <= cutoff).Select(r => r.Client).ToList();
            _retiredClients.RemoveAll(r => r.RetiredAt <= cutoff);
        }

        foreach (var client in expired)
        {
            await DisposeClientAsync(client);
        }
    }

    private async Task DisposeClientAsync(McpClient client)
    {
        try
        {
            await client.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MCP Discovery] Error disposing MCP client");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop the refresh/reconnect loop first so it cannot add a client after cleanup.
        await base.StopAsync(cancellationToken);

        List<McpClient> clientsCopy;
        lock (_stateLock)
        {
            clientsCopy = _clientsByServer.Values.Concat(_retiredClients.Select(r => r.Client)).ToList();
            _clientsByServer.Clear();
            _retiredClients.Clear();
        }

        _logger.LogInformation("[MCP Discovery] Shutting down — disposing {Count} MCP client(s)", clientsCopy.Count);

        foreach (var client in clientsCopy)
        {
            await DisposeClientAsync(client);
        }
    }
}
