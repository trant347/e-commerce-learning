using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace calendar_service.Contracts;

public sealed record NegotiationOfferSnapshotV1(string OfferId, DateTime ExpiresAtUtc)
{
    [BsonIgnoreIfNull]
    public bool? WasSent { get; init; }
}

public sealed record NegotiationEventV1(
    string EventId,
    string EventType,
    int SchemaVersion,
    DateTime OccurredAt,
    string NegotiationId,
    string RequesterUsername,
    string TaskMasterId,
    string TaskMasterUsername,
    int NegotiationVersion,
    NegotiationOfferSnapshotV1 Payload,
    string? AgentRunId = null,
    string? ActionId = null)
{
    public const string Offered = "NEGOTIATION_OFFERED";
    public const string Countered = "NEGOTIATION_COUNTERED";
    public const string Agreed = "NEGOTIATION_AGREED";
    public const string Declined = "NEGOTIATION_DECLINED";
    public const string Expired = "NEGOTIATION_EXPIRED";
    public const string Cancelled = "NEGOTIATION_CANCELLED";
    public const int Version = 1;

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
