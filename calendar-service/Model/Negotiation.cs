using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace calendar_service.Model
{
    public sealed class Negotiation
    {
        public const string StatusDraft = "DRAFT";
        public const string StatusAwaitingRequesterApproval = "AWAITING_REQUESTER_APPROVAL";
        public const string StatusOffered = "OFFERED";
        public const string StatusCountered = "COUNTERED";
        public const string StatusAgreed = "AGREED";
        public const string StatusBookingCreated = "BOOKING_CREATED";
        public const string StatusDeclined = "DECLINED";
        public const string StatusExpired = "EXPIRED";
        public const string StatusCancelled = "CANCELLED";

        public const int MaxOfferRevisions = 6;

        [BsonId]
        [BsonRepresentation(BsonType.ObjectId)]
        public string Id { get; init; } = ObjectId.GenerateNewId().ToString();

        public string RequesterUsername { get; init; } = string.Empty;
        public string TaskMasterId { get; init; } = string.Empty;
        public string TaskMasterUsername { get; init; } = string.Empty;
        public string Status { get; init; } = StatusDraft;
        public int CurrentOfferVersion { get; init; }
        public string CurrentOfferId { get; init; } = string.Empty;
        public string? BookingId { get; init; }
        public IReadOnlyList<OfferRevision> Offers { get; init; } = Array.Empty<OfferRevision>();

        [BsonIgnoreIfNull]
        public IReadOnlyList<NegotiationActionReceipt>? ActionReceipts { get; init; }

        [BsonIgnoreIfNull]
        public IReadOnlyList<NegotiationOutboxEntry>? PendingEvents { get; init; }

        [BsonIgnoreIfNull]
        public DateTime? NextDispatchAtUtc { get; init; }

        [BsonIgnoreIfNull]
        public string? DispatchLeaseToken { get; init; }

        [BsonIgnoreIfDefault]
        public int DispatchAttemptCount { get; init; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime ExpiresAt { get; init; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime CreatedAt { get; init; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime UpdatedAt { get; init; }

        [BsonIgnoreIfNull]
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime? FirstSentAtUtc { get; init; }
    }
}
