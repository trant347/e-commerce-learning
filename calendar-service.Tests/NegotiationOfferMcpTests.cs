using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using calendar_service.Mcp;
using calendar_service.Model;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using Microsoft.AspNetCore.Builder;
using ModelContextProtocol.Protocol;
using Moq;
using Xunit;

namespace calendar_service.Tests;

public sealed class NegotiationOfferMcpTests
{
    internal const string Revise = "revise_negotiation_offer";
    internal const string Accept = "accept_counteroffer";
    internal const string Decline = "decline_counteroffer";
    private const string Id = "507f1f77bcf86cd799439011";

    [Theory]
    [InlineData(Revise, "policy_authorized", "missing-proof")]
    [InlineData(Revise, "policy_authorized", "missing-terms")]
    [InlineData(Revise, "approved", "different-terms")]
    [InlineData(Revise, "pre_authorized", null)]
    [InlineData(Accept, "policy_authorized", null)]
    [InlineData(Accept, "pre_authorized", null)]
    [InlineData(Accept, "approved", "wrong-scope")]
    [InlineData(Accept, "approved", "wrong-operation")]
    [InlineData(Accept, "approved", "wrong-action-id")]
    [InlineData(Accept, "approved", "missing-action-id")]
    [InlineData(Accept, "approved", "expired-proof")]
    [InlineData(Decline, null, null)]
    [InlineData(Decline, "policy_authorized", null)]
    [InlineData(Decline, "pre_authorized", "wrong-issuer-key")]
    public async Task ActionRequiresOperationSpecificTrustedAuthorization(string operation, string? authorization, string? invalid)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        await using var app = await StartAsync(repository.Object);
        var result = await CallAsync(app, operation, Id, authorization: authorization, invalid: invalid);
        Assert.Equal("UNAUTHORIZED", CancelNegotiationMcpTests.ReadCode(result));
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("actor", "\"requester\"")]
    [InlineData("actionId", "\"action-1\"")]
    [InlineData("authorization", "\"approved\"")]
    [InlineData("expectedStatus", "\"NONE\"")]
    [InlineData("expectedOfferVersion", "2.0")]
    [InlineData("durationHours", "2e0")]
    [InlineData("durationHours", "25")]
    [InlineData("ratePerHour", "\"42.50\"")]
    [InlineData("ratePerHour", "42.50000000000000000000000000000000001")]
    [InlineData("ratePerHour", "10000000000000000.00")]
    [InlineData("ratePerHour", "1e100")]
    [InlineData("slotStartUtc", "\"2030-07-12T15:00:00\"")]
    [InlineData("slotStartUtc", "\"2030-07-12T15:30:00Z\"")]
    [InlineData("expiresAtUtc", "\"2030-07-12T15:00:00.0001Z\"")]
    [InlineData("message", "{}")]
    public async Task InvalidJsonArgumentsDoNotQueryTheRepository(string field, string json)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        await using var app = await StartAsync(repository.Object);
        var result = await CallAsync(app, Revise, Id, alter: args =>
            args[field] = JsonSerializer.Deserialize<JsonElement>(json));
        Assert.Equal("INVALID_CALENDAR_ARGUMENTS", CancelNegotiationMcpTests.ReadCode(result));
        repository.VerifyNoOtherCalls();
    }

    internal static Task<WebApplication> StartAsync(INegotiationRepository repository, IBookingService? bookings = null) =>
        CancelNegotiationMcpTests.StartAsync(repository, tools:
            [new NegotiationOfferTool(Revise), new NegotiationOfferTool(Accept), new NegotiationOfferTool(Decline),
                new CancelNegotiationTool()], bookingService: bookings);

    internal static ProposeOfferRequest ProposedTerms()
    {
        var slot = DateTime.UtcNow.Date.AddDays(4).AddHours(15);
        return new ProposeOfferRequest(slot, 2, 42.50m, "USD", slot.AddDays(-1), "Bring a ladder.");
    }

    internal static async Task<CallToolResult> CallAsync(WebApplication app, string operation, string id,
        string actor = "requester", string actionId = "action-1", int version = 2,
        string status = Negotiation.StatusCountered, string? authorization = "approved", string? invalid = null,
        ProposeOfferRequest? terms = null, Action<Dictionary<string, object?>>? alter = null)
    {
        var scope = operation switch { Revise => "revise", Accept => "accept", Decline => "decline", _ => "read" };
        var delegationClaims = new Dictionary<string, object>
        {
            ["sub"] = actor,
            ["scope"] = "calendar:negotiations:" + (invalid == "wrong-scope" ? "read" : scope)
        };
        if (invalid != "missing-action-id")
            delegationClaims["actionId"] = actionId;
        var delegation = CancelNegotiationMcpTests.Sign(CancelNegotiationMcpTests.DelegationKey,
            "ai-assistant-service", "calendar-delegation+jwt", delegationClaims);
        var claims = new Dictionary<string, object>
        {
            ["sub"] = actor, ["actionId"] = invalid == "wrong-action-id" ? "other-action" : actionId,
            ["operation"] = invalid == "wrong-operation" ? Decline : operation, ["negotiationId"] = id,
            ["expectedOfferVersion"] = version, ["expectedStatus"] = status
        };
        if (authorization is not null)
            claims["authorization"] = authorization;
        var arguments = new Dictionary<string, object?>
        {
            ["id"] = id, ["expectedOfferVersion"] = version, ["expectedStatus"] = status
        };
        if (operation == Revise)
        {
            terms ??= ProposedTerms();
            arguments["slotStartUtc"] = terms.SlotStartUtc;
            arguments["durationHours"] = terms.DurationHours;
            arguments["ratePerHour"] = terms.RatePerHour;
            arguments["currency"] = terms.Currency;
            arguments["expiresAtUtc"] = terms.ExpiresAtUtc;
            arguments["message"] = terms.Message;
            if (invalid != "missing-terms")
            {
                var bound = invalid == "different-terms" ? terms with { RatePerHour = terms.RatePerHour + 1 } : terms;
                var canonicalJson = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    operation, id, version, status,
                    offer = new
                    {
                        slotStartUtc = bound.SlotStartUtc,
                        durationHours = bound.DurationHours,
                        ratePerHour = bound.RatePerHour.ToString("F2", CultureInfo.InvariantCulture),
                        currency = bound.Currency,
                        expiresAtUtc = bound.ExpiresAtUtc,
                        message = bound.Message
                    }
                });
                claims["argumentFingerprint"] = Convert.ToHexString(SHA256.HashData(canonicalJson));
            }
        }
        var proof = invalid == "missing-proof" ? null
            : CancelNegotiationMcpTests.Sign(invalid == "wrong-issuer-key" ? CancelNegotiationMcpTests.DelegationKey
                    : CancelNegotiationMcpTests.ApprovalKey, "hiring-action-approval", "calendar-action-approval+jwt",
                claims, expired: invalid == "expired-proof");
        alter?.Invoke(arguments);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = await CancelNegotiationMcpTests.ConnectAsync(app, delegation, proof, timeout.Token);
        return await client.CallToolAsync(operation, arguments, cancellationToken: timeout.Token);
    }
}
