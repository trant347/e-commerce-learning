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

public sealed class NegotiationCreateHttpTests : IAsyncLifetime
{
    private const string Route = "/api/negotiations";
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

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _productClient.Dispose();
    }

    private async Task<HttpResponseMessage> PostAsync(string body, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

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

    private static string Token(string subject = "alice", string signingKey = SigningKey, DateTimeOffset? expiration = null)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = Encode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray());
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(
            new { sub = subject, exp = (expiration ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds() }));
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
