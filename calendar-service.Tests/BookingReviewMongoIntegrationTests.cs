using calendar_service.Model;
using calendar_service.Contracts;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Payment.Contracts.V1;
using Xunit;

namespace calendar_service.Tests
{
    public sealed class MongoReviewFactAttribute : FactAttribute
    {
        public MongoReviewFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CALENDAR_REVIEW_TEST_MONGO")))
                Skip = "Set CALENDAR_REVIEW_TEST_MONGO to an isolated MongoDB 6+ test server.";
        }
    }

    public class BookingReviewMongoIntegrationTests : IAsyncLifetime
    {
        private IMongoClient _client = null!;
        private IMongoDatabase _database = null!;
        private IMongoCollection<Booking> _bookings = null!;
        private readonly string _databaseName = $"calendar_review_test_{Guid.NewGuid():N}";

        public async Task InitializeAsync()
        {
            MongoDbGuidSupport.Register();
            var settings = MongoClientSettings.FromConnectionString(
                Environment.GetEnvironmentVariable("CALENDAR_REVIEW_TEST_MONGO")!);
            settings.ServerSelectionTimeout = TimeSpan.FromSeconds(10);
            _client = new MongoClient(settings);
            _database = _client.GetDatabase(_databaseName);
            _bookings = _database.GetCollection<Booking>("Booking");
            await _database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        }

        public Task DisposeAsync() => _client.DropDatabaseAsync(_databaseName);

        [MongoReviewFact]
        public async Task CompetingIdenticalSubmissions_OnlyOneWriteAndStableRetries()
        {
            var booking = BookingReviewServiceTests.Eligible();
            await InsertLegacyAsync(booking);
            var before = await RawAsync(booking.Id!);
            const int competitors = 16;
            var service = BuildContendingService(competitors);
            var results = await Task.WhenAll(Enumerable.Range(0, competitors).Select(_ =>
                service.SubmitAsync(booking.Id!, " ALICE ", BookingReviewServiceTests.Payload(5, " great "))));

            Assert.Single(results.Where(r => r.Outcome == BookingReviewSubmissionOutcome.Created));
            Assert.Equal(competitors - 1, results.Count(r => r.Outcome == BookingReviewSubmissionOutcome.Existing));
            var stored = (await _bookings.Find(b => b.Id == booking.Id).SingleAsync()).Review!;
            Assert.All(results, r =>
            {
                Assert.Equal(stored.Id, r.Review!.Id);
                Assert.Equal(stored.CreatedAt, r.Review.CreatedAt);
                Assert.Equal("great", r.Review.Comment);
            });
            var after = await RawAsync(booking.Id!);
            Assert.True(after.Contains("Review"));
            after.Remove("Review");
            Assert.Equal(before, after);

            var retry = await new BookingReviewService(DatabaseAdapter()).SubmitAsync(
                booking.Id!, "alice", BookingReviewServiceTests.Payload(5, "great"));
            Assert.Equal(BookingReviewSubmissionOutcome.Existing, retry.Outcome);
            Assert.Equal(stored.Id, retry.Review!.Id);
            Assert.Equal(stored.CreatedAt, retry.Review.CreatedAt);
        }

        [MongoReviewFact]
        public async Task CompetingDifferentSubmissions_OnlyOneReviewAndNoLoserDisclosure()
        {
            var booking = BookingReviewServiceTests.Eligible();
            await _bookings.InsertOneAsync(booking);
            const int competitors = 12;
            var service = BuildContendingService(competitors);
            var results = await Task.WhenAll(Enumerable.Range(0, competitors).Select(i =>
                service.SubmitAsync(booking.Id!, "alice", BookingReviewServiceTests.Payload(3, $"review {i}"))));

            var winner = Assert.Single(results.Where(r => r.Outcome == BookingReviewSubmissionOutcome.Created));
            Assert.Equal(competitors - 1, results.Count(r => r.Outcome == BookingReviewSubmissionOutcome.Conflict));
            Assert.All(results.Where(r => r.Outcome == BookingReviewSubmissionOutcome.Conflict), r => Assert.Null(r.Review));
            var stored = (await _bookings.Find(b => b.Id == booking.Id).SingleAsync()).Review!;
            Assert.Equal(winner.Review!.Id, stored.Id);
            Assert.Equal(winner.Review.Comment, stored.Comment);
            Assert.Equal(1, await _bookings.CountDocumentsAsync(b => b.Review != null));
        }

        [MongoReviewFact]
        public async Task EligibilityChangesBeforeWrite_AreEnforcedByMongoFilter()
        {
            foreach (var change in new[] { "owner", "status", "proof", "blankProof" })
            {
                var booking = BookingReviewServiceTests.Eligible();
                booking.Id = ObjectId.GenerateNewId().ToString();
                await _bookings.InsertOneAsync(booking);
                var intercepted = CollectionAdapter();
                intercepted.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Booking>>(),
                    It.IsAny<UpdateDefinition<Booking>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                    .Returns(async (FilterDefinition<Booking> filter, UpdateDefinition<Booking> update,
                        UpdateOptions options, CancellationToken token) =>
                    {
                        var mutation = change switch
                        {
                            "owner" => Builders<Booking>.Update.Set(b => b.RequesterUsername, "other"),
                            "status" => Builders<Booking>.Update.Set(b => b.Status, Booking.StatusImplemented),
                            "proof" => Builders<Booking>.Update.Unset(b => b.ProofFileUrl),
                            _ => Builders<Booking>.Update.Set(b => b.ProofFileUrl, " \t")
                        };
                        await _bookings.UpdateOneAsync(b => b.Id == booking.Id, mutation, cancellationToken: token);
                        return await _bookings.UpdateOneAsync(filter, update, options, token);
                    });
                var result = await new BookingReviewService(DatabaseAdapter(intercepted.Object)).SubmitAsync(
                    booking.Id, "alice", BookingReviewServiceTests.Payload(3));
                Assert.Equal(change == "owner" ? BookingReviewSubmissionOutcome.Forbidden
                    : BookingReviewSubmissionOutcome.Conflict, result.Outcome);
                Assert.Null((await _bookings.Find(b => b.Id == booking.Id).SingleAsync()).Review);
            }
        }

        [MongoReviewFact]
        public async Task PartialReadIndex_UsesSerializedFieldsAndExcludesUnreviewedBookings()
        {
            var service = new BookingReviewService(DatabaseAdapter());
            var booking = BookingReviewServiceTests.Eligible();
            await InsertLegacyAsync(booking);
            await service.SubmitAsync(booking.Id!, "alice", BookingReviewServiceTests.Payload(2));
            var unreviewed = BookingReviewServiceTests.Eligible();
            unreviewed.Id = ObjectId.GenerateNewId().ToString();
            await _bookings.InsertOneAsync(unreviewed);

            using var cursor = await _bookings.Indexes.ListAsync();
            var index = Assert.Single((await cursor.ToListAsync())
                .Where(i => i["name"] == "taskmaster_reviews_newest"));
            Assert.Equal(new BsonDocument
            {
                { "TaskMasterId", 1 }, { "Review.CreatedAt", -1 }, { "_id", -1 }
            }, index["key"]);
            var read = await _bookings.Find(b => b.TaskMasterId == booking.TaskMasterId && b.Review != null,
                new FindOptions { Hint = "taskmaster_reviews_newest" }).ToListAsync();
            Assert.Single(read);
            Assert.Equal(booking.Id, read[0].Id);
        }

        [MongoReviewFact]
        public async Task PaymentResultReplayAndReapplication_PreserveSavedReviewAndFinancialFields()
        {
            var booking = BookingReviewServiceTests.Eligible();
            booking.Status = Booking.StatusImplemented;
            booking.SlotStart = DateTime.UtcNow.AddDays(-2);
            booking.EscrowId = Guid.NewGuid();
            booking.EscrowStatus = EscrowStatus.Funded;
            booking.AgreedAmount = 50m;
            booking.AgreedCurrency = "USD";
            booking.ReleaseRequestedAt = DateTime.UtcNow.AddDays(-1);
            await _bookings.InsertOneAsync(booking);
            var bookings = new BookingService(DatabaseAdapter(), NullLogger<BookingService>.Instance);
            var payment = new PaymentResultV1
            {
                SagaId = Guid.NewGuid(),
                BookingId = booking.Id!,
                EscrowId = booking.EscrowId.Value,
                TransactionId = Guid.NewGuid(),
                Operation = PaymentOperation.ReleaseEscrow,
                Status = PaymentResultV1.StatusApproved,
                Amount = 50m,
                Currency = "USD"
            };
            await bookings.ApplyApprovedPaymentResultAsync(payment);
            var reviews = new BookingReviewService(DatabaseAdapter());
            await reviews.SubmitAsync(booking.Id!, "alice", BookingReviewServiceTests.Payload(4));
            var before = await RawAsync(booking.Id!);
            var replay = await bookings.ApplyApprovedPaymentResultAsync(payment);
            Assert.Equal(PaymentResultApplicationOutcome.AlreadyApplied, replay.Outcome);
            Assert.Equal(before, await RawAsync(booking.Id!));

            // Exercise the actual $set payment path with a stored review too, rather than
            // proving only the replay fast path leaves it intact.
            await _bookings.UpdateOneAsync(b => b.Id == booking.Id,
                Builders<Booking>.Update.Set(b => b.Status, Booking.StatusImplemented)
                    .Set(b => b.EscrowStatus, EscrowStatus.Funded));
            var reapplied = await bookings.ApplyApprovedPaymentResultAsync(payment);
            Assert.Equal(PaymentResultApplicationOutcome.Applied, reapplied.Outcome);
            var after = await RawAsync(booking.Id!);
            Assert.Equal(before["Review"], after["Review"]);
            Assert.Equal(before["AgreedAmount"], after["AgreedAmount"]);
            Assert.Equal(before["EscrowId"], after["EscrowId"]);
            Assert.Equal(before["ProofFileUrl"], after["ProofFileUrl"]);
            Assert.NotNull(BookingResponse.From(reapplied.Booking).Review);
        }

        private Task InsertLegacyAsync(Booking booking)
        {
            var raw = booking.ToBsonDocument();
            raw.Remove("Review");
            return _database.GetCollection<BsonDocument>("Booking").InsertOneAsync(raw);
        }

        private Task<BsonDocument> RawAsync(string id) =>
            _database.GetCollection<BsonDocument>("Booking").Find(new BsonDocument("_id", ObjectId.Parse(id))).SingleAsync();

        private IMongoDBService DatabaseAdapter(IMongoCollection<Booking>? collection = null)
        {
            var database = new Mock<IMongoDBService>();
            database.Setup(d => d.GetCollection<Booking>("Booking")).Returns(collection ?? _bookings);
            return database.Object;
        }

        private Mock<IMongoCollection<Booking>> CollectionAdapter()
        {
            var collection = new Mock<IMongoCollection<Booking>>();
            collection.SetupGet(c => c.Indexes).Returns(_bookings.Indexes);
            collection.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<FindOptions<Booking, Booking>>(), It.IsAny<CancellationToken>()))
                .Returns((FilterDefinition<Booking> filter, FindOptions<Booking, Booking> options, CancellationToken token) =>
                    _bookings.FindAsync(filter, options, token));
            return collection;
        }

        private BookingReviewService BuildContendingService(int competitors)
        {
            var collection = CollectionAdapter();
            var arrived = 0;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            collection.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Booking>>(),
                It.IsAny<UpdateDefinition<Booking>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .Returns(async (FilterDefinition<Booking> filter, UpdateDefinition<Booking> update,
                    UpdateOptions options, CancellationToken token) =>
                {
                    if (Interlocked.Increment(ref arrived) == competitors) ready.SetResult();
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                    return await _bookings.UpdateOneAsync(filter, update, options, token);
                });
            return new BookingReviewService(DatabaseAdapter(collection.Object));
        }
    }
}
