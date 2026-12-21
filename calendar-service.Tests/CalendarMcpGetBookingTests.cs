using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Mcp;
using calendar_service.Model;
using calendar_service.Services.Clients;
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
    private const string AvailabilityScope = "calendar:availability:read";
    private const string NegotiationsScope = "calendar:negotiations:read";
    private const string SigningKey = "test-only-signing-key-for-calendar-mcp";
    private const string MarketplaceKey = "test-only-marketplace-key-for-calendar-mcp";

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
        Assert.Equal(new[] { "get_booking", "get_negotiation", "get_taskmaster_availability", "list_my_bookings", "list_my_negotiations" },
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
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
    public async Task NegotiationReads_UseSignedRequesterAndExposeOnlyThePublicResponse()
    {
        var negotiation = CreateNegotiation();
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        repository.Setup(repo => repo.GetByIdAsync(BookingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(negotiation);
        repository.Setup(repo => repo.ListForRequesterAsync("alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync([negotiation]);
        var (app, _) = await StartAsync(negotiationRepository: repository.Object);
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "alice", NegotiationsScope, timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        var get = Assert.Single(tools, tool => tool.Name == "get_negotiation");
        var list = Assert.Single(tools, tool => tool.Name == "list_my_negotiations");
        Assert.Equal("id", Assert.Single(get.JsonSchema.GetProperty("properties").EnumerateObject()).Name);
        if (list.JsonSchema.TryGetProperty("properties", out var listProperties))
            Assert.Empty(listProperties.EnumerateObject());
        var detail = await client.CallToolAsync("get_negotiation",
            new Dictionary<string, object?> { ["id"] = BookingId.ToUpperInvariant(), ["actor"] = "other" },
            cancellationToken: timeout.Token);
        var listing = await client.CallToolAsync("list_my_negotiations",
            new Dictionary<string, object?> { ["requesterUsername"] = "other" }, cancellationToken: timeout.Token);

        Assert.False(detail.IsError);
        Assert.False(listing.IsError);
        var payload = AssertPayload(detail);
        Assert.Equal(payload.GetRawText(), Assert.Single(AssertPayload(listing).GetProperty("negotiations")
            .EnumerateArray()).GetRawText());
        Assert.Equal(BookingId, payload.GetProperty("id").GetString());
        Assert.Equal("COUNTERED", payload.GetProperty("status").GetString());
        Assert.Equal(2, payload.GetProperty("currentOfferVersion").GetInt32());
        Assert.Equal(42.50m, payload.GetProperty("currentOffer").GetProperty("ratePerHour").GetDecimal());
        Assert.Equal(new[] { "createdAtUtc", "currentOffer", "currentOfferVersion", "expiresAtUtc",
                "id", "offers", "status", "taskMasterId", "updatedAtUtc" },
            payload.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("other")]
    public async Task NegotiationReads_HideNegotiationsWhenCallerIsNotTheRequester(string actor)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        repository.Setup(repo => repo.GetByIdAsync(BookingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateNegotiation());
        repository.Setup(repo => repo.GetByIdAsync(MissingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Negotiation?)null);
        repository.Setup(repo => repo.ListForRequesterAsync(actor, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var (app, _) = await StartAsync(negotiationRepository: repository.Object);
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, actor, $"{NegotiationsScope} {ReadScope} {AdminScope}", timeout.Token);

        var hidden = await client.CallToolAsync("get_negotiation",
            new Dictionary<string, object?> { ["id"] = BookingId, ["requesterUsername"] = "alice" },
            cancellationToken: timeout.Token);
        var missing = await client.CallToolAsync("get_negotiation",
            new Dictionary<string, object?> { ["id"] = MissingId }, cancellationToken: timeout.Token);
        var listing = await client.CallToolAsync("list_my_negotiations", cancellationToken: timeout.Token);

        AssertError("NEGOTIATION_NOT_FOUND", hidden);
        AssertError("NEGOTIATION_NOT_FOUND", missing);
        var payload = AssertPayload(hidden);
        Assert.Equal(AssertPayload(missing).GetRawText(), payload.GetRawText());
        Assert.Equal(new[] { "code", "message" }, payload.EnumerateObject().Select(property => property.Name));
        Assert.False(listing.IsError);
        Assert.Empty(AssertPayload(listing).GetProperty("negotiations").EnumerateArray());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("alice", ReadScope + " " + AdminScope)]
    [InlineData("alice", NegotiationsScope, true)]
    public async Task NegotiationReads_RejectMissingOrWrongDelegationBeforeQuery(
        string? actor, string? scope, bool marketplace = false)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        var (app, _) = await StartAsync(negotiationRepository: repository.Object);
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, actor, scope, timeout.Token, marketplace);

        AssertError("UNAUTHORIZED", await client.CallToolAsync("get_negotiation",
            new Dictionary<string, object?> { ["id"] = BookingId }, cancellationToken: timeout.Token));
        AssertError("UNAUTHORIZED", await client.CallToolAsync("list_my_negotiations", cancellationToken: timeout.Token));
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-object-id")]
    public async Task GetNegotiation_RejectsMissingOrMalformedIdBeforeQuery(string? id)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        var (app, _) = await StartAsync(negotiationRepository: repository.Object);
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "alice", NegotiationsScope, timeout.Token);

        var arguments = id is null ? null : new Dictionary<string, object?> { ["id"] = id };
        AssertError("INVALID_NEGOTIATION_ID", await client.CallToolAsync("get_negotiation", arguments,
            cancellationToken: timeout.Token));
        repository.VerifyNoOtherCalls();
    }

    private static Negotiation CreateNegotiation()
    {
        var current = new OfferRevision
        {
            OfferId = "offer-2", Version = 2, ProposedBy = OfferRevision.ProposedByTaskMaster,
            RatePerHour = 42.50m, Currency = "USD", Message = "Public to participants only"
        };
        return new Negotiation
        {
            Id = BookingId, RequesterUsername = "alice", TaskMasterUsername = "owner", TaskMasterId = MissingId,
            Status = Negotiation.StatusCountered, CurrentOfferVersion = current.Version, CurrentOfferId = current.OfferId,
            Offers = [current with { OfferId = "offer-1", Version = 1, ProposedBy = OfferRevision.ProposedByRequester }, current]
        };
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

    [Theory]
    [InlineData(20, false, " accepted ")]
    [InlineData(21, true, " accepted ")]
    [InlineData(20, false, null)]
    public async Task ListMyBookings_ReturnsBoundedResultsForTheSignedRequester(int matched, bool hasMore, string? status)
    {
        BsonDocument? query = null;
        FindOptions<Booking, Booking>? options = null;
        var (app, _) = await StartAsync((filter, find) =>
        {
            query = filter;
            options = find;
            return Enumerable.Range(0, matched).Select(i => new Booking
            {
                Id = (matched - i).ToString("x24"), RequesterUsername = "alice",
                Status = Booking.StatusAccepted, ProofFileUrl = "private"
            }).ToArray();
        });
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "ALICE", $"{ReadScope} {AdminScope}", timeout.Token);

        var result = await client.CallToolAsync("list_my_bookings",
            new Dictionary<string, object?>
            {
                ["status"] = JsonSerializer.SerializeToElement(status),
                ["requesterUsername"] = "other"
            },
            cancellationToken: timeout.Token);

        Assert.False(result.IsError);
        Assert.Equal("alice", query!["RequesterUsername"].AsString);
        if (status is null)
            Assert.False(query.Contains("Status"));
        else
            Assert.Equal(Booking.StatusAccepted, query["Status"].AsString);
        Assert.Equal(21, options!.Limit);
        var sort = options.Sort!.Render(new RenderArgs<Booking>(
            BsonSerializer.SerializerRegistry.GetSerializer<Booking>(), BsonSerializer.SerializerRegistry));
        Assert.Equal(new BsonDocument { { "CreatedAt", -1 }, { "_id", -1 } }, sort);
        var payload = AssertPayload(result);
        Assert.Equal(hasMore, payload.GetProperty("hasMore").GetBoolean());
        var bookings = payload.GetProperty("bookings").EnumerateArray().ToArray();
        Assert.Equal(20, bookings.Length);
        Assert.Equal(matched.ToString("x24"), bookings[0].GetProperty("id").GetString());
        Assert.False(bookings[0].TryGetProperty("proofFileUrl", out _));
    }

    [Fact]
    public async Task GetTaskMasterAvailability_ReportsOccupiedTimeInsideTheRequestedRange()
    {
        BsonDocument? query = null;
        var day = new DateTime(2030, 3, 10, 0, 0, 0, DateTimeKind.Utc);
        var (app, _) = await StartAsync((filter, _) =>
        {
            query = filter;
            return
            [
                new Booking { SlotStart = day.AddHours(11), DurationHours = 2 },
                new Booking { SlotStart = day.AddHours(7), DurationHours = 2 },
                new Booking { SlotStart = day.AddHours(8), DurationHours = 2 }
            ];
        });
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "alice", AvailabilityScope, timeout.Token);

        var result = await client.CallToolAsync("get_taskmaster_availability", new Dictionary<string, object?>
        {
            ["taskMasterId"] = BookingId.ToUpperInvariant(), ["start"] = "2030-03-10T10:00+01:00", ["end"] = "2030-03-10T12:00Z"
        }, cancellationToken: timeout.Token);

        Assert.False(result.IsError);
        Assert.Equal(BookingId, query!["TaskMasterId"].AsString);
        Assert.Equal(day.AddHours(12), query["SlotStart"]["$lt"].ToUniversalTime());
        Assert.Equal(day.AddHours(9 - Booking.MaxDurationHours), query["SlotStart"]["$gte"].ToUniversalTime());
        Assert.Equal(new BsonArray { Booking.StatusAccepted, Booking.StatusInProgress, Booking.StatusImplemented,
            Booking.StatusCompleted }, query["Status"]["$in"]);
        var payload = AssertPayload(result);
        Assert.Equal(day.AddHours(9), payload.GetProperty("start").GetDateTime());
        Assert.Collection(payload.GetProperty("occupied").EnumerateArray(),
            slot => AssertInterval(slot, day.AddHours(9), day.AddHours(10)),
            slot => AssertInterval(slot, day.AddHours(11), day.AddHours(12)));
    }

    [Fact]
    public async Task AdditionalReads_RejectWrongScopesAndInvalidInputsBeforeQuery()
    {
        var (app, collection) = await StartAsync();
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var bookingClient = await ConnectAsync(app, "alice", ReadScope, timeout.Token);
        await using var availabilityClient = await ConnectAsync(app, "alice", AvailabilityScope, timeout.Token);

        AssertError("UNAUTHORIZED", await bookingClient.CallToolAsync("get_taskmaster_availability",
            cancellationToken: timeout.Token));
        AssertError("UNAUTHORIZED", await availabilityClient.CallToolAsync("list_my_bookings",
            cancellationToken: timeout.Token));
        AssertError("INVALID_BOOKING_STATUS", await bookingClient.CallToolAsync("list_my_bookings",
            new Dictionary<string, object?> { ["status"] = "UNKNOWN" }, cancellationToken: timeout.Token));
        AssertError("INVALID_TASKMASTER_ID", await availabilityClient.CallToolAsync("get_taskmaster_availability",
            cancellationToken: timeout.Token));
        foreach (var (start, end) in new[]
        {
            ("2030-03-10T09:00", "2030-03-10T12:00Z"),
            ("2030-03-10T09:00Z", "2030-03-10T09:00Z"),
            ("2030-03-10T09:00Z", "2030-05-10T09:00Z")
        })
            AssertError("INVALID_AVAILABILITY_RANGE", await availabilityClient.CallToolAsync("get_taskmaster_availability",
                new Dictionary<string, object?> { ["taskMasterId"] = BookingId, ["start"] = start, ["end"] = end },
                cancellationToken: timeout.Token));
        VerifyNoQuery(collection);
    }

    [Theory]
    [InlineData("2030-03-01T09:00+01:00", "2030-04-01T09:00+01:00", true)]
    [InlineData("2030-03-01T09:00+01:00", "2030-04-01T09:00Z", false)]
    [InlineData("2030-03-01T09:00Z", "2030-04-01T09:30+01:00", true)]
    public async Task GetTaskMasterAvailability_ExerciseRangeContract(string start, string end, bool expectedSuccess)
    {
        var (app, collection) = await StartAsync((_, _) => []);
        await using var host = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, "alice", AvailabilityScope, timeout.Token);

        var result = await client.CallToolAsync("get_taskmaster_availability", new Dictionary<string, object?>
        {
            ["taskMasterId"] = BookingId, ["start"] = start, ["end"] = end
        }, cancellationToken: timeout.Token);

        if (expectedSuccess)
            Assert.False(result.IsError);
        else
        {
            AssertError("INVALID_AVAILABILITY_RANGE", result);
            VerifyNoQuery(collection);
        }
    }

    private static void AssertInterval(JsonElement slot, DateTime start, DateTime end)
    {
        Assert.Equal(new[] { "start", "end" }, slot.EnumerateObject().Select(property => property.Name));
        Assert.Equal(start, slot.GetProperty("start").GetDateTime());
        Assert.Equal(end, slot.GetProperty("end").GetDateTime());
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

    private static async Task<(WebApplication App, Mock<IMongoCollection<Booking>> Collection)> StartAsync(
        Func<BsonDocument, FindOptions<Booking, Booking>, IEnumerable<Booking>>? find = null,
        INegotiationRepository? negotiationRepository = null)
    {
        var collection = new Mock<IMongoCollection<Booking>>();
        collection.SetupGet(c => c.Indexes).Returns(Mock.Of<IMongoIndexManager<Booking>>());
        collection.Setup(c => c.FindAsync(
                It.IsAny<FilterDefinition<Booking>>(), It.IsAny<FindOptions<Booking, Booking>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<Booking> filter, FindOptions<Booking, Booking> options, CancellationToken _) =>
            {
                var args = new RenderArgs<Booking>(BsonSerializer.SerializerRegistry.GetSerializer<Booking>(),
                    BsonSerializer.SerializerRegistry);
                var query = filter.Render(args);
                var documents = find?.Invoke(query, options)
                    ?? (query["_id"].AsObjectId == ObjectId.Parse(BookingId)
                    ? [new Booking
                    {
                        Id = BookingId, TaskMasterUsername = "owner", RequesterUsername = "alice",
                        ProofFileUrl = "private", RequestMessage = "private"
                    }]
                    : []);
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
        builder.Services.Configure<JwtSettings>(settings => settings.Secret = MarketplaceKey);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<CalendarDelegationValidator>();
        builder.Services.AddSingleton<IMongoDBService>(database.Object);
        builder.Services.AddSingleton<IBookingService, BookingService>();
        builder.Services.AddSingleton(negotiationRepository ?? Mock.Of<INegotiationRepository>());
        builder.Services.AddSingleton(Mock.Of<ITaskMasterApiClient>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<INegotiationService, NegotiationService>();
        builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true)
            .WithTools<CalendarMcpTools>();

        var app = builder.Build();
        app.UseMiddleware<JwtAuthMiddleware>();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return (app, collection);
    }

    private static async Task<McpClient> ConnectAsync(WebApplication app, string? actor, string? scope,
        CancellationToken cancellationToken, bool marketplace = false)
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
                Issuer = marketplace ? null : "ai-assistant-service",
                Audience = marketplace ? null : "calendar-service",
                TokenType = marketplace ? "JWT" : "calendar-delegation+jwt",
                Subject = new ClaimsIdentity([new Claim("sub", actor), new Claim("scope", scope!)]),
                Expires = DateTime.UtcNow.AddMinutes(1),
                SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(marketplace ? MarketplaceKey : SigningKey)),
                    SecurityAlgorithms.HmacSha256)
            });
            options.AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        }

        return await McpClient.CreateAsync(new HttpClientTransport(options), cancellationToken: cancellationToken);
    }
}
