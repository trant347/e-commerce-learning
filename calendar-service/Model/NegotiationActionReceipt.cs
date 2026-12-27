using MongoDB.Bson.Serialization.Attributes;

namespace calendar_service.Model;

public sealed record NegotiationActionResult(
    string NegotiationId, int CurrentOfferVersion, string Status, DateTime UpdatedAtUtc);

public sealed record NegotiationActionReceipt(
    string Key, string ArgumentFingerprint, NegotiationActionResult Result)
{
    [BsonIgnoreIfNull]
    public string? EventId { get; init; }
}
