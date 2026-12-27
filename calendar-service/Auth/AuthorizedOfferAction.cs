using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using calendar_service.Services;
using calendar_service.Services.Contracts;

namespace calendar_service.Auth;

public sealed class AuthorizedOfferAction
{
    internal const string Start = "start_negotiation";
    internal const string Revise = "revise_negotiation_offer";
    internal const string Accept = "accept_counteroffer";
    internal const string Decline = "decline_counteroffer";
    internal const string SendScope = "calendar:negotiations:send";
    internal const string ReviseScope = "calendar:negotiations:revise";
    internal const string AcceptScope = "calendar:negotiations:accept";
    internal const string DeclineScope = "calendar:negotiations:decline";

    internal AuthorizedOfferAction(
        string actor, string actionId, string negotiationId, int expectedOfferVersion, string expectedStatus,
        DateTime expiresAtUtc, NegotiationAction action, ProposeOfferRequest? offer, string fingerprint,
        DateTime? sentOfferExpiresAtUtc, string? agentRunId)
    {
        Actor = actor;
        ActionId = actionId;
        NegotiationId = negotiationId;
        ExpectedOfferVersion = expectedOfferVersion;
        ExpectedStatus = expectedStatus;
        ExpiresAtUtc = expiresAtUtc;
        Action = action;
        Offer = offer;
        Fingerprint = fingerprint;
        SentOfferExpiresAtUtc = sentOfferExpiresAtUtc;
        AgentRunId = agentRunId;
    }

    internal string Actor { get; }
    internal string ActionId { get; }
    internal string NegotiationId { get; }
    internal int ExpectedOfferVersion { get; }
    internal string ExpectedStatus { get; }
    internal DateTime ExpiresAtUtc { get; }
    internal NegotiationAction Action { get; }
    internal ProposeOfferRequest? Offer { get; }
    internal string Fingerprint { get; }
    internal DateTime? SentOfferExpiresAtUtc { get; }
    internal string? AgentRunId { get; }

    internal static string StartFingerprintFor(string id, int version, string status, DateTime expiresAtUtc) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            operation = Start, id, version, status, expiresAtUtc
        })));

    internal static string FingerprintFor(
        string operation, string id, int version, string status, ProposeOfferRequest? offer) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            operation, id, version, status,
            offer = offer is null ? null : new
            {
                slotStartUtc = offer.SlotStartUtc,
                durationHours = offer.DurationHours,
                ratePerHour = offer.RatePerHour.ToString("F2", CultureInfo.InvariantCulture),
                currency = offer.Currency,
                expiresAtUtc = offer.ExpiresAtUtc,
                message = offer.Message
            }
        })));
}
