using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Text.Json;
using ai_assistant_service.Auth;
using ai_assistant_service.Services.Mcp;
using ai_assistant_service.Services.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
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

        Assert.Equal("alice", Assert.IsType<TextContentBlock>(Assert.Single(results[0].Content)).Text);
        Assert.Equal("bob", Assert.IsType<TextContentBlock>(Assert.Single(results[1].Content)).Text);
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

    [Fact]
    public async Task DeniedExecution_DoesNotOpenSession()
    {
        await using var stub = await CalendarStub.StartAsync();
        var executor = stub.CreateExecutor();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecuteMcpToolAsync("get_booking", EmptyArguments,
                new ToolExecutionContext("alice", ["calendar:bookings:read"], "trace"), CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecuteMcpToolAsync("send_offer", EmptyArguments, CreateContext("alice"), CancellationToken.None));

        Assert.Equal(0, stub.RequestCount);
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

    private sealed class CalendarStub(WebApplication app) : IAsyncDisposable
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

        public static async Task<CalendarStub> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var stub = new CalendarStub(app);
            app.MapMethods("/internal/calendar/mcp", ["POST", "DELETE"], stub.HandleAsync);
            await app.StartAsync();
            return stub;
        }

        public CalendarMcpExecutor CreateExecutor() => new(
            new CalendarDelegationTokenIssuer(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["CalendarDelegation:SigningKey"] = SigningKey }).Build(),
                TimeProvider.System),
            new McpServerConfig
            {
                Name = "calendar-service",
                Endpoint = $"{app.Urls.Single()}/internal/calendar/mcp",
                TransportMode = HttpTransportMode.StreamableHttp
            });

        public ValueTask DisposeAsync() => app.DisposeAsync();

        private async Task<IResult> HandleAsync(HttpRequest request)
        {
            Interlocked.Increment(ref _requests);
            var header = request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
                return Results.Unauthorized();
            var principal = _jwt.ValidateToken(header["Bearer ".Length..], _validation, out _);
            var actor = principal.FindFirst("sub")!.Value;
            var scope = string.Join(' ', principal.FindAll("scope").Select(claim => claim.Value));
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
            if (method != "tools/call")
                return Results.BadRequest();

            var parameters = message.GetProperty("params");
            var arguments = parameters.GetProperty("arguments").Clone();
            Calls.Enqueue((actor, parameters.GetProperty("name").GetString()!, arguments));
            if (arguments.TryGetProperty("booking_id", out var bookingId) && bookingId.GetString() == "slow")
            {
                SlowCallStarted.TrySetResult();
                await ReleaseSlowCall.Task;
            }

            return Reply(message, new { content = new[] { new { type = "text", text = actor } } });
        }

        private static IResult Reply(JsonElement message, object result) =>
            Results.Json(new { jsonrpc = "2.0", id = message.GetProperty("id").Clone(), result });
    }
}
