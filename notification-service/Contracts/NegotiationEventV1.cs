using System.Text;
using System.Text.Json;
using MongoDB.Bson;

namespace notification_service.Contracts;

public sealed record NegotiationOfferSnapshotV1(string OfferId, DateTime ExpiresAtUtc, bool? WasSent);

public sealed record NegotiationEventV1(
    Guid EventId,
    string EventType,
    DateTime OccurredAt,
    string NegotiationId,
    string RequesterUsername,
    string TaskMasterId,
    string TaskMasterUsername,
    int NegotiationVersion,
    NegotiationOfferSnapshotV1 Payload,
    string? AgentRunId,
    string? ActionId)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public const string Offered = "NEGOTIATION_OFFERED";
    public const string Countered = "NEGOTIATION_COUNTERED";
    public const string Agreed = "NEGOTIATION_AGREED";
    public const string Declined = "NEGOTIATION_DECLINED";
    public const string Expired = "NEGOTIATION_EXPIRED";
    public const string Cancelled = "NEGOTIATION_CANCELLED";

    public static NegotiationEventV1 Decode(byte[]? key, byte[]? body)
    {
        if (body is null)
            throw new JsonException("Negotiation event body is missing.");

        try
        {
            StrictUtf8.GetCharCount(body);
            using var document = JsonDocument.Parse(body);
            return ValidateAndReadEvent(key, document.RootElement);
        }
        catch (DecoderFallbackException ex)
        {
            throw new JsonException("Negotiation event body is not valid UTF-8.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException("Negotiation event contains an invalid JSON string.", ex);
        }
    }

    private static NegotiationEventV1 ValidateAndReadEvent(byte[]? key, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Negotiation event must be an object.");
        var schemaVersion = Integer(root, "schemaVersion");
        if (schemaVersion != 1)
            throw new JsonException($"Unsupported negotiation event schema version {schemaVersion}.");

        ValidateFields(root, "envelope", "eventId", "eventType", "schemaVersion", "occurredAt", "negotiationId",
            "requesterUsername", "taskMasterId", "taskMasterUsername", "negotiationVersion", "payload", "agentRunId", "actionId");
        if (!Guid.TryParseExact(Text(root, "eventId"), "D", out var eventId))
            throw new JsonException("Invalid negotiation eventId.");
        var eventType = Text(root, "eventType");
        if (eventType is not (Offered or Countered or Agreed or Declined or Expired or Cancelled))
            throw new JsonException("Unsupported negotiation event type.");
        var negotiationId = Text(root, "negotiationId");
        if (!ObjectId.TryParse(negotiationId, out var objectId) || objectId.ToString() != negotiationId)
            throw new JsonException("Invalid negotiationId.");
        if (key is null || !key.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(negotiationId)))
            throw new JsonException("Kafka key does not match negotiationId.");

        var version = Integer(root, "negotiationVersion");
        if (version < 1)
            throw new JsonException("Invalid negotiationVersion.");
        var actionId = OptionalText(root, "actionId");
        if (actionId is not null && (actionId.Length > 128 ||
            actionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))))
            throw new JsonException("Invalid negotiation event actionId.");

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            throw new JsonException("Negotiation event payload must be an object.");
        ValidateFields(payload, "payload", "offerId", "expiresAtUtc", "wasSent");
        var initialSend = eventType == Offered && version == 1;
        bool? wasSent = null;
        if (payload.TryGetProperty("wasSent", out var sent))
        {
            if (initialSend || sent.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Invalid wasSent for negotiation event.");
            wasSent = sent.GetBoolean();
        }
        else if (!initialSend)
        {
            throw new JsonException("Negotiation event requires wasSent.");
        }

        return new NegotiationEventV1(eventId, eventType, UtcDateTime(root, "occurredAt"), negotiationId,
            Text(root, "requesterUsername"), Text(root, "taskMasterId"), Text(root, "taskMasterUsername"), version,
            new NegotiationOfferSnapshotV1(Text(payload, "offerId"), UtcDateTime(payload, "expiresAtUtc"), wasSent),
            OptionalText(root, "agentRunId"), actionId);
    }

    private static void ValidateFields(JsonElement element, string part, params string[] fields)
    {
        var allowed = new HashSet<string>(fields, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Remove(property.Name))
                throw new JsonException($"Negotiation event {part} contains an unknown or duplicate field.");
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
        && property.GetString() is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new JsonException($"Invalid or missing negotiation event {name}.");

    private static string? OptionalText(JsonElement element, string name) =>
        element.TryGetProperty(name, out _) ? Text(element, name) : null;

    private static int Integer(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var value)
            ? value
            : throw new JsonException($"Invalid or missing negotiation event {name}.");

    private static DateTime UtcDateTime(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
        && property.TryGetDateTime(out var value) && value.Kind == DateTimeKind.Utc &&
        property.GetString() is { Length: >= 20 } text && text[16] == ':' && text.EndsWith('Z')
            ? value
            : throw new JsonException($"Invalid UTC negotiation event {name}.");
}
