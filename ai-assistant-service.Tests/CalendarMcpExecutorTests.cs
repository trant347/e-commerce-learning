using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Text.Json;
using ai_assistant_service.Auth;
using ai_assistant_service.Configuration;
using ai_assistant_service.Contracts;
using ai_assistant_service.Services;
using ai_assistant_service.Services.Contracts;
using ai_assistant_service.Services.Mcp;
using ai_assistant_service.Services.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using Xunit;

namespace ai_assistant_service.Tests;

public sealed class CalendarMcpExecutorTests
{
    private const string SigningKey = "test-only-signing-key-for-calendar-execution";
    private static readonly IReadOnlyDictionary<string, string> EmptyArguments = new Dictionary<string, string>();

    [Fact]
    public async Task ConcurrentReads_UseSeparateAuthenticatedSessionsAndDisposeThem()
    {
        await using var stub = await CalendarStub.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var executor = stub.CreateExecutor();

        var results = await Task.WhenAll(
            executor.ExecuteMcpToolAsync("get_booking", new Dictionary<string, string> { ["booking_id"] = "booking-1" },
                CreateContext("alice"), timeout.Token),
            executor.ExecuteMcpToolAsync("list_my_bookings", EmptyArguments, CreateContext("bob"), timeout.Token));

        Assert.Equal("alice", Assert.IsType<JsonElement>(results[0].StructuredContent).GetProperty("actor").GetString());
        Assert.Equal("bob", Assert.IsType<JsonElement>(results[1].StructuredContent).GetProperty("actor").GetString());
        Assert.Equal(2, stub.Sessions.Count);
        Assert.Empty(stub.ActiveSessions);
        Assert.All(stub.Sessions.Values, session => Assert.Equal("calendar:bookings:read", session.Scope));
        Assert.Collection(stub.Calls.OrderBy(call => call.Actor),
            call =>
            {
                Assert.Equal(("alice", "get_booking"), (call.Actor, call.Tool));
                Assert.Equal("booking-1", Assert.Single(call.Arguments.EnumerateObject()).Value.GetString());
            },
            call =>
            {
                Assert.Equal(("bob", "list_my_bookings"), (call.Actor, call.Tool));
                Assert.Empty(call.Arguments.EnumerateObject());
            });
    }

    [Theory]
    [InlineData("get_booking", null)]
    [InlineData("list_my_bookings", null)]
    [InlineData("get_taskmaster_availability", null)]
    [InlineData("get_booking", "UNAUTHORIZED")]
    [InlineData("get_booking", "offline")]
    [InlineData("get_negotiation", null)]
    [InlineData("list_my_negotiations", null)]
    [InlineData("get_negotiation", "NEGOTIATION_NOT_FOUND")]
    [InlineData("get_negotiation", "INVALID_NEGOTIATION_ID")]
    public async Task ChatUsesDiscoveredCalendarToolsAndDoesNotAskModelToInterpretFailures(string tool, string? failure)
    {
        await using var stub = await CalendarStub.StartAsync(failure);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var registry = new ToolRegistry([]);
        using var discovery = CreateDiscovery(stub.CreateConfiguration(), registry);
        await discovery.StartAsync(timeout.Token);
        await discovery.ExecuteTask!.WaitAsync(timeout.Token);

        Assert.Equal(new[] { "get_booking", "get_negotiation", "get_taskmaster_availability", "list_my_bookings", "list_my_negotiations" },
            registry.All.Select(definition => definition.Name).Order(StringComparer.Ordinal));
        var model = new Mock<ITaskChatModelClient>(MockBehavior.Strict);
        model.SetupGet(client => client.Profile).Returns(new TaskModelProfile("chat", "ollama", "test", 5, 10, 128));
        var rounds = 0;
        model.Setup(client => client.ChatAsync(It.IsAny<IReadOnlyList<ChatModelMessage>>(),
                It.IsAny<IReadOnlyList<ChatModelTool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ChatModelMessage> messages, IReadOnlyList<ChatModelTool> tools, CancellationToken _) =>
            {
                if (++rounds == 1)
                {
                    Assert.DoesNotContain(tools, definition => definition.Name == "get_bookings");
                    Assert.Contains("Only use successful calendar tool results", messages[0].Content);
                    var schema = Assert.Single(tools.Where(definition => definition.Name == "list_my_bookings")).Parameters;
                    Assert.Equal("string", schema.GetProperty("properties").GetProperty("status").GetProperty("type").GetString());
                    var args = tool switch
                    {
                        "get_booking" or "get_negotiation" => new Dictionary<string, JsonElement>
                            { ["id"] = JsonSerializer.SerializeToElement("507f1f77bcf86cd799439011") },
                        "get_taskmaster_availability" => new Dictionary<string, JsonElement>
                        {
                            ["taskMasterId"] = JsonSerializer.SerializeToElement("507f1f77bcf86cd799439012"),
                            ["start"] = JsonSerializer.SerializeToElement("2030-03-10T09:00Z"),
                            ["end"] = JsonSerializer.SerializeToElement("2030-03-10T12:00Z")
                        },
                        "list_my_bookings" => new Dictionary<string, JsonElement>
                            { ["status"] = JsonSerializer.SerializeToElement<string?>(null) },
                        _ => new Dictionary<string, JsonElement>()
                    };
                    return new ChatModelResponse(new ChatModelMessage("assistant", null,
                        [new ChatModelToolCall("read", tool, args)]));
                }

                var toolMessage = Assert.Single(messages.Where(message => message.Role == "tool"));
                Assert.Equal("""{"actor":"alice"}""", toolMessage.Content);
                return new ChatModelResponse(new ChatModelMessage("assistant", "Verified calendar information."));
            });
        var resolver = Mock.Of<ITaskChatModelResolver>(resolver => resolver.Resolve("chat") == model.Object);
        var assistant = new AiAssistantService(
            new AssistantPrompt(Options.Create(new PromptOptions { SystemPrompt = "Test." })),
            resolver, registry, NullLogger<AiAssistantService>.Instance, Mock.Of<ISearchOrchestrator>());
        var response = await assistant.ChatAsync(new ChatRequest { Message = "Check calendar information" },
            CreateContext("alice"), timeout.Token);

        Assert.Equal(failure is null ? 2 : 1, rounds);
        Assert.Equal(failure is null ? [tool] : Array.Empty<string>(), response.Sources);
        Assert.Equal(failure switch
        {
            "UNAUTHORIZED" => "I couldn't verify that you're authorized to access this calendar information.",
            "NEGOTIATION_NOT_FOUND" => "I couldn't find a negotiation you can access with that ID.",
            "INVALID_NEGOTIATION_ID" => "Please provide a valid negotiation ID.",
            "offline" => CalendarToolFailure.UnavailableAnswer,
            _ => "Verified calendar information."
        }, response.Answer);
        var call = Assert.Single(stub.Calls);
        Assert.Equal(("alice", tool), (call.Actor, call.Tool));
        Assert.Equal(tool switch
        {
            "get_booking" or "get_negotiation" => ["id"],
            "get_taskmaster_availability" => ["taskMasterId", "start", "end"],
            _ => Array.Empty<string>()
        }, call.Arguments.EnumerateObject().Select(property => property.Name));
        Assert.Contains(stub.Sessions.Values, session => session == ("discovery", string.Empty));
        Assert.Contains(stub.Sessions.Values, session => session == ("alice", tool switch
        {
            "get_taskmaster_availability" => "calendar:availability:read",
            "get_negotiation" or "list_my_negotiations" => "calendar:negotiations:read",
            _ => "calendar:bookings:read"
        }));
        await discovery.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task Discovery_DoesNotRegisterNegotiationReadsAdvertisedByAnotherServer()
    {
        await using var stub = await CalendarStub.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var registry = new ToolRegistry([]);
        var configuration = stub.CreateConfiguration("not-calendar");
        using var discovery = CreateDiscovery(configuration, registry);
        await discovery.StartAsync(timeout.Token);
        await discovery.ExecuteTask!.WaitAsync(timeout.Token);

        Assert.Null(registry.Get("get_negotiation"));
        Assert.Null(registry.Get("list_my_negotiations"));
        Assert.Contains(stub.Sessions.Values, session => session == ("discovery", string.Empty));
        Assert.Empty(stub.Calls);
        await discovery.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task DeniedExecution_DoesNotOpenSession()
    {
        await using var stub = await CalendarStub.StartAsync();
        var executor = stub.CreateExecutor();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecuteMcpToolAsync("get_booking", EmptyArguments,
                new ToolExecutionContext("alice", ["calendar:bookings:read"], "trace"), CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecuteMcpToolAsync("get_negotiation", EmptyArguments,
                new ToolExecutionContext("alice", ["calendar:negotiations:read"], "trace"), CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecuteMcpToolAsync("send_offer", EmptyArguments, CreateContext("alice"), CancellationToken.None));

        Assert.Equal(0, stub.RequestCount);
    }

    private static McpToolDiscoveryService CreateDiscovery(IConfiguration config, ToolRegistry registry)
    {
        var categoryOptions = Options.Create(new CategoryResolutionOptions());
        var categories = new McpCategoryEnumRefresher(registry, categoryOptions,
            new CategoryCatalogSnapshotStore(categoryOptions, TimeProvider.System), TimeProvider.System,
            NullLogger<McpCategoryEnumRefresher>.Instance);
        return new McpToolDiscoveryService(config,
            Options.Create(new McpDiscoveryOptions { CategoryRefreshIntervalSeconds = 0 }),
            registry, categories, new CalendarDelegationTokenIssuer(config, TimeProvider.System),
            NullLogger<McpToolDiscoveryService>.Instance);
    }

    [Fact]
    public async Task Cancellation_ClosesTheInitializedSession()
    {
        await using var stub = await CalendarStub.StartAsync();
        using var cancellation = new CancellationTokenSource();
        var operation = stub.CreateExecutor().ExecuteMcpToolAsync("get_booking",
            new Dictionary<string, string> { ["booking_id"] = "slow" },
            CreateContext("alice"), cancellation.Token);

        try
        {
            await stub.SlowCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => operation.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Single(stub.Sessions);
            Assert.Empty(stub.ActiveSessions);
        }
        finally
        {
            cancellation.Cancel();
            stub.ReleaseSlowCall.TrySetResult();
        }
    }

    private static ToolExecutionContext CreateContext(string actor) =>
        ToolExecutionContext.ForAuthenticatedChat(new StubUserAccessor(actor), "trace");

    private sealed class StubUserAccessor(string actor) : ICurrentUserAccessor
    {
        public CurrentUser GetRequiredUser() => new(actor, [])
        {
            Scopes = ["unrelated:scope"]
        };
    }

    private sealed class CalendarStub(WebApplication app, string? failure) : IAsyncDisposable
    {
        private readonly JwtSecurityTokenHandler _jwt = new() { MapInboundClaims = false };
        private readonly TokenValidationParameters _validation = new()
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
            ValidIssuer = "ai-assistant-service",
            ValidAudience = "calendar-service",
            ValidTypes = ["calendar-delegation+jwt"]
        };
        private int _requests;
        public int RequestCount => Volatile.Read(ref _requests);
        public readonly ConcurrentDictionary<string, (string Actor, string Scope)> Sessions = new();
        public readonly ConcurrentDictionary<string, byte> ActiveSessions = new();
        public readonly ConcurrentQueue<(string Actor, string Tool, JsonElement Arguments)> Calls = new();
        public readonly TaskCompletionSource SlowCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseSlowCall = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<CalendarStub> StartAsync(string? failure = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var stub = new CalendarStub(app, failure);
            app.MapMethods("/internal/calendar/mcp", ["POST", "DELETE"], stub.HandleAsync);
            await app.StartAsync();
            return stub;
        }

        public CalendarMcpExecutor CreateExecutor() => new(
            new CalendarDelegationTokenIssuer(CreateConfiguration(), TimeProvider.System),
            new McpServerConfig
            {
                Name = "calendar-service",
                Endpoint = $"{app.Urls.Single()}/internal/calendar/mcp",
                TransportMode = HttpTransportMode.StreamableHttp
            });

        public IConfiguration CreateConfiguration(string serverName = "calendar-service") => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CalendarDelegation:SigningKey"] = SigningKey,
                ["McpServers:0:Name"] = serverName,
                ["McpServers:0:Endpoint"] = $"{app.Urls.Single()}/internal/calendar/mcp",
                ["McpServers:0:TransportMode"] = "StreamableHttp"
            }).Build();

        public ValueTask DisposeAsync() => app.DisposeAsync();

        private async Task<IResult> HandleAsync(HttpRequest request)
        {
            Interlocked.Increment(ref _requests);
            var header = request.Headers.Authorization.ToString();
            var principal = header.StartsWith("Bearer ", StringComparison.Ordinal)
                ? _jwt.ValidateToken(header["Bearer ".Length..], _validation, out _)
                : null;
            var actor = principal?.FindFirst("sub")?.Value ?? "discovery";
            var scope = string.Join(' ', principal?.FindAll("scope").Select(claim => claim.Value) ?? []);
            var sessionId = request.Headers["Mcp-Session-Id"].ToString();

            if (HttpMethods.IsDelete(request.Method))
                return Sessions.TryGetValue(sessionId, out var owner) && owner == (actor, scope)
                    && ActiveSessions.TryRemove(sessionId, out _) ? Results.NoContent() : Results.Unauthorized();

            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            var message = document.RootElement;
            var method = message.GetProperty("method").GetString();
            if (method == "initialize")
            {
                sessionId = Guid.NewGuid().ToString("N");
                Sessions[sessionId] = (actor, scope);
                ActiveSessions[sessionId] = 0;
                request.HttpContext.Response.Headers["Mcp-Session-Id"] = sessionId;
                return Reply(message, new
                {
                    protocolVersion = message.GetProperty("params").GetProperty("protocolVersion").GetString(),
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "calendar-stub", version = "1" }
                });
            }

            if (!Sessions.TryGetValue(sessionId, out var session) || session != (actor, scope)
                || !ActiveSessions.ContainsKey(sessionId))
                return Results.Unauthorized();
            if (!message.TryGetProperty("id", out _))
                return Results.StatusCode(StatusCodes.Status202Accepted);
            if (method == "tools/list")
                return Reply(message, new
                {
                    tools = new[] { "get_booking", "list_my_bookings", "get_taskmaster_availability", "get_negotiation", "list_my_negotiations" }
                        .Select(name => new
                        {
                            name,
                            description = $"Caller-authorized {name}.",
                            inputSchema = name == "list_my_bookings"
                                ? JsonSerializer.SerializeToElement(new
                                {
                                    type = "object",
                                    properties = new { status = new { type = new[] { "string", "null" } } }
                                })
                                : JsonSerializer.SerializeToElement(new { type = "object" })
                        })
                });
            if (method != "tools/call")
                return Results.BadRequest();
            if (principal is null)
                return Results.Unauthorized();

            var parameters = message.GetProperty("params");
            var arguments = parameters.GetProperty("arguments").Clone();
            Calls.Enqueue((actor, parameters.GetProperty("name").GetString()!, arguments));
            if (arguments.TryGetProperty("booking_id", out var bookingId) && bookingId.GetString() == "slow")
            {
                SlowCallStarted.TrySetResult();
                await ReleaseSlowCall.Task;
            }

            if (failure == "offline")
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (failure is not null)
                return Reply(message, new
                {
                    isError = true,
                    structuredContent = new { code = failure },
                    content = new[] { new { type = "text", text = "private diagnostic" } }
                });
            return Reply(message, new
            {
                structuredContent = new { actor },
                content = new[] { new { type = "text", text = actor } }
            });
        }

        private static IResult Reply(JsonElement message, object result) =>
            Results.Json(new { jsonrpc = "2.0", id = message.GetProperty("id").Clone(), result });
    }
}
