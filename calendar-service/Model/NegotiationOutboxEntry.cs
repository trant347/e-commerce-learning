using calendar_service.Contracts;
using MongoDB.Bson.Serialization.Attributes;

namespace calendar_service.Model;

public sealed record NegotiationOutboxEntry(
    string Key,
    NegotiationOfferedEventV1 Envelope,
    [property: BsonIgnoreIfNull] string? TraceParent)
{
    [BsonIgnoreIfNull]
    public DateTime? DispatchedAtUtc { get; init; }
}
