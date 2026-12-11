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

        [MongoNegotiationFact]
        public async Task ParticipantLists_FilterByRoleAndIncludeTerminalNegotiations()
        {
            var createdAt = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var first = InitialNegotiation(
                id: "000000000000000000000001", requesterUsername: "alice",
                taskMasterUsername: "bob", createdAtUtc: createdAt);
            var second = InitialNegotiation(
                id: "000000000000000000000002", requesterUsername: "alice",
                taskMasterUsername: "bob", status: Negotiation.StatusExpired, createdAtUtc: createdAt);
            var third = InitialNegotiation(
                requesterUsername: "dave", taskMasterUsername: "bob",
                status: Negotiation.StatusCountered, createdAtUtc: createdAt.AddHours(1));
            var reversedRoles = InitialNegotiation(
                requesterUsername: "bob", taskMasterUsername: "alice",
                status: Negotiation.StatusAgreed, createdAtUtc: createdAt.AddHours(2));
            var unrelated = InitialNegotiation(requesterUsername: "other", taskMasterUsername: "other");
            await _database.GetCollection<Negotiation>("Negotiation").InsertManyAsync(
                new[] { first, second, third, reversedRoles, unrelated });

            var outgoing = await Repository().ListForRequesterAsync("alice");
            var incoming = await Repository().ListForTaskMasterAsync("bob");

            Assert.Equal(new[] { second.Id, first.Id }, outgoing.Select(n => n.Id));
            Assert.Equal(new[] { third.Id, second.Id, first.Id }, incoming.Select(n => n.Id));
            Assert.Equal(reversedRoles.Id,
                Assert.Single(await Repository().ListForRequesterAsync("bob")).Id);
            Assert.Equal(reversedRoles.Id,
                Assert.Single(await Repository().ListForTaskMasterAsync("alice")).Id);
            Assert.Empty(await Repository().ListForRequesterAsync("unknown"));
            Assert.Empty(await Repository().ListForTaskMasterAsync("unknown"));
        }

        [MongoNegotiationFact]
        public async Task FindDueForExpiration_IncludesOpenStatesAtCutoffButNotFutureOrTerminalRecords()
        {
            var cutoff = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
            var openStatuses = new[]
            {
                Negotiation.StatusDraft, Negotiation.StatusAwaitingRequesterApproval,
                Negotiation.StatusOffered, Negotiation.StatusCountered, Negotiation.StatusAgreed
            };
            var due = openStatuses.Select((status, i) => InitialNegotiation(
                status: status, expiresAt: cutoff.AddMilliseconds(-i))).ToArray();
            var future = openStatuses.Select(status => InitialNegotiation(
                status: status, expiresAt: cutoff.AddMilliseconds(1)));
            var terminal = new[]
            {
                Negotiation.StatusBookingCreated, Negotiation.StatusDeclined,
                Negotiation.StatusExpired, Negotiation.StatusCancelled
            }.Select(status => InitialNegotiation(status: status, expiresAt: cutoff.AddDays(-1)));
            await _database.GetCollection<Negotiation>("Negotiation")
                .InsertManyAsync(due.Concat(future).Concat(terminal));

            var result = await Repository().FindDueForExpirationAsync(cutoff);

            Assert.Equal(due.OrderBy(n => n.ExpiresAt).ThenBy(n => n.Id, StringComparer.Ordinal)
                .Select(n => n.Id), result.Select(n => n.Id));
        }

        [MongoNegotiationFact]
        public async Task FindDueForExpiration_UsesCurrentDeadlineAndPreservesCompleteHistory()
        {
            var cutoff = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
            var collection = _database.GetCollection<Negotiation>("Negotiation");
            var due = InitialNegotiation(expiresAt: cutoff.AddHours(-2));
            var future = InitialNegotiation(expiresAt: cutoff.AddHours(-2));
            var snapshots = new Dictionary<string, BsonDocument>();
            foreach (var negotiation in new[] { due, future })
            {
                await Repository().CreateAsync(negotiation);
                var current = negotiation.Offers[0] with
                {
                    OfferId = Guid.NewGuid().ToString(),
                    Version = 2,
                    ProposedBy = OfferRevision.ProposedByTaskMaster,
                    RatePerHour = 79.99m,
                    ExpiresAt = negotiation.Id == due.Id ? cutoff : cutoff.AddHours(1)
                };
                await collection.UpdateOneAsync(n => n.Id == negotiation.Id,
                    Builders<Negotiation>.Update.Push(n => n.Offers, current)
                        .Set(n => n.CurrentOfferVersion, current.Version)
                        .Set(n => n.CurrentOfferId, current.OfferId)
                        .Set(n => n.ExpiresAt, current.ExpiresAt)
                        .Set(n => n.Status, Negotiation.StatusCountered));
                snapshots[negotiation.Id] = await RawAsync(negotiation.Id);
            }

            var result = Assert.Single(await Repository().FindDueForExpirationAsync(cutoff));

            Assert.Equal(due.Id, result.Id);
            Assert.Equal(2, result.Offers.Count);
            Assert.Equal(due.Offers[0], result.Offers[0]);
            Assert.Equal(result.CurrentOfferId, result.Offers[1].OfferId);
            foreach (var negotiation in new[] { due, future })
            {
                var reloaded = await Repository().GetByIdAsync(negotiation.Id);
                Assert.NotNull(reloaded);
                Assert.Equal(2, reloaded.Offers.Count);
                Assert.Equal(negotiation.Offers[0], reloaded.Offers[0]);
                Assert.Equal(snapshots[negotiation.Id], await RawAsync(negotiation.Id));
            }
        }

        [MongoNegotiationFact]
        public async Task Indexes_SupportParticipantAndExpirationQueriesWithoutTtlOrUniqueness()
        {
            _ = Repository();
            _ = Repository();
            using var cursor = await _database.GetCollection<Negotiation>("Negotiation").Indexes.ListAsync();
            var indexes = await cursor.ToListAsync();

            Assert.Equal(4, indexes.Count);
            Assert.Contains(indexes, index => index["key"].AsBsonDocument.Equals(
                new BsonDocument { { "RequesterUsername", 1 }, { "CreatedAt", -1 }, { "_id", -1 } }));
            Assert.Contains(indexes, index => index["key"].AsBsonDocument.Equals(
                new BsonDocument { { "TaskMasterUsername", 1 }, { "CreatedAt", -1 }, { "_id", -1 } }));
            Assert.Contains(indexes, index => index["key"].AsBsonDocument.Equals(
                new BsonDocument { { "Status", 1 }, { "ExpiresAt", 1 }, { "_id", 1 } }));
            Assert.All(indexes, index => Assert.False(index.Contains("expireAfterSeconds")));
            Assert.All(indexes.Where(index => index["name"] != "_id_"),
                index => Assert.False(index.GetValue("unique", false).AsBoolean));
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
            string? bookingId = null, string? id = null, decimal rate = 12345678901234567890.12345678m,
            string requesterUsername = "requester", string taskMasterUsername = "taskmaster",
            string status = Negotiation.StatusOffered, DateTime? expiresAt = null, DateTime? createdAtUtc = null)
        {
            var createdAt = createdAtUtc ?? new DateTime(2026, 12, 10, 12, 30, 45, 123, DateTimeKind.Utc);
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
                ExpiresAt = expiresAt ?? createdAt.AddDays(1)
            };
            return new Negotiation
            {
                Id = id ?? ObjectId.GenerateNewId().ToString(),
                RequesterUsername = requesterUsername,
                TaskMasterId = "507f1f77bcf86cd799439011",
                TaskMasterUsername = taskMasterUsername,
                Status = status,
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
