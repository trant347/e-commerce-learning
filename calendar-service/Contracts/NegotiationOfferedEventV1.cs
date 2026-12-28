using System.Text.Json;
using System.Text.Json.Serialization;

namespace calendar_service.Contracts;

public sealed record NegotiationOfferedPayloadV1(string OfferId, DateTime ExpiresAtUtc);

public sealed record NegotiationOfferedEventV1(
    string EventId,
    string EventType,
    int SchemaVersion,
    DateTime OccurredAt,
    string NegotiationId,
    string RequesterUsername,
    string TaskMasterId,
    string TaskMasterUsername,
    int NegotiationVersion,
    NegotiationOfferedPayloadV1 Payload,
    string? AgentRunId = null,
    string? ActionId = null)
{
    public const string Type = "NEGOTIATION_OFFERED";
    public const int Version = 1;

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
