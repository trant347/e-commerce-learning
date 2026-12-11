using calendar_service.Model;
using calendar_service.Services.DAO;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Xunit;

namespace calendar_service.Tests
{
    public sealed class MongoNegotiationFactAttribute : FactAttribute
    {
        public MongoNegotiationFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CALENDAR_NEGOTIATION_TEST_MONGO")))
                Skip = "Set CALENDAR_NEGOTIATION_TEST_MONGO to an isolated MongoDB 6+ test server.";
        }
    }

    public class NegotiationRepositoryMongoIntegrationTests : IAsyncLifetime
    {
        private IMongoClient _client = null!;
        private IMongoDatabase _database = null!;
        private readonly string _databaseName = $"calendar_negotiation_test_{Guid.NewGuid():N}";

        public async Task InitializeAsync()
        {
            var settings = MongoClientSettings.FromConnectionString(
                Environment.GetEnvironmentVariable("CALENDAR_NEGOTIATION_TEST_MONGO")!);
            settings.ServerSelectionTimeout = TimeSpan.FromSeconds(10);
            _client = new MongoClient(settings);
            _database = _client.GetDatabase(_databaseName);
            await _database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        }

        public Task DisposeAsync() => _client.DropDatabaseAsync(_databaseName);

        [MongoNegotiationFact]
        public async Task CreateAndGet_RoundTripInitialOfferAndExactTerms()
        {
            foreach (var bookingId in new[] { null, ObjectId.GenerateNewId().ToString() })
            {
                var negotiation = InitialNegotiation(bookingId);
                await Repository().CreateAsync(negotiation);

                var stored = await Repository().GetByIdAsync(negotiation.Id);

                Assert.NotNull(stored);
                Assert.Equal(negotiation.Id, stored.Id);
                Assert.Equal(negotiation.RequesterUsername, stored.RequesterUsername);
                Assert.Equal(negotiation.TaskMasterId, stored.TaskMasterId);
                Assert.Equal(negotiation.TaskMasterUsername, stored.TaskMasterUsername);
                Assert.Equal(negotiation.Status, stored.Status);
                Assert.Equal(negotiation.CurrentOfferId, stored.CurrentOfferId);
                Assert.Equal(1, stored.CurrentOfferVersion);
                Assert.Equal(bookingId, stored.BookingId);
                Assert.Equal(negotiation.CreatedAt, stored.CreatedAt);
                Assert.Equal(negotiation.UpdatedAt, stored.UpdatedAt);
                Assert.Equal(negotiation.ExpiresAt, stored.ExpiresAt);
                var offer = Assert.Single(stored.Offers);
                Assert.Equal(negotiation.Offers[0], offer);
                Assert.All(new[]
                {
                    stored.CreatedAt, stored.UpdatedAt, stored.ExpiresAt,
                    offer.CreatedAt, offer.ExpiresAt, offer.SlotStart
                }, timestamp => Assert.Equal(DateTimeKind.Utc, timestamp.Kind));

                var raw = await RawAsync(negotiation.Id);
                Assert.Equal(BsonType.ObjectId, raw["_id"].BsonType);
                var embedded = Assert.Single(raw["Offers"].AsBsonArray).AsBsonDocument;
                Assert.Equal(BsonType.Decimal128, embedded["RatePerHour"].BsonType);
                Assert.Equal(offer.RatePerHour, Decimal128.ToDecimal(embedded["RatePerHour"].AsDecimal128));
            }
        }

        [MongoNegotiationFact]
        public async Task Create_AllowsIndependentNegotiationsForTheSameTaskMaster()
        {
            var first = InitialNegotiation();
            var second = InitialNegotiation();
            await Repository().CreateAsync(first);
            await Repository().CreateAsync(second);

            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(first.TaskMasterId, (await Repository().GetByIdAsync(first.Id))!.TaskMasterId);
            Assert.Equal(first.TaskMasterId, (await Repository().GetByIdAsync(second.Id))!.TaskMasterId);
        }

        [MongoNegotiationFact]
        public async Task Create_DuplicateIdCannotReplaceExistingTermsOrHistory()
        {
            var negotiation = InitialNegotiation();
            await Repository().CreateAsync(negotiation);
            var before = await RawAsync(negotiation.Id);
            var replacement = InitialNegotiation(id: negotiation.Id, rate: 1m);

            var error = await Assert.ThrowsAsync<MongoWriteException>(() => Repository().CreateAsync(replacement));

            Assert.Equal(ServerErrorCategory.DuplicateKey, error.WriteError.Category);
            Assert.Equal(before, await RawAsync(negotiation.Id));
        }

        [MongoNegotiationFact]
        public async Task Create_RejectsInconsistentInitialOfferWithoutWriting()
        {
            var valid = InitialNegotiation();
            var offer = valid.Offers[0];
            foreach (var offers in new IReadOnlyList<OfferRevision>[]
            {
                Array.Empty<OfferRevision>(),
                new[] { offer with { Version = 2 } },
                new[] { offer with { OfferId = "different-offer" } },
                new[] { offer, offer with { Version = 2 } }
            })
            {
                var invalid = new Negotiation
                {
                    Offers = offers,
                    CurrentOfferVersion = 1,
                    CurrentOfferId = offer.OfferId
                };
                await Assert.ThrowsAsync<ArgumentException>(() => Repository().CreateAsync(invalid));
                Assert.Null(await Repository().GetByIdAsync(invalid.Id));
            }

            var invalidVersion = new Negotiation
            {
                Offers = valid.Offers,
                CurrentOfferVersion = 2,
                CurrentOfferId = offer.OfferId
            };
            await Assert.ThrowsAsync<ArgumentException>(() => Repository().CreateAsync(invalidVersion));
            Assert.Null(await Repository().GetByIdAsync(invalidVersion.Id));
        }

        [MongoNegotiationFact]
        public async Task GetById_UnknownOrMalformedIdReturnsNull()
        {
            Assert.Null(await Repository().GetByIdAsync(ObjectId.GenerateNewId().ToString()));
            Assert.Null(await Repository().GetByIdAsync("not-an-object-id"));
        }

        private NegotiationRepository Repository()
        {
            var database = new Mock<IMongoDBService>();
            database.Setup(d => d.GetCollection<Negotiation>("Negotiation"))
                .Returns(_database.GetCollection<Negotiation>("Negotiation"));
            return new NegotiationRepository(database.Object);
        }

        private Task<BsonDocument> RawAsync(string id) =>
            _database.GetCollection<BsonDocument>("Negotiation")
                .Find(new BsonDocument("_id", ObjectId.Parse(id))).SingleAsync();

        private static Negotiation InitialNegotiation(
            string? bookingId = null, string? id = null, decimal rate = 12345678901234567890.12345678m)
        {
            var createdAt = new DateTime(2026, 12, 10, 12, 30, 45, 123, DateTimeKind.Utc);
            var offer = new OfferRevision
            {
                OfferId = Guid.NewGuid().ToString(),
                Version = 1,
                ProposedBy = bookingId is null
                    ? OfferRevision.ProposedByRequester : OfferRevision.ProposedByTaskMaster,
                SlotStart = createdAt.AddDays(2),
                DurationHours = 3,
                RatePerHour = rate,
                Currency = "USD",
                Message = bookingId is null ? null : "Please bring the required tools.",
                CreatedAt = createdAt,
                ExpiresAt = createdAt.AddDays(1)
            };
            return new Negotiation
            {
                Id = id ?? ObjectId.GenerateNewId().ToString(),
                RequesterUsername = "requester",
                TaskMasterId = "507f1f77bcf86cd799439011",
                TaskMasterUsername = "taskmaster",
                Status = Negotiation.StatusOffered,
                CurrentOfferVersion = 1,
                CurrentOfferId = offer.OfferId,
                BookingId = bookingId,
                Offers = new[] { offer },
                CreatedAt = createdAt,
                UpdatedAt = createdAt.AddMinutes(1),
                ExpiresAt = offer.ExpiresAt
            };
        }
    }
}
