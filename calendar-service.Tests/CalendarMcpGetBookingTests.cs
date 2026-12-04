using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Mcp;
using calendar_service.Model;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using Xunit;

namespace calendar_service.Tests;

public sealed class CalendarMcpGetBookingTests
{
    private const string BookingId = "507f1f77bcf86cd799439011";
    private const string MissingId = "507f1f77bcf86cd799439012";
    private const string ReadScope = "calendar:bookings:read";
    private const string AdminScope = "calendar:bookings:read:admin";
    private const string SigningKey = "test-only-signing-key-for-calendar-mcp";

    [Theory]
    [InlineData("ALICE", ReadScope)]
    [InlineData("owner", ReadScope)]
    [InlineData("admin", ReadScope + " " + AdminScope)]
    public async Task GetBooking_ReturnsOnlyModelSafeFieldsForPartiesAndAdmins(string actor, string scope)
    {
        var (app, _) = await StartAsync();
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, actor, scope, timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal("get_booking", Assert.Single(tools).Name);
        var result = await CallAsync(client, BookingId.ToUpperInvariant(), timeout.Token);

        Assert.False(result.IsError);
        var payload = AssertPayload(result);
        Assert.Equal(BookingId, payload.GetProperty("id").GetString());
        Assert.Equal("alice", payload.GetProperty("requesterUsername").GetString());
        Assert.Equal("owner", payload.GetProperty("taskMasterUsername").GetString());
        Assert.False(payload.TryGetProperty("proofFileUrl", out _));
        Assert.False(payload.TryGetProperty("requestMessage", out _));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("alice", "calendar:bookings:write")]
    [InlineData("admin", AdminScope)]
    public async Task GetBooking_RejectsMissingOrInsufficientDelegationBeforeQuery(string? actor, string? scope)
    {
        var (app, collection) = await StartAsync();
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, actor, scope, timeout.Token);

        AssertError("UNAUTHORIZED", await CallAsync(client, BookingId, timeout.Token));
        VerifyNoQuery(collection);
    }

    [Fact]
    public async Task GetBooking_RejectsMalformedAndMissingIdsBeforeQuery()
    {
        var (app, collection) = await StartAsync();
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "alice", ReadScope, timeout.Token);

        AssertError("INVALID_BOOKING_ID", await CallAsync(client, "zzzzzzzzzzzzzzzzzzzzzzzz", timeout.Token));
        AssertError("INVALID_BOOKING_ID", await CallAsync(client, null, timeout.Token));
        VerifyNoQuery(collection);
    }

    [Fact]
    public async Task GetBooking_DoesNotDistinguishMissingFromNonVisibleBooking()
    {
        var (app, _) = await StartAsync();
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "other", ReadScope, timeout.Token);

        var forbidden = await CallAsync(client, BookingId, timeout.Token);
        var missing = await CallAsync(client, MissingId, timeout.Token);

        AssertError("BOOKING_NOT_FOUND", forbidden);
        AssertError("BOOKING_NOT_FOUND", missing);
        Assert.Equal(AssertPayload(missing).GetRawText(), AssertPayload(forbidden).GetRawText());
    }

    private static ValueTask<CallToolResult> CallAsync(McpClient client, string? id, CancellationToken cancellationToken) =>
        client.CallToolAsync("get_booking",
            id is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["id"] = id },
            cancellationToken: cancellationToken);

    private static JsonElement AssertPayload(CallToolResult result)
    {
        var structured = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.Equal(structured.GetRawText(), Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        return structured;
    }

    private static void AssertError(string code, CallToolResult result)
    {
        Assert.True(result.IsError);
        Assert.Equal(code, AssertPayload(result).GetProperty("code").GetString());
    }

    private static void VerifyNoQuery(Mock<IMongoCollection<Booking>> collection) =>
        collection.Verify(c => c.FindAsync(
            It.IsAny<FilterDefinition<Booking>>(), It.IsAny<FindOptions<Booking, Booking>>(),
            It.IsAny<CancellationToken>()), Times.Never);

    private static async Task<(WebApplication App, Mock<IMongoCollection<Booking>> Collection)> StartAsync()
    {
        var collection = new Mock<IMongoCollection<Booking>>();
        collection.SetupGet(c => c.Indexes).Returns(Mock.Of<IMongoIndexManager<Booking>>());
        collection.Setup(c => c.FindAsync(
                It.IsAny<FilterDefinition<Booking>>(), It.IsAny<FindOptions<Booking, Booking>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<Booking> filter, FindOptions<Booking, Booking> _, CancellationToken _) =>
            {
                var args = new RenderArgs<Booking>(BsonSerializer.SerializerRegistry.GetSerializer<Booking>(),
                    BsonSerializer.SerializerRegistry);
                var documents = filter.Render(args)["_id"].AsObjectId == ObjectId.Parse(BookingId)
                    ? new[] { new Booking
                    {
                        Id = BookingId, TaskMasterUsername = "owner", RequesterUsername = "alice",
                        ProofFileUrl = "private", RequestMessage = "private"
                    } }
                    : Array.Empty<Booking>();
                var cursor = new Mock<IAsyncCursor<Booking>>();
                cursor.SetupGet(c => c.Current).Returns(documents);
                cursor.SetupSequence(c => c.MoveNextAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(true).ReturnsAsync(false);
                return cursor.Object;
            });
        var database = new Mock<IMongoDBService>();
        database.Setup(d => d.GetCollection<Booking>("Booking")).Returns(collection.Object);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["CalendarDelegation:SigningKey"] = SigningKey;
        builder.Services.AddOptions<JwtSettings>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<CalendarDelegationValidator>();
        builder.Services.AddSingleton<IMongoDBService>(database.Object);
        builder.Services.AddSingleton<IBookingService, BookingService>();
        builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true)
            .WithTools<CalendarMcpTools>();

        var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return (app, collection);
    }

    private static async Task<McpClient> ConnectAsync(WebApplication app, string? actor, string? scope,
        CancellationToken cancellationToken)
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{app.Urls.Single()}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        };
        if (actor is not null)
        {
            var token = new JwtSecurityTokenHandler().CreateEncodedJwt(new SecurityTokenDescriptor
            {
                Issuer = "ai-assistant-service",
                Audience = "calendar-service",
                TokenType = "calendar-delegation+jwt",
                Subject = new ClaimsIdentity([new Claim("sub", actor), new Claim("scope", scope!)]),
                Expires = DateTime.UtcNow.AddMinutes(1),
                SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256)
            });
            options.AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        }

        return await McpClient.CreateAsync(new HttpClientTransport(options), cancellationToken: cancellationToken);
    }
}
