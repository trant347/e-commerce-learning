using System.Text.Json;
using calendar_service.Contracts;
using calendar_service.Model;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using Xunit;

namespace calendar_service.Tests
{
    public class BookingReviewServiceTests
    {
        private const string BookingId = "507f1f77bcf86cd799439011";

        [Fact]
        public void LegacyBookingWithoutReview_RemainsReadableAndMapsNull()
        {
            var booking = BsonSerializer.Deserialize<Booking>(new BsonDocument
            {
                { "_id", ObjectId.Parse(BookingId) },
                { "RequesterUsername", "alice" },
                { "Status", Booking.StatusCompleted },
                { "ProofFileUrl", "proof.jpg" }
            });

            Assert.Null(booking.Review);
            Assert.Null(BookingResponse.From(booking).Review);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"rating\":null}")]
        [InlineData("{\"rating\":\"3\"}")]
        [InlineData("{\"rating\":true}")]
        [InlineData("{\"rating\":2.5}")]
        [InlineData("{\"rating\":3.0}")]
        [InlineData("{\"rating\":0}")]
        [InlineData("{\"rating\":6}")]
        [InlineData("{\"rating\":2147483648}")]
        public async Task SubmitAsync_InvalidRating_RejectsWithoutDatabaseRead(string json)
        {
            var (service, collection) = Build();
            var result = await service.SubmitAsync(BookingId, "alice", Request(json));

            Assert.Equal(BookingReviewSubmissionOutcome.Invalid, result.Outcome);
            Assert.Contains("rating", result.Errors!.Keys);
            VerifyNoReadOrWrite(collection);
        }

        [Theory]
        [InlineData("{\"rating\":1}")]
        [InlineData("{\"rating\":5,\"comment\":\" \\t\\n\"}")]
        [InlineData("{\"rating\":3,\"comment\":42}")]
        [InlineData("{\"rating\":3,\"comment\":true}")]
        [InlineData("{\"rating\":3,\"comment\":[]}")]
        [InlineData("{\"rating\":3,\"comment\":{}}")]
        public async Task SubmitAsync_InvalidComment_RejectsWithoutDatabaseRead(string json)
        {
            var (service, collection) = Build();
            var result = await service.SubmitAsync(BookingId, "alice", Request(json));

            Assert.Equal(BookingReviewSubmissionOutcome.Invalid, result.Outcome);
            Assert.Contains("comment", result.Errors!.Keys);
            VerifyNoReadOrWrite(collection);
        }

        [Fact]
        public async Task SubmitAsync_CommentLimit_CountsNormalizedUtf16CodeUnits()
        {
            var (service, collection) = Build(Eligible());
            var boundary = string.Concat(Enumerable.Repeat("\U0001F600", 1000));
            var accepted = await service.SubmitAsync(BookingId, "alice", Payload(5, $" {boundary} "));
            var rejected = await service.SubmitAsync(BookingId, "alice", Payload(5, boundary + "x"));

            Assert.Equal(BookingReviewSubmissionOutcome.Created, accepted.Outcome);
            Assert.Equal(boundary, accepted.Review!.Comment);
            Assert.Equal(BookingReviewSubmissionOutcome.Invalid, rejected.Outcome);
            Assert.Contains("comment", rejected.Errors!.Keys);
            VerifyWrites(collection, Times.Once());
        }

        [Theory]
        [InlineData(2, null)]
        [InlineData(3, " \t")]
        [InlineData(4, "")]
        [InlineData(1, " good ")]
        [InlineData(5, " good ")]
        public async Task SubmitAsync_ValidPayload_NormalizesAndCreates(int rating, string? comment)
        {
            var (service, _) = Build(Eligible());
            var result = await service.SubmitAsync(BookingId, " ALICE ", Payload(rating, comment));

            Assert.Equal(BookingReviewSubmissionOutcome.Created, result.Outcome);
            Assert.Equal(rating, result.Review!.Rating);
            Assert.Equal(string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(), result.Review.Comment);
            Assert.True(Guid.TryParse(result.Review.Id, out _));
            Assert.Equal(DateTimeKind.Utc, result.Review.CreatedAt.Kind);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" \t")]
        public async Task SubmitAsync_NoIdentity_RejectsBeforeDatabaseAccess(string? caller)
        {
            var (service, collection) = Build();
            var result = await service.SubmitAsync(BookingId, caller, Payload(3));
            Assert.Equal(BookingReviewSubmissionOutcome.Unauthenticated, result.Outcome);
            VerifyNoReadOrWrite(collection);
        }

        [Fact]
        public async Task SubmitAsync_InvalidIdOrMissingBody_ReturnsFieldErrors()
        {
            var (service, collection) = Build();
            Assert.Contains("bookingId", (await service.SubmitAsync("bad", "alice", Payload(3))).Errors!.Keys);
            Assert.Contains("body", (await service.SubmitAsync(BookingId, "alice", null)).Errors!.Keys);
            VerifyNoReadOrWrite(collection);
        }

        [Theory]
        [InlineData("owner")]
        [InlineData("stranger")]
        [InlineData("admin")]
        public async Task SubmitAsync_NonRequester_NeverDisclosesExistingReview(string caller)
        {
            var booking = Eligible();
            booking.Review = Review();
            var (service, collection) = Build(booking);
            var result = await service.SubmitAsync(BookingId, caller, Payload(3));

            Assert.Equal(BookingReviewSubmissionOutcome.Forbidden, result.Outcome);
            Assert.Null(result.Review);
            Assert.Null(result.Errors);
            VerifyWrites(collection, Times.Never());
        }

        [Theory]
        [InlineData(Booking.StatusPending)]
        [InlineData(Booking.StatusAccepted)]
        [InlineData(Booking.StatusInProgress)]
        [InlineData(Booking.StatusImplemented)]
        [InlineData(Booking.StatusDeclined)]
        [InlineData(Booking.StatusCancelled)]
        public async Task SubmitAsync_NotCompleted_Conflicts(string status)
        {
            var booking = Eligible();
            booking.Status = status;
            var (service, collection) = Build(booking);
            Assert.Equal(BookingReviewSubmissionOutcome.Conflict,
                (await service.SubmitAsync(BookingId, "alice", Payload(3))).Outcome);
            VerifyWrites(collection, Times.Never());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" \t\n")]
        [InlineData("\u00a0\u2003")]
        public async Task SubmitAsync_NoStoredProof_Conflicts(string? proof)
        {
            var booking = Eligible();
            booking.ProofFileUrl = proof;
            var (service, collection) = Build(booking);
            Assert.Equal(BookingReviewSubmissionOutcome.Conflict,
                (await service.SubmitAsync(BookingId, "alice", Payload(3))).Outcome);
            VerifyWrites(collection, Times.Never());
        }

        [Fact]
        public async Task SubmitAsync_MissingBooking_ReturnsNotFound()
        {
            var (service, _) = Build((Booking?)null);
            Assert.Equal(BookingReviewSubmissionOutcome.NotFound,
                (await service.SubmitAsync(BookingId, "alice", Payload(3))).Outcome);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SubmitAsync_IdenticalRetry_ReturnsSavedIdentityAndTimestamp(bool lostRace)
        {
            var saved = Eligible();
            saved.Review = Review();
            var (service, collection) = lostRace ? Build(Eligible(), saved) : Build(saved);
            if (lostRace) SetupWrite(collection, 0);

            var result = await service.SubmitAsync(BookingId, "alice", Payload(3, " saved "));
            Assert.Equal(BookingReviewSubmissionOutcome.Existing, result.Outcome);
            Assert.Same(saved.Review, result.Review);
            VerifyWrites(collection, lostRace ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData("different", 3)]
        [InlineData("saved", 4)]
        public async Task SubmitAsync_DifferentRetry_ConflictsWithoutReturningReview(string comment, int rating)
        {
            var saved = Eligible();
            saved.Review = Review();
            var (service, collection) = Build(Eligible(), saved);
            SetupWrite(collection, 0);
            var result = await service.SubmitAsync(BookingId, "alice", Payload(rating, comment));
            Assert.Equal(BookingReviewSubmissionOutcome.Conflict, result.Outcome);
            Assert.Null(result.Review);
        }

        [Theory]
        [InlineData("deleted", BookingReviewSubmissionOutcome.NotFound)]
        [InlineData("owner", BookingReviewSubmissionOutcome.Forbidden)]
        [InlineData("proof", BookingReviewSubmissionOutcome.Conflict)]
        [InlineData("status", BookingReviewSubmissionOutcome.Conflict)]
        [InlineData("eligible", BookingReviewSubmissionOutcome.Conflict)]
        public async Task SubmitAsync_FailedWrite_RefetchesAndClassifiesWithoutLeaks(
            string change, BookingReviewSubmissionOutcome expected)
        {
            Booking? current = Eligible();
            if (change == "deleted") current = null;
            if (change == "owner")
            {
                current!.RequesterUsername = "other";
                current.Review = Review();
            }
            if (change == "proof") current!.ProofFileUrl = null;
            if (change == "status") current!.Status = Booking.StatusImplemented;
            var (service, collection) = Build(Eligible(), current);
            SetupWrite(collection, 0);

            var result = await service.SubmitAsync(BookingId, "alice", Payload(3));
            Assert.Equal(expected, result.Outcome);
            Assert.Null(result.Review);
            collection.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<FindOptions<Booking, Booking>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public async Task SubmitAsync_DatabaseFailure_IsNotClassifiedAsConflict()
        {
            var (service, collection) = Build(Eligible());
            collection.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<UpdateDefinition<Booking>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException());
            await Assert.ThrowsAsync<TimeoutException>(() => service.SubmitAsync(BookingId, "alice", Payload(3)));
        }

        internal static Booking Eligible() => new()
        {
            Id = BookingId,
            TaskMasterId = "507f1f77bcf86cd799439012",
            TaskMasterUsername = "owner",
            RequesterUsername = "alice",
            Status = Booking.StatusCompleted,
            ProofFileUrl = "proof.jpg"
        };

        internal static SubmitBookingReviewRequest Payload(int rating, string? comment = null) =>
            Request(JsonSerializer.Serialize(new { rating, comment }));

        private static SubmitBookingReviewRequest Request(string json) =>
            JsonSerializer.Deserialize<SubmitBookingReviewRequest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        private static BookingReview Review() => new()
        {
            Id = Guid.NewGuid().ToString("D"), Rating = 3, Comment = "saved",
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        private static (BookingReviewService, Mock<IMongoCollection<Booking>>) Build(params Booking?[] reads)
        {
            var collection = new Mock<IMongoCollection<Booking>>();
            collection.SetupGet(c => c.Indexes).Returns(new Mock<IMongoIndexManager<Booking>>().Object);
            var queue = new Queue<Booking?>(reads);
            collection.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<FindOptions<Booking, Booking>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    var booking = queue.Dequeue();
                    var cursor = new Mock<IAsyncCursor<Booking>>();
                    cursor.SetupGet(c => c.Current).Returns(booking == null ? Array.Empty<Booking>() : new[] { booking });
                    cursor.SetupSequence(c => c.MoveNextAsync(It.IsAny<CancellationToken>()))
                        .ReturnsAsync(true).ReturnsAsync(false);
                    return cursor.Object;
                });
            SetupWrite(collection, 1);
            var database = new Mock<IMongoDBService>();
            database.Setup(d => d.GetCollection<Booking>("Booking")).Returns(collection.Object);
            return (new BookingReviewService(database.Object), collection);
        }

        private static void SetupWrite(Mock<IMongoCollection<Booking>> collection, long matched) =>
            collection.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<UpdateDefinition<Booking>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UpdateResult.Acknowledged(matched, matched, null));

        private static void VerifyWrites(Mock<IMongoCollection<Booking>> collection, Times times) =>
            collection.Verify(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<UpdateDefinition<Booking>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), times);

        private static void VerifyNoReadOrWrite(Mock<IMongoCollection<Booking>> collection)
        {
            collection.Verify(c => c.FindAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<FindOptions<Booking, Booking>>(), It.IsAny<CancellationToken>()), Times.Never());
            VerifyWrites(collection, Times.Never());
        }
    }
}
