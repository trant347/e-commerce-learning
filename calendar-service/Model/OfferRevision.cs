using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace calendar_service.Model
{
    public sealed record OfferRevision
    {
        public const string ProposedByRequester = "REQUESTER";
        public const string ProposedByTaskMaster = "TASKMASTER";

        public string OfferId { get; init; } = string.Empty;
        public int Version { get; init; }
        public string ProposedBy { get; init; } = string.Empty;

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime SlotStart { get; init; }

        public int DurationHours { get; init; }

        [BsonRepresentation(BsonType.Decimal128)]
        public decimal RatePerHour { get; init; }

        public string Currency { get; init; } = string.Empty;
        public string? Message { get; init; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime CreatedAt { get; init; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime ExpiresAt { get; init; }
    }
}
