using System.Text.Json;
using calendar_service.Contracts;
using calendar_service.Model;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using MongoDB.Bson;
using MongoDB.Driver;

namespace calendar_service.Services.Implementation
{
    public sealed class BookingReviewService : IBookingReviewService
    {
        private const string ProfileReviewIndex = "taskmaster_reviews_newest";
        private static readonly FilterDefinition<Booking> Reviewed =
            Builders<Booking>.Filter.Type(b => b.Review, BsonType.Document);
        private readonly IMongoCollection<Booking> _collection;

        public BookingReviewService(IMongoDBService database)
        {
            _collection = database.GetCollection<Booking>("Booking");
            _collection.Indexes.CreateOne(new CreateIndexModel<Booking>(
                Builders<Booking>.IndexKeys
                    .Ascending(b => b.TaskMasterId)
                    .Descending(b => b.Review!.CreatedAt)
                    .Descending(b => b.Id),
                new CreateIndexOptions<Booking>
                {
                    Name = ProfileReviewIndex,
                    PartialFilterExpression = Reviewed
                }));
        }

        public async Task<TaskMasterReviewsResponse> ListForTaskMasterAsync(
            string taskMasterId, int page, int pageSize, CancellationToken cancellationToken = default)
        {
            // Match and sort before the facet so both branches use the partial index's ordered input.
            var result = await _collection.Aggregate(new AggregateOptions { Hint = ProfileReviewIndex })
                .Match(Builders<Booking>.Filter.Eq(b => b.TaskMasterId, taskMasterId) & Reviewed)
                .Sort(Builders<Booking>.Sort.Descending(b => b.Review!.CreatedAt).Descending(b => b.Id))
                .Project(new BsonDocument
                {
                    { "_id", 0 }, { "id", "$Review._id" }, { "rating", "$Review.Rating" },
                    { "comment", "$Review.Comment" }, { "createdAt", "$Review.CreatedAt" }
                })
                .AppendStage<BsonDocument>(new BsonDocument("$facet", new BsonDocument
                {
                    { "items", new BsonArray
                        {
                            new BsonDocument("$skip", (page - 1) * pageSize),
                            new BsonDocument("$limit", pageSize)
                        }
                    },
                    { "summary", new BsonArray
                        {
                            new BsonDocument("$group", new BsonDocument
                            {
                                { "_id", BsonNull.Value },
                                { "count", new BsonDocument("$sum", 1) },
                                { "average", new BsonDocument("$avg", "$rating") }
                            })
                        }
                    }
                }))
                .SingleAsync(cancellationToken);

            var items = result["items"].AsBsonArray.Select(item => new PublicBookingReviewResponse(
                item["id"].AsString,
                item["rating"].AsInt32,
                item.AsBsonDocument.GetValue("comment", BsonNull.Value) is { IsBsonNull: false } comment
                    ? comment.AsString : null,
                item["createdAt"].ToUniversalTime())).ToArray();
            var summary = result["summary"].AsBsonArray.SingleOrDefault();
            return new(items, page, pageSize, summary?["count"].ToInt64() ?? 0, summary?["average"].ToDouble());
        }

        public async Task<BookingReviewSubmission> SubmitAsync(
            string bookingId,
            string? callerUsername,
            SubmitBookingReviewRequest? request,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(callerUsername))
                return new(BookingReviewSubmissionOutcome.Unauthenticated);

            if (!ObjectId.TryParse(bookingId, out var id))
                return Invalid("bookingId", "Booking ID must be a valid ObjectId.");

            bookingId = id.ToString();
            var caller = callerUsername.Trim().ToLowerInvariant();
            var validation = Validate(request, out var rating, out var comment);
            if (validation != null) return validation;

            var booking = await FindAsync(bookingId, cancellationToken);
            var existing = Classify(booking, caller, rating, comment);
            if (existing != null) return existing;

            var review = new BookingReview
            {
                Id = Guid.NewGuid().ToString("D"),
                Rating = rating,
                Comment = comment,
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime
            };
            var filter = Builders<Booking>.Filter;
            // Pin the validated non-blank proof value so a concurrent removal/change cannot
            // bypass eligibility. Equality with null also matches legacy missing reviews.
            var eligible = filter.Eq(b => b.Id, bookingId)
                & filter.Eq(b => b.RequesterUsername, caller)
                & filter.Eq(b => b.Status, Booking.StatusCompleted)
                & filter.Eq(b => b.ProofFileUrl, booking!.ProofFileUrl)
                & filter.Eq(b => b.Review, null);
            var result = await _collection.UpdateOneAsync(
                eligible,
                Builders<Booking>.Update.Set(b => b.Review, review),
                cancellationToken: cancellationToken);

            if (result.MatchedCount == 1)
                return new(BookingReviewSubmissionOutcome.Created, review);

            var current = await FindAsync(bookingId, cancellationToken);
            return Classify(current, caller, rating, comment)
                ?? new(BookingReviewSubmissionOutcome.Conflict);
        }

        private async Task<Booking?> FindAsync(string bookingId, CancellationToken cancellationToken) =>
            await _collection.Find(b => b.Id == bookingId).FirstOrDefaultAsync(cancellationToken);

        private static BookingReviewSubmission? Classify(
            Booking? booking, string caller, int rating, string? comment)
        {
            if (booking == null) return new(BookingReviewSubmissionOutcome.NotFound);
            if (booking.RequesterUsername != caller)
                return new(BookingReviewSubmissionOutcome.Forbidden);

            if (booking.Review != null)
                return booking.Review.Rating == rating && booking.Review.Comment == comment
                    ? new(BookingReviewSubmissionOutcome.Existing, booking.Review)
                    : new(BookingReviewSubmissionOutcome.Conflict);

            if (booking.Status != Booking.StatusCompleted || string.IsNullOrWhiteSpace(booking.ProofFileUrl))
                return new(BookingReviewSubmissionOutcome.Conflict);

            return null;
        }

        private static BookingReviewSubmission? Validate(
            SubmitBookingReviewRequest? request, out int rating, out string? comment)
        {
            rating = 0;
            comment = null;
            if (request == null) return Invalid("body", "A review body is required.");
            if (request.Rating.ValueKind != JsonValueKind.Number
                || !request.Rating.TryGetInt32(out rating) || rating is < 1 or > 5)
                return Invalid("rating", "Rating must be an integer from 1 to 5.");

            if (request.Comment.ValueKind == JsonValueKind.String)
            {
                comment = request.Comment.GetString()!.Trim();
                if (comment.Length == 0) comment = null;
            }
            else if (request.Comment.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return Invalid("comment", "Comment must be a string or null.");

            if (comment?.Length > 2000)
                return Invalid("comment", "Comment cannot exceed 2,000 UTF-16 code units.");
            if (rating is 1 or 5 && comment == null)
                return Invalid("comment", "A comment is required for a 1-star or 5-star rating.");

            return null;
        }

        private static BookingReviewSubmission Invalid(string field, string message) =>
            new(BookingReviewSubmissionOutcome.Invalid, Errors:
                new Dictionary<string, string[]> { [field] = new[] { message } });
    }
}
