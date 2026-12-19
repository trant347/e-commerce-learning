using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Controllers;
using calendar_service.Model;
using calendar_service.Services.Clients;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace calendar_service.Tests;

public sealed class NegotiationHttpTests : IAsyncLifetime
{
    private const string Route = "/api/negotiations";
    private const string InboxRoute = "/api/taskmasters/me/negotiations";
    private const string SigningKey = "calendar-negotiation-test-signing-key";
    private const string Profile = """{"id":"profile-1","ownerUsername":"bob"}""";
    private const string ValidBody = """
        {"taskMasterId":"profile-1","slotStartUtc":"2030-07-12T15:00:00Z",
         "durationHours":2,"ratePerHour":45.50,"currency":"USD",
         "expiresAtUtc":"2030-07-11T19:00:00Z","message":"  Bring a ladder.  "}
        """;
    private static readonly DateTime Now = new(2030, 7, 10, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Slot = new(2030, 7, 12, 15, 0, 0, DateTimeKind.Utc);

    private readonly Mock<INegotiationRepository> _repository = new(MockBehavior.Strict);
    private readonly Mock<IBookingService> _bookings = new(MockBehavior.Strict);
    private readonly ProductHandler _product = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private HttpClient _productClient = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(BookingController).Assembly);
        builder.Services.Configure<JwtSettings>(settings => settings.Secret = SigningKey);
        builder.Services.AddSingleton(_repository.Object);
        builder.Services.AddSingleton(_bookings.Object);
        builder.Services.AddSingleton<TimeProvider>(new FixedClock());
        _productClient = new HttpClient(_product) { BaseAddress = new Uri("http://product.test") };
        builder.Services.AddSingleton<ITaskMasterApiClient>(
            new TaskMasterApiClient(_productClient, NullLogger<TaskMasterApiClient>.Instance));
        builder.Services.AddScoped<INegotiationService, NegotiationService>();

        _app = builder.Build();
        _app.UseMiddleware<JwtAuthMiddleware>();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    [Fact]
    public async Task Create_ReturnsDraftAndDetailLocationWithoutBookingOrNotification()
    {
        Negotiation? stored = null;
        var token = Token();
        _repository.Setup(repo => repo.CreateAsync(It.IsAny<Negotiation>(), It.IsAny<CancellationToken>()))
            .Callback<Negotiation, CancellationToken>((draft, _) => stored = draft)
            .Returns(Task.CompletedTask);
        ExpectAvailability();

        using var response = await PostAsync(
            ValidBody.Replace("\"taskMasterId\"", "\"requesterUsername\":\"mallory\",\"taskMasterUsername\":\"mallory\",\"taskMasterId\""),
            token);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(stored);
        Assert.Equal(("alice", "bob"), (stored.RequesterUsername, stored.TaskMasterUsername));
        Assert.Null(stored.BookingId);
        Assert.Equal("negotiations/" + stored.Id, response.Headers.Location?.OriginalString);
        var gatewayCollection = new Uri("https://gateway.test/calendar-service/api/negotiations");
        Assert.Equal($"/calendar-service/api/negotiations/{stored.Id}",
            new Uri(gatewayCollection, response.Headers.Location!).AbsolutePath);
        Assert.Equal(("/products/profile-1", token), Assert.Single(_product.Requests));

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var draft = document.RootElement;
        Assert.Equal(new[]
        {
            "createdAtUtc", "currentOffer", "currentOfferVersion", "expiresAtUtc",
            "id", "offers", "status", "taskMasterId", "updatedAtUtc"
        }, Names(draft));
        Assert.Equal(stored.Id, draft.GetProperty("id").GetString());
        Assert.Equal("profile-1", draft.GetProperty("taskMasterId").GetString());
        Assert.Equal("DRAFT", draft.GetProperty("status").GetString());
        Assert.Equal(1, draft.GetProperty("currentOfferVersion").GetInt32());
        Assert.Equal("2030-07-11T19:00:00Z", draft.GetProperty("expiresAtUtc").GetString());
        Assert.Equal("2030-07-10T10:00:00Z", draft.GetProperty("createdAtUtc").GetString());
        Assert.Equal("2030-07-10T10:00:00Z", draft.GetProperty("updatedAtUtc").GetString());
        var offer = draft.GetProperty("currentOffer");
        Assert.Equal(offer.GetRawText(), Assert.Single(draft.GetProperty("offers").EnumerateArray()).GetRawText());
        Assert.Equal(new[]
        {
            "createdAtUtc", "currency", "durationHours", "expiresAtUtc", "message",
            "offerId", "proposedBy", "ratePerHour", "slotStartUtc", "version"
        }, Names(offer));
        Assert.Equal(stored.CurrentOfferId, offer.GetProperty("offerId").GetString());
        Assert.Equal(1, offer.GetProperty("version").GetInt32());
        Assert.Equal("REQUESTER", offer.GetProperty("proposedBy").GetString());
        Assert.Equal("2030-07-12T15:00:00Z", offer.GetProperty("slotStartUtc").GetString());
        Assert.Equal(2, offer.GetProperty("durationHours").GetInt32());
        Assert.Equal(45.50m, offer.GetProperty("ratePerHour").GetDecimal());
        Assert.Equal("USD", offer.GetProperty("currency").GetString());
        Assert.Equal("Bring a ladder.", offer.GetProperty("message").GetString());
        Assert.Equal("2030-07-10T10:00:00Z", offer.GetProperty("createdAtUtc").GetString());
        Assert.Equal("2030-07-11T19:00:00Z", offer.GetProperty("expiresAtUtc").GetString());
        _repository.Verify(repo => repo.CreateAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
        _bookings.Verify(b => b.GetOccupiedBookingsAsync("profile-1", Slot, Slot.AddHours(2), It.IsAny<CancellationToken>()), Times.Once);
        _repository.VerifyNoOtherCalls();
        _bookings.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("delegated")]
    [InlineData("expired")]
    [InlineData("empty subject")]
    public async Task Create_RejectsUnauthenticatedCallerBeforeBodyValidation(string kind)
    {
        var token = kind switch
        {
            "missing" => null,
            "malformed" => "invalid",
            "delegated" => Token(signingKey: "separate-delegated-token-signing-key"),
            "expired" => Token(expiration: DateTimeOffset.UtcNow.AddMinutes(-1)),
            _ => Token(subject: " ")
        };
        using var response = await PostAsync("{", token);
        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "Unauthenticated");
        Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData("{", null)]
    [InlineData("{}", null)]
    [InlineData("\"durationHours\":2", "\"durationHours\":\"2\"")]
    [InlineData("\"ratePerHour\":45.50", "\"ratePerHour\":\"45.50\"")]
    [InlineData("\"ratePerHour\":45.50", "\"ratePerHour\":45.501")]
    [InlineData("2030-07-12T15:00:00Z", "2030-07-12T15:00:00+00:00")]
    [InlineData("2030-07-11T19:00:00Z", "2030-07-11T19:00:00")]
    [InlineData("2030-07-12T15:00:00Z", "2030-07-12T15:30:00Z")]
    [InlineData("2030-07-12T15:00:00Z", "9999-12-31T23:00:00Z")]
    public async Task Create_RejectsInvalidJsonOrTermsWithoutLookup(string input, string? replacement)
    {
        using var response = await PostAsync(replacement is null ? input : ValidBody.Replace(input, replacement), Token());
        await AssertErrorAsync(response, HttpStatusCode.BadRequest, "ValidationFailed");
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}", HttpStatusCode.NotFound, "NotFound")]
    [InlineData(HttpStatusCode.OK, """{"id":"profile-1"}""", HttpStatusCode.BadRequest, "ValidationFailed")]
    [InlineData(HttpStatusCode.OK, """{"id":"profile-1","ownerUsername":"ALICE"}""", HttpStatusCode.BadRequest, "ValidationFailed")]
    [InlineData(HttpStatusCode.OK, "{", HttpStatusCode.BadGateway, "DependencyFailure")]
    [InlineData(HttpStatusCode.OK, "{}", HttpStatusCode.BadGateway, "DependencyFailure")]
    [InlineData(HttpStatusCode.InternalServerError, "private upstream response", HttpStatusCode.BadGateway, "DependencyFailure")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", HttpStatusCode.ServiceUnavailable, "DependencyUnavailable")]
    public async Task Create_DistinguishesProductLookupFailures(
        HttpStatusCode upstream, string payload, HttpStatusCode expected, string code)
    {
        _product.Respond = () => ProductHandler.Response(upstream, payload);
        using var response = await PostAsync(ValidBody, Token());
        await AssertErrorAsync(response, expected, code);
        Assert.Single(_product.Requests);
        _bookings.VerifyNoOtherCalls();
        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Create_ReportsTransportFailureButLegacyLookupStillReturnsNull()
    {
        _product.Respond = () => throw new HttpRequestException("private transport detail");
        using var response = await PostAsync(ValidBody, Token());
        await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, "DependencyUnavailable");
        _bookings.VerifyNoOtherCalls();
        _repository.VerifyNoOtherCalls();

        var legacy = new TaskMasterApiClient(_productClient, NullLogger<TaskMasterApiClient>.Instance);
        Assert.Null(await legacy.GetByIdAsync("profile-1", Token(), CancellationToken.None));
    }

    [Fact]
    public async Task Create_RejectsAnOccupiedSlotWithoutPersisting()
    {
        ExpectAvailability(new Booking { Status = Booking.StatusAccepted });
        using var response = await PostAsync(ValidBody, Token());
        await AssertErrorAsync(response, HttpStatusCode.Conflict, "SlotUnavailable");
        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Create_DoesNotDisguiseUnexpectedPersistenceFaultAsConflict()
    {
        ExpectAvailability();
        _repository.Setup(repo => repo.CreateAsync(It.IsAny<Negotiation>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("private persistence detail"));
        using var response = await PostAsync(ValidBody, Token());
        await AssertErrorAsync(response, HttpStatusCode.InternalServerError, "InternalError");
        Assert.DoesNotContain("private persistence detail", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Requester_CreatesListsReadsAndCancelsDraft_ThenRejectsStaleStatus()
    {
        Negotiation? stored = null;
        _repository.Setup(repo => repo.CreateAsync(It.IsAny<Negotiation>(), It.IsAny<CancellationToken>()))
            .Callback<Negotiation, CancellationToken>((draft, _) => stored = draft)
            .Returns(Task.CompletedTask);
        ExpectAvailability();
        using var created = await PostAsync(ValidBody, Token());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.NotNull(stored);
        var id = stored.Id;
        _repository.Setup(repo => repo.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(() => stored);
        _repository.Setup(repo => repo.ListForRequesterAsync("alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Negotiation> { stored });
        ExpectStatusChange(stored, Negotiation.StatusCancelled, updated => stored = updated);

        var target = new Uri(new Uri(_client.BaseAddress!, Route), created.Headers.Location!);
        using var list = await GetAsync(Route, Token());
        using var detail = await GetAsync(target.AbsolutePath, Token());

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(await created.Content.ReadAsStringAsync(), await detail.Content.ReadAsStringAsync());
        using var listed = await ReadJsonAsync(list);
        Assert.Equal(id, Assert.Single(listed.RootElement.EnumerateArray()).GetProperty("id").GetString());

        const string expected = """{"expectedOfferVersion":1,"expectedStatus":"DRAFT"}""";
        var cancelPath = target.AbsolutePath + "/cancel";
        using var cancelled = await PostAsync(expected, Token(), cancelPath);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        using var cancelledDraft = await ReadJsonAsync(cancelled);
        using var originalDraft = await ReadJsonAsync(detail);
        AssertStatusOnlyUpdate(originalDraft.RootElement, cancelledDraft.RootElement, "CANCELLED");

        using var stale = await PostAsync(expected, Token(), cancelPath);
        await AssertStaleAsync(stale, 1, "CANCELLED");
        _repository.Verify(repo => repo.TryUpdateStatusAsync(id, 1, "DRAFT", "CANCELLED", It.IsAny<CancellationToken>()), Times.Once);
        _bookings.Verify(b => b.GetOccupiedBookingsAsync("profile-1", Slot, Slot.AddHours(2), It.IsAny<CancellationToken>()), Times.Once);
        _bookings.VerifyNoOtherCalls();
        Assert.Single(_product.Requests);
    }

    [Fact]
    public async Task Detail_ReturnsPersistedStatusAndAllOfferVersionsEvenWhenPastExpiry()
    {
        var first = new OfferRevision
        {
            OfferId = "initial", Version = 1, ProposedBy = OfferRevision.ProposedByRequester,
            SlotStart = Slot, DurationHours = 2, RatePerHour = 45.50m, Currency = "USD",
            CreatedAt = Now.AddDays(-2), ExpiresAt = Now.AddDays(-1)
        };
        var counter = first with
        {
            OfferId = "counter", Version = 2, ProposedBy = OfferRevision.ProposedByTaskMaster,
            RatePerHour = 50m, CreatedAt = Now.AddDays(-1), ExpiresAt = Now.AddHours(-2)
        };
        var draft = new Negotiation
        {
            RequesterUsername = "alice", TaskMasterUsername = "bob", TaskMasterId = "profile-1",
            Status = Negotiation.StatusCountered, ExpiresAt = counter.ExpiresAt,
            CreatedAt = first.CreatedAt, UpdatedAt = counter.CreatedAt,
            CurrentOfferVersion = 2, CurrentOfferId = counter.OfferId, Offers = new[] { first, counter }
        };
        ExpectDetail(draft.Id, draft);

        using var response = await GetAsync($"{Route}/{draft.Id}", Token());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var result = document.RootElement;
        Assert.Equal("COUNTERED", result.GetProperty("status").GetString());
        Assert.Equal(2, result.GetProperty("currentOfferVersion").GetInt32());
        Assert.Equal("2030-07-10T08:00:00Z", result.GetProperty("expiresAtUtc").GetString());
        var history = result.GetProperty("offers").EnumerateArray().ToArray();
        Assert.Equal(new[] { "initial", "counter" }, history.Select(o => o.GetProperty("offerId").GetString()));
        Assert.Equal(45.50m, history[0].GetProperty("ratePerHour").GetDecimal());
        Assert.Equal("2030-07-09T10:00:00Z", history[0].GetProperty("expiresAtUtc").GetString());
        Assert.Equal(50m, history[1].GetProperty("ratePerHour").GetDecimal());
        Assert.Equal(history[1].GetRawText(), result.GetProperty("currentOffer").GetRawText());
        Assert.Empty(_product.Requests);
        _repository.Verify(repo => repo.GetByIdAsync(draft.Id, It.IsAny<CancellationToken>()), Times.Once);
        _repository.VerifyNoOtherCalls();
        _bookings.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(Route)]
    [InlineData(Route + "/65a000000000000000000002")]
    [InlineData(InboxRoute)]
    [InlineData(InboxRoute + "/65a000000000000000000002")]
    public async Task Read_RejectsUnauthenticatedCallerBeforeStorageAccess(string path)
    {
        using var response = await GetAsync(path, token: null);
        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "Unauthenticated");
        AssertNoLookupOrWrite();
    }

    [Fact]
    public async Task TaskMasterInbox_UsesBearerOwnerAndReturnsCurrentTermsAndHistory()
    {
        var sent = Countered(expired: true, firstSentAtUtc: Now.AddDays(-2));
        _repository.Setup(repo => repo.ListForTaskMasterAsync("bob", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Negotiation> { sent });
        _repository.Setup(repo => repo.ListForTaskMasterAsync("alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Negotiation>());
        _repository.Setup(repo => repo.GetForTaskMasterAsync(sent.Id, "bob", It.IsAny<CancellationToken>()))
            .ReturnsAsync(sent);

        using var list = await GetAsync($"{InboxRoute}?taskMasterUsername=alice", Token(subject: "bob"));
        using var requester = await GetAsync($"{InboxRoute}?taskMasterUsername=bob", Token());
        using var detail = await GetAsync($"{InboxRoute}/{sent.Id}", Token(subject: "bob"));

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var document = await ReadJsonAsync(list);
        var item = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(sent.Id, item.GetProperty("id").GetString());
        Assert.Equal("COUNTERED", item.GetProperty("status").GetString());
        Assert.Equal("2030-07-10T09:00:00Z", item.GetProperty("expiresAtUtc").GetString());
        Assert.Equal(2, item.GetProperty("currentOfferVersion").GetInt32());
        Assert.Equal(50m, item.GetProperty("currentOffer").GetProperty("ratePerHour").GetDecimal());
        Assert.Equal(new[] { "initial", "counter" },
            item.GetProperty("offers").EnumerateArray().Select(offer => offer.GetProperty("offerId").GetString()));
        Assert.Equal(new[]
        {
            "createdAtUtc", "currentOffer", "currentOfferVersion", "expiresAtUtc",
            "id", "offers", "status", "taskMasterId", "updatedAtUtc"
        }, Names(item));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(item.GetRawText(), await detail.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, requester.StatusCode);
        Assert.Equal("[]", await requester.Content.ReadAsStringAsync());
        Assert.Empty(_product.Requests);
        _bookings.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("alice", false)]
    [InlineData("Bob", false)]
    [InlineData("admin", true)]
    [InlineData("bob", false)]
    public async Task TaskMasterDetail_TreatsNonOwnedAndHiddenItemsExactlyLikeMissing(string subject, bool admin)
    {
        const string unavailableId = "65a000000000000000000002";
        const string missingId = "65a000000000000000000003";
        _repository.Setup(repo => repo.GetForTaskMasterAsync(It.IsAny<string>(), subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Negotiation?)null);
        var token = Token(subject: subject, admin: admin);

        using var unavailable = await GetAsync($"{InboxRoute}/{unavailableId}?taskMasterUsername=bob", token);
        using var missing = await GetAsync($"{InboxRoute}/{missingId}", token);

        await AssertErrorAsync(unavailable, HttpStatusCode.NotFound, "NotFound");
        Assert.Equal(missing.StatusCode, unavailable.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await unavailable.Content.ReadAsStringAsync());
        Assert.Empty(_product.Requests);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("counter")]
    public async Task TaskMasterActions_AuthenticateBeforeParsingBody(string action)
    {
        using var response = await PostAsync("{", token: null, $"{InboxRoute}/65a000000000000000000002/{action}");

        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "Unauthenticated");
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData("accept", """{"expectedOfferVersion":1}""")]
    [InlineData("decline", """{"expectedStatus":"OFFERED"}""")]
    [InlineData("counter", """{"expectedOfferVersion":1,"expectedStatus":" "}""")]
    [InlineData("counter", """{"expectedOfferVersion":"1","expectedStatus":"OFFERED"}""")]
    public async Task TaskMasterActions_RequireBothWellFormedPreconditions(string action, string body)
    {
        if (action == "counter")
            body = body[..^1] + "," + RevisionTerms;
        using var response = await PostAsync(body, Token(subject: "bob"),
            $"{InboxRoute}/65a000000000000000000002/{action}");

        await AssertErrorAsync(response, HttpStatusCode.BadRequest, "ValidationFailed");
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData("accept", "alice", false)]
    [InlineData("decline", "Bob", false)]
    [InlineData("counter", "admin", true)]
    [InlineData("counter", "bob", false)]
    public async Task TaskMasterActions_HideUnavailableItemsEvenWhenPreconditionsAreStale(
        string action, string subject, bool admin)
    {
        const string unavailableId = "65a000000000000000000002";
        const string missingId = "65a000000000000000000003";
        var token = Token(subject: subject, admin: admin);
        _repository.Setup(repo => repo.GetForTaskMasterAsync(It.IsAny<string>(), subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Negotiation?)null);
        var body = TaskMasterActionBody(action, version: 9);

        using var unavailable = await PostAsync(body, token, $"{InboxRoute}/{unavailableId}/{action}?taskMasterUsername=bob");
        using var missing = await PostAsync(body, token, $"{InboxRoute}/{missingId}/{action}");

        await AssertErrorAsync(unavailable, HttpStatusCode.NotFound, "NotFound");
        Assert.Equal(missing.StatusCode, unavailable.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await unavailable.Content.ReadAsStringAsync());
        _repository.Verify(repo => repo.GetForTaskMasterAsync(unavailableId, subject, It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(repo => repo.GetForTaskMasterAsync(missingId, subject, It.IsAny<CancellationToken>()), Times.Once);
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData("accept", "AGREED")]
    [InlineData("decline", "DECLINED")]
    public async Task TaskMasterActions_AcceptAndDeclinePreserveOfferVersionAndHistory(string action, string status)
    {
        var offered = OfferedToTaskMaster();
        ExpectTaskMasterAction(offered);
        ExpectStatusChange(offered, status);
        if (action == "accept")
            ExpectAvailability();
        var path = $"{InboxRoute}/{offered.Id}";
        var token = Token(subject: "bob");
        using var before = await GetAsync(path, token);

        using var response = await PostAsync(TaskMasterActionBody(action), token, $"{path}/{action}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var beforeJson = await ReadJsonAsync(before);
        using var after = await ReadJsonAsync(response);
        AssertStatusOnlyUpdate(beforeJson.RootElement, after.RootElement, status);
        _repository.Verify(repo => repo.TryUpdateStatusAsync(offered.Id, 1, "OFFERED", status,
            It.IsAny<CancellationToken>()), Times.Once);
        _bookings.Verify(b => b.GetOccupiedBookingsAsync("profile-1", Slot, Slot.AddHours(2), It.IsAny<CancellationToken>()),
            action == "accept" ? Times.Once() : Times.Never());
        _bookings.VerifyNoOtherCalls();
        Assert.Empty(_product.Requests);
    }

    [Fact]
    public async Task TaskMasterActions_CounterAppendsOneTaskMasterRevision()
    {
        var offered = OfferedToTaskMaster();
        ExpectTaskMasterAction(offered);
        ExpectAvailability();
        _repository.Setup(repo => repo.TryAppendOfferAsync(offered.Id, 1, "OFFERED",
                It.IsAny<OfferRevision>(), "COUNTERED", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int _, string _, OfferRevision offer, string _, CancellationToken _) =>
                Updated(offered, "COUNTERED", offer));
        var path = $"{InboxRoute}/{offered.Id}";
        var token = Token(subject: "bob");
        using var before = await GetAsync(path, token);

        using var response = await PostAsync(TaskMasterActionBody("counter"), token, $"{path}/counter");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var beforeJson = await ReadJsonAsync(before);
        using var after = await ReadJsonAsync(response);
        var item = after.RootElement;
        Assert.Equal("COUNTERED", item.GetProperty("status").GetString());
        Assert.Equal(2, item.GetProperty("currentOfferVersion").GetInt32());
        var history = item.GetProperty("offers").EnumerateArray().ToArray();
        Assert.Equal(2, history.Length);
        Assert.Equal(beforeJson.RootElement.GetProperty("currentOffer").GetRawText(), history[0].GetRawText());
        Assert.Equal(history[1].GetRawText(), item.GetProperty("currentOffer").GetRawText());
        Assert.Equal("TASKMASTER", history[1].GetProperty("proposedBy").GetString());
        Assert.Equal(48.25m, history[1].GetProperty("ratePerHour").GetDecimal());
        Assert.Equal("2030-07-11T19:00:00Z", item.GetProperty("expiresAtUtc").GetString());
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("counter")]
    public async Task TaskMasterActions_RejectExpiredOffersWithoutWriting(string action)
    {
        var offered = OfferedToTaskMaster(expiresAt: Now);
        ExpectTaskMasterAction(offered);

        using var response = await PostAsync(TaskMasterActionBody(action), Token(subject: "bob"),
            $"{InboxRoute}/{offered.Id}/{action}");

        await AssertErrorAsync(response, HttpStatusCode.Conflict, "OfferExpired");
        VerifyTaskMasterReadsWithoutWrites(offered.Id);
    }

    [Theory]
    [InlineData("counter", 2, "OFFERED")]
    [InlineData("accept", 1, "CANCELLED")]
    public async Task TaskMasterActions_PreserveIndependentOfferVersionAndStatusPreconditions(
        string action, int version, string status)
    {
        var offered = OfferedToTaskMaster();
        ExpectTaskMasterAction(offered);

        using var response = await PostAsync(TaskMasterActionBody(action, version, status), Token(subject: "bob"),
            $"{InboxRoute}/{offered.Id}/{action}");

        await AssertStaleAsync(response, 1, "OFFERED");
        VerifyTaskMasterReadsWithoutWrites(offered.Id);
    }

    [Theory]
    [InlineData("accept", HttpStatusCode.Forbidden, "UnauthorizedParticipant")]
    [InlineData("decline", HttpStatusCode.Forbidden, "UnauthorizedParticipant")]
    [InlineData("counter", HttpStatusCode.Conflict, "InvalidTransition")]
    public async Task TaskMasterActions_CannotRespondToTheTaskMastersOwnCounter(
        string action, HttpStatusCode status, string code)
    {
        var countered = Countered(firstSentAtUtc: Now.AddDays(-2));
        ExpectTaskMasterAction(countered);

        using var response = await PostAsync(TaskMasterActionBody(action, 2, "COUNTERED"), Token(subject: "bob"),
            $"{InboxRoute}/{countered.Id}/{action}");

        await AssertErrorAsync(response, status, code);
        VerifyTaskMasterReadsWithoutWrites(countered.Id);
    }

    [Theory]
    [InlineData("bob", false)]
    [InlineData("Alice", false)]
    [InlineData("admin", true)]
    public async Task Detail_RejectsNonRequesterWithoutDetails(string subject, bool admin)
    {
        var draft = new Negotiation { RequesterUsername = "alice", TaskMasterUsername = "bob" };
        ExpectDetail(draft.Id, draft);

        using var response = await GetAsync($"{Route}/{draft.Id}", Token(subject: subject, admin: admin));

        await AssertErrorAsync(response, HttpStatusCode.Forbidden, "UnauthorizedParticipant");
        Assert.Empty(_product.Requests);
    }

    [Fact]
    public async Task Detail_ReturnsNotFoundForMissingNegotiation()
    {
        const string id = "65a000000000000000000002";
        ExpectDetail(id, null);
        using var response = await GetAsync($"{Route}/{id}", Token());
        await AssertErrorAsync(response, HttpStatusCode.NotFound, "NotFound");
        Assert.Empty(_product.Requests);
    }

    [Fact]
    public async Task List_UsesBearerRequesterAndReturnsEmptyForTaskMasterWithoutOwnedItems()
    {
        var offer = new OfferRevision { OfferId = "initial", Version = 1 };
        var draft = new Negotiation
        {
            RequesterUsername = "alice", TaskMasterUsername = "bob", TaskMasterId = "profile-1",
            CurrentOfferVersion = 1, CurrentOfferId = offer.OfferId, Offers = new[] { offer }
        };
        _repository.Setup(repo => repo.ListForRequesterAsync("alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Negotiation> { draft });
        _repository.Setup(repo => repo.ListForRequesterAsync("bob", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Negotiation>());

        using var owned = await GetAsync($"{Route}?requesterUsername=bob", Token());
        using var incomingOnly = await GetAsync($"{Route}?requesterUsername=alice", Token(subject: "bob"));

        Assert.Equal(HttpStatusCode.OK, owned.StatusCode);
        using var document = JsonDocument.Parse(await owned.Content.ReadAsStringAsync());
        var item = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(draft.Id, item.GetProperty("id").GetString());
        Assert.Equal("initial", item.GetProperty("currentOffer").GetProperty("offerId").GetString());
        Assert.Equal(HttpStatusCode.OK, incomingOnly.StatusCode);
        Assert.Equal("[]", await incomingOnly.Content.ReadAsStringAsync());
        Assert.Empty(_product.Requests);
    }

    [Fact]
    public async Task Revise_RejectsStaleVersionThenAppendsNewTermsWithoutChangingHistory()
    {
        var countered = Countered();
        ExpectDetail(countered.Id, countered);
        var path = $"{Route}/{countered.Id}/revise";
        using var stale = await PostAsync(RevisionBody(1), Token(), path);
        await AssertStaleAsync(stale, 2, "COUNTERED");
        VerifyReadsWithoutWrites(countered.Id);

        using var before = await GetAsync($"{Route}/{countered.Id}", Token());
        using var beforeJson = await ReadJsonAsync(before);
        ExpectAvailability();
        _repository.Setup(repo => repo.TryAppendOfferAsync(countered.Id, 2, "COUNTERED",
                It.IsAny<OfferRevision>(), "OFFERED", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int _, string _, OfferRevision offer, string _, CancellationToken _) =>
                Updated(countered, "OFFERED", offer));

        using var revised = await PostAsync(RevisionBody(2), Token(), path);
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);
        using var afterJson = await ReadJsonAsync(revised);
        var after = afterJson.RootElement;
        Assert.Equal("OFFERED", after.GetProperty("status").GetString());
        Assert.Equal(3, after.GetProperty("currentOfferVersion").GetInt32());
        var history = after.GetProperty("offers").EnumerateArray().ToArray();
        Assert.Equal(3, history.Length);
        Assert.Equal(beforeJson.RootElement.GetProperty("offers").EnumerateArray().Select(offer => offer.GetRawText()),
            history.Take(2).Select(offer => offer.GetRawText()));
        Assert.Equal(history[2].GetRawText(), after.GetProperty("currentOffer").GetRawText());
        Assert.Equal("REQUESTER", history[2].GetProperty("proposedBy").GetString());
        Assert.Equal(48.25m, history[2].GetProperty("ratePerHour").GetDecimal());
        Assert.Equal("2030-07-11T19:00:00Z", after.GetProperty("expiresAtUtc").GetString());
        Assert.Empty(_product.Requests);
    }

    [Fact]
    public async Task Decline_ChangesStatusWithoutUpdatingHistoryOrCheckingAvailability()
    {
        var countered = Countered();
        ExpectDetail(countered.Id, countered);
        ExpectStatusChange(countered, "DECLINED");
        using var before = await GetAsync($"{Route}/{countered.Id}", Token());
        using var response = await PostAsync("""{"expectedOfferVersion":2,"expectedStatus":"COUNTERED"}""",
            Token(), $"{Route}/{countered.Id}/decline");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var beforeJson = await ReadJsonAsync(before);
        using var after = await ReadJsonAsync(response);
        AssertStatusOnlyUpdate(beforeJson.RootElement, after.RootElement, "DECLINED");
        Assert.Empty(_product.Requests);
        _bookings.VerifyNoOtherCalls();
        _repository.Verify(repo => repo.TryUpdateStatusAsync(countered.Id, 2, "COUNTERED", "DECLINED",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("decline", "bob", 2)]
    [InlineData("decline", "bob", 1)]
    [InlineData("revise", "bob", 1)]
    [InlineData("cancel", "mallory", 1)]
    public async Task Mutations_RejectNonRequesterWithoutWritingOrExposingLatestState(
        string action, string caller, int version)
    {
        // The associated TaskMaster could decline OFFERED through the shared domain action.
        var offered = Updated(Countered(), "OFFERED");
        ExpectDetail(offered.Id, offered);
        var body = action == "revise" ? RevisionBody(version) :
            JsonSerializer.Serialize(new { expectedOfferVersion = version, expectedStatus = "OFFERED" });

        using var response = await PostAsync(body, Token(subject: caller), $"{Route}/{offered.Id}/{action}");

        await AssertErrorAsync(response, HttpStatusCode.Forbidden, "UnauthorizedParticipant");
        VerifyReadsWithoutWrites(offered.Id);
    }

    [Theory]
    [InlineData("revise", """{"expectedStatus":"COUNTERED"}""")]
    [InlineData("revise", """{"expectedOfferVersion":2}""")]
    [InlineData("decline", """{"expectedStatus":"COUNTERED"}""")]
    [InlineData("decline", """{"expectedOfferVersion":2}""")]
    [InlineData("cancel", """{"expectedStatus":"DRAFT"}""")]
    [InlineData("cancel", """{"expectedOfferVersion":1}""")]
    [InlineData("cancel", """{"expectedOfferVersion":"1","expectedStatus":"DRAFT"}""")]
    [InlineData("decline", """{"expectedOfferVersion":0,"expectedStatus":"COUNTERED"}""")]
    [InlineData("revise", """{"expectedOfferVersion":2,"expectedStatus":" "}""")]
    public async Task Mutations_RequireBothWellFormedPreconditions(string action, string body)
    {
        if (action == "revise")
            body = body[..^1] + "," + RevisionTerms;

        using var response = await PostAsync(body, Token(), $"{Route}/65a000000000000000000002/{action}");

        await AssertErrorAsync(response, HttpStatusCode.BadRequest, "ValidationFailed");
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData("revise")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Mutations_AuthenticateBeforeBinding(string action)
    {
        using var response = await PostAsync("{", null, $"{Route}/65a000000000000000000002/{action}");
        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "Unauthenticated");
        AssertNoLookupOrWrite();
    }

    [Theory]
    [InlineData("OFFERED", false, "UnauthorizedParticipant", HttpStatusCode.Forbidden)]
    [InlineData("DRAFT", false, "InvalidTransition", HttpStatusCode.Conflict)]
    [InlineData("COUNTERED", true, "OfferExpired", HttpStatusCode.Conflict)]
    public async Task Decline_MapsTypedStateErrorsWithoutExposingConflictState(
        string status, bool expired, string code, HttpStatusCode expected)
    {
        var item = Updated(Countered(expired), status);
        ExpectDetail(item.Id, item);
        var body = JsonSerializer.Serialize(new { expectedOfferVersion = 2, expectedStatus = status });
        using var response = await PostAsync(body, Token(), $"{Route}/{item.Id}/decline");
        await AssertErrorAsync(response, expected, code);
        VerifyReadsWithoutWrites(item.Id);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _productClient.Dispose();
    }

    private async Task<HttpResponseMessage> PostAsync(string body, string? token, string path = Route)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private void ExpectDetail(string id, Negotiation? negotiation) =>
        _repository.Setup(repo => repo.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);

    private void ExpectTaskMasterAction(Negotiation item)
    {
        _repository.Setup(repo => repo.GetForTaskMasterAsync(item.Id, "bob", It.IsAny<CancellationToken>()))
            .ReturnsAsync(item);
        ExpectDetail(item.Id, item);
    }

    private void VerifyTaskMasterReadsWithoutWrites(string id)
    {
        _repository.Verify(repo => repo.GetForTaskMasterAsync(id, "bob", It.IsAny<CancellationToken>()), Times.Once);
        VerifyReadsWithoutWrites(id);
    }

    private void ExpectStatusChange(Negotiation item, string status, Action<Negotiation>? onUpdate = null)
    {
        var updated = Updated(item, status);
        _repository.Setup(repo => repo.TryUpdateStatusAsync(item.Id, item.CurrentOfferVersion, item.Status,
                status, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                onUpdate?.Invoke(updated);
                return updated;
            });
    }

    private void VerifyReadsWithoutWrites(string id)
    {
        _repository.Verify(repo => repo.GetByIdAsync(id, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        AssertNoLookupOrWrite();
    }

    private static Negotiation Countered(bool expired = false, DateTime? firstSentAtUtc = null)
    {
        var first = new OfferRevision
        {
            OfferId = "initial", Version = 1, ProposedBy = OfferRevision.ProposedByRequester,
            SlotStart = Slot, DurationHours = 2, RatePerHour = 45.50m, Currency = "USD",
            CreatedAt = Now.AddDays(-2), ExpiresAt = Now.AddDays(1)
        };
        var counter = first with
        {
            OfferId = "counter", Version = 2, ProposedBy = OfferRevision.ProposedByTaskMaster,
            RatePerHour = 50m, CreatedAt = Now.AddDays(-1), ExpiresAt = Now.AddHours(expired ? -1 : 2)
        };
        return new Negotiation
        {
            RequesterUsername = "alice", TaskMasterUsername = "bob", TaskMasterId = "profile-1",
            Status = "COUNTERED", ExpiresAt = counter.ExpiresAt, CreatedAt = first.CreatedAt,
            UpdatedAt = counter.CreatedAt, CurrentOfferVersion = 2, CurrentOfferId = counter.OfferId,
            FirstSentAtUtc = firstSentAtUtc,
            Offers = new[] { first, counter }
        };
    }

    private static Negotiation OfferedToTaskMaster(DateTime? expiresAt = null)
    {
        var draft = Countered();
        var first = draft.Offers[0];
        return new Negotiation
        {
            RequesterUsername = draft.RequesterUsername, TaskMasterUsername = draft.TaskMasterUsername,
            TaskMasterId = draft.TaskMasterId, Status = Negotiation.StatusOffered,
            CurrentOfferVersion = 1, CurrentOfferId = first.OfferId, Offers = new[] { first },
            CreatedAt = draft.CreatedAt, UpdatedAt = Now.AddDays(-1),
            FirstSentAtUtc = Now.AddDays(-1), ExpiresAt = expiresAt ?? first.ExpiresAt
        };
    }

    private static Negotiation Updated(Negotiation item, string status, OfferRevision? next = null) =>
        new()
        {
            Id = item.Id, RequesterUsername = item.RequesterUsername, TaskMasterUsername = item.TaskMasterUsername,
            TaskMasterId = item.TaskMasterId, Status = status, CreatedAt = item.CreatedAt, UpdatedAt = Now,
            CurrentOfferVersion = next?.Version ?? item.CurrentOfferVersion,
            CurrentOfferId = next?.OfferId ?? item.CurrentOfferId, ExpiresAt = next?.ExpiresAt ?? item.ExpiresAt,
            Offers = next is null ? item.Offers : item.Offers.Append(next).ToArray()
        };

    private const string RevisionTerms = """
        "slotStartUtc":"2030-07-12T15:00:00Z","durationHours":2,"ratePerHour":48.25,
        "currency":"USD","expiresAtUtc":"2030-07-11T19:00:00Z","message":"Revised rate."}
        """;

    private static string RevisionBody(int version) =>
        $$"""{"expectedOfferVersion":{{version}},"expectedStatus":"COUNTERED",""" + RevisionTerms;

    private static string TaskMasterActionBody(string action, int version = 1, string status = "OFFERED")
    {
        var preconditions = $$"""{"expectedOfferVersion":{{version}},"expectedStatus":"{{status}}","taskMasterUsername":"alice" """;
        return action == "counter" ? preconditions + "," + RevisionTerms : preconditions + "}";
    }

    private static void AssertStatusOnlyUpdate(JsonElement before, JsonElement after, string status)
    {
        Assert.Equal(status, after.GetProperty("status").GetString());
        foreach (var field in new[] { "currentOfferVersion", "currentOffer", "offers", "expiresAtUtc" })
            Assert.Equal(before.GetProperty(field).GetRawText(), after.GetProperty(field).GetRawText());
    }

    private static async Task AssertStaleAsync(HttpResponseMessage response, int version, string status)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = await ReadJsonAsync(response);
        var error = document.RootElement;
        Assert.Equal(new[] { "code", "currentOfferVersion", "currentStatus", "message" }, Names(error));
        Assert.Equal("StaleWrite", error.GetProperty("code").GetString());
        Assert.Equal(version, error.GetProperty("currentOfferVersion").GetInt32());
        Assert.Equal(status, error.GetProperty("currentStatus").GetString());
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private void ExpectAvailability(params Booking[] occupied) =>
        _bookings.Setup(b => b.GetOccupiedBookingsAsync("profile-1", Slot, Slot.AddHours(2), It.IsAny<CancellationToken>()))
            .ReturnsAsync(occupied.ToList());

    private void AssertNoLookupOrWrite()
    {
        Assert.Empty(_product.Requests);
        _bookings.VerifyNoOtherCalls();
        _repository.VerifyNoOtherCalls();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "code", "message" }, Names(document.RootElement));
        Assert.Equal(code, document.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("message").GetString()));
    }

    private static string[] Names(JsonElement value) =>
        value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();

    private static string Token(string subject = "alice", string signingKey = SigningKey,
        DateTimeOffset? expiration = null, bool admin = false)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = Encode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray());
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                sub = subject,
                exp = (expiration ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds(),
                authorities = admin ? new[] { "ROLE_ADMIN" } : Array.Empty<string>()
            }));
        var unsigned = $"{header}.{payload}";
        return $"{unsigned}.{Encode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(unsigned)))}";
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ProductHandler : HttpMessageHandler
    {
        public List<(string Path, string? Bearer)> Requests { get; } = new();
        public Func<HttpResponseMessage> Respond { get; set; } = () => Response(HttpStatusCode.OK, Profile);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsolutePath, request.Headers.Authorization?.Parameter));
            return Task.FromResult(Respond());
        }

        public static HttpResponseMessage Response(HttpStatusCode status, string payload) => new(status)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }
}
