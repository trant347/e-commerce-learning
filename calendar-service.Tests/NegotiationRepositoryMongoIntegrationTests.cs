using System.Diagnostics;
using System.Security.Claims;
using calendar_service.Contracts;
using calendar_service.Controllers;
using calendar_service.Model;
using calendar_service.Services;
using calendar_service.Services.Clients;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

    public partial class NegotiationRepositoryMongoIntegrationTests : IAsyncLifetime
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
                taskMasterUsername: "bob", createdAtUtc: createdAt, firstSentAtUtc: createdAt);
            var second = InitialNegotiation(
                id: "000000000000000000000002", requesterUsername: "alice",
                taskMasterUsername: "bob", status: Negotiation.StatusExpired, createdAtUtc: createdAt,
                firstSentAtUtc: createdAt);
            var third = InitialNegotiation(
                requesterUsername: "dave", taskMasterUsername: "bob",
                status: Negotiation.StatusCountered, createdAtUtc: createdAt.AddHours(1),
                firstSentAtUtc: createdAt.AddHours(1));
            var reversedRoles = InitialNegotiation(
                requesterUsername: "bob", taskMasterUsername: "alice",
                status: Negotiation.StatusAgreed, createdAtUtc: createdAt.AddHours(2),
                firstSentAtUtc: createdAt.AddHours(2));
            var differentCase = InitialNegotiation(requesterUsername: "Alice", taskMasterUsername: "charlie");
            var unrelated = InitialNegotiation(requesterUsername: "other", taskMasterUsername: "other");
            await _database.GetCollection<Negotiation>("Negotiation").InsertManyAsync(
                new[] { first, second, third, reversedRoles, differentCase, unrelated });

            var outgoing = await Repository().ListForRequesterAsync("alice");
            var incoming = await Repository().ListForTaskMasterAsync("bob");

            Assert.Equal(new[] { second.Id, first.Id }, outgoing.Select(n => n.Id));
            Assert.Equal(new[] { third.Id, second.Id, first.Id }, incoming.Select(n => n.Id));
            Assert.Equal(reversedRoles.Id,
                Assert.Single(await Repository().ListForRequesterAsync("bob")).Id);
            Assert.Equal(reversedRoles.Id,
                Assert.Single(await Repository().ListForTaskMasterAsync("alice")).Id);
            Assert.Equal(differentCase.Id,
                Assert.Single(await Repository().ListForRequesterAsync("Alice")).Id);
            Assert.Empty(await Repository().ListForRequesterAsync("charlie"));
            Assert.Empty(await Repository().ListForRequesterAsync("unknown"));
            Assert.Empty(await Repository().ListForTaskMasterAsync("unknown"));
        }

        [MongoNegotiationFact]
        public async Task TaskMasterInbox_RequiresExactOwnerAndSendEvidenceOnListAndDetail()
        {
            var sentAt = new DateTime(2026, 12, 10, 13, 0, 0, DateTimeKind.Utc);
            Negotiation Incoming(string status, DateTime? stamp = null, string owner = "bob") =>
                InitialNegotiation(requesterUsername: "alice", taskMasterUsername: owner,
                    status: status, firstSentAtUtc: stamp);
            var hidden = new[]
            {
                Incoming(Negotiation.StatusDraft),
                Incoming(Negotiation.StatusAwaitingRequesterApproval),
                Incoming(Negotiation.StatusDraft, sentAt),
                Incoming(Negotiation.StatusAwaitingRequesterApproval, sentAt),
                Incoming(Negotiation.StatusCancelled),
                Incoming(Negotiation.StatusExpired),
                Incoming(Negotiation.StatusCountered),
                Incoming(Negotiation.StatusOffered, sentAt, owner: "Bob")
            };
            var legacyWithNull = Incoming(Negotiation.StatusOffered).ToBsonDocument();
            legacyWithNull["FirstSentAtUtc"] = BsonNull.Value;
            var visible = new[]
            {
                Incoming(Negotiation.StatusOffered, sentAt),
                Incoming(Negotiation.StatusExpired, sentAt),
                Incoming(Negotiation.StatusCancelled, sentAt)
            };
            await _database.GetCollection<BsonDocument>("Negotiation").InsertManyAsync(
                hidden.Concat(visible).Select(offer => offer.ToBsonDocument()).Append(legacyWithNull));

            var repository = Repository();
            var inbox = await repository.ListForTaskMasterAsync("bob");
            Assert.Equal(visible.Select(offer => offer.Id).OrderDescending(StringComparer.Ordinal),
                inbox.Select(offer => offer.Id));
            foreach (var item in visible)
            {
                var detail = Assert.IsType<Negotiation>(await repository.GetForTaskMasterAsync(item.Id, "bob"));
                Assert.Equal(item.Status, detail.Status);
                Assert.Equal(sentAt, detail.FirstSentAtUtc);
                Assert.Equal(DateTimeKind.Utc, detail.FirstSentAtUtc!.Value.Kind);
                Assert.Null(await repository.GetForTaskMasterAsync(item.Id, "alice"));
                Assert.Null(await repository.GetForTaskMasterAsync(item.Id, "Bob"));
            }
            foreach (var item in hidden)
                Assert.Null(await repository.GetForTaskMasterAsync(item.Id, "bob"));
            Assert.Null(await repository.GetForTaskMasterAsync(legacyWithNull["_id"].AsObjectId.ToString(), "bob"));
            Assert.Null(await repository.GetForTaskMasterAsync(ObjectId.GenerateNewId().ToString(), "bob"));
            Assert.Empty(await repository.ListForTaskMasterAsync("alice"));
            Assert.Equal(hidden.Length + visible.Length + 1, (await repository.ListForRequesterAsync("alice")).Count);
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
        public async Task Indexes_SupportParticipantQueriesAndEnforceOnlyReceiptUniqueness()
        {
            _ = Repository();
            _ = Repository();
            using var cursor = await _database.GetCollection<Negotiation>("Negotiation").Indexes.ListAsync();
            var indexes = await cursor.ToListAsync();

            Assert.Equal(6, indexes.Count);
            Assert.Contains(indexes, index => index["key"].AsBsonDocument.Equals(
                new BsonDocument { { "RequesterUsername", 1 }, { "CreatedAt", -1 }, { "_id", -1 } }));
            Assert.Contains(indexes, index => index["key"].AsBsonDocument.Equals(
                new BsonDocument { { "TaskMasterUsername", 1 }, { "CreatedAt", -1 }, { "_id", -1 } }));
            Assert.Contains(indexes, index => index["key"].AsBsonDocument.Equals(
                new BsonDocument { { "Status", 1 }, { "ExpiresAt", 1 }, { "_id", 1 } }));
            Assert.All(indexes, index => Assert.False(index.Contains("expireAfterSeconds")));
            var receipts = Assert.Single(indexes, index => index["name"] == "action_receipt_key_unique");
            Assert.Equal(new BsonDocument("ActionReceipts.Key", 1), receipts["key"].AsBsonDocument);
            Assert.True(receipts["unique"].AsBoolean);
            Assert.True(receipts["sparse"].AsBoolean);
            var dispatch = Assert.Single(indexes, index => index["name"] == "negotiation_dispatch_due");
            Assert.Equal(new BsonDocument { { DispatchTime, 1 }, { "_id", 1 } }, dispatch["key"].AsBsonDocument);
            Assert.Equal(new BsonDocument(DispatchTime, new BsonDocument("$exists", true)), dispatch["partialFilterExpression"]);
            Assert.All(indexes.Where(index => index["name"] != "_id_" && index != receipts),
                index => Assert.False(index.GetValue("unique", false).AsBoolean));
        }

        [MongoNegotiationFact]
        public async Task ApprovedCancellation_ReplaysTheFrozenResultAndRequiresFreshMatchingAuthorization()
        {
            var repository = Repository();
            var negotiation = InitialNegotiation(status: Negotiation.StatusDraft, createdAtUtc: DateTime.UtcNow);
            await repository.CreateAsync(negotiation);
            await using var app = await CancelNegotiationMcpTests.StartAsync(repository);

            var attempts = await Task.WhenAll(Enumerable.Range(0, 3)
                .Select(_ => CancelNegotiationMcpTests.CallAsync(app, negotiation.Id, agentRunId: "cancel-run")));
            Assert.All(attempts, attempt => Assert.NotEqual(true, attempt.IsError));
            var original = attempts[0].StructuredContent!.Value;
            Assert.Equal(negotiation.Id, original.GetProperty("negotiationId").GetString());
            Assert.Equal(Negotiation.StatusCancelled, original.GetProperty("status").GetString());
            Assert.Equal(1, original.GetProperty("currentOfferVersion").GetInt32());
            Assert.All(attempts, attempt => Assert.Equal(
                original.GetRawText(), attempt.StructuredContent!.Value.GetRawText()));
            var stored = await repository.GetByIdAsync(negotiation.Id);
            Assert.Equal(Negotiation.StatusCancelled, stored!.Status);
            var receipt = Assert.Single(stored.ActionReceipts!);
            Assert.Equal(stored.UpdatedAt, receipt.Result.UpdatedAtUtc);
            Assert.Single(stored.Offers);
            var entry = AssertTransitionEvent(stored, "NEGOTIATION_CANCELLED", wasSent: false);
            Assert.Single(stored.PendingEvents!);
            Assert.Equal(entry.Envelope.EventId, receipt.EventId);
            Assert.Equal("action-1", entry.Envelope.ActionId);
            Assert.Equal("cancel-run", entry.Envelope.AgentRunId);
            Assert.Null(await repository.GetForTaskMasterAsync(negotiation.Id, negotiation.TaskMasterUsername));

            await _database.GetCollection<Negotiation>("Negotiation").UpdateOneAsync(
                n => n.Id == negotiation.Id, Builders<Negotiation>.Update.Set(n => n.UpdatedAt, stored.UpdatedAt.AddMinutes(1)));
            var beforeReplay = await RawAsync(negotiation.Id);
            var replay = await CancelNegotiationMcpTests.CallAsync(app, negotiation.Id);
            Assert.Equal(original.GetRawText(), replay.StructuredContent!.Value.GetRawText());
            var changed = await CancelNegotiationMcpTests.CallAsync(app, negotiation.Id, status: Negotiation.StatusCancelled);
            Assert.Equal("ACTION_ID_REUSED", CancelNegotiationMcpTests.ReadCode(changed));
            foreach (var invalid in new[] { "missing", "expired", "status" })
                Assert.Equal("UNAUTHORIZED", CancelNegotiationMcpTests.ReadCode(
                    await CancelNegotiationMcpTests.CallAsync(app, negotiation.Id, invalid: invalid)));
            Assert.Equal(beforeReplay, await RawAsync(negotiation.Id));
        }

        [MongoNegotiationFact]
        public async Task ApprovedCancellation_OnlyDisclosesConflictsToTheExactRequesterAndDoesNotSaveFailures()
        {
            var repository = Repository();
            var now = DateTime.UtcNow;
            var negotiation = InitialNegotiation(status: Negotiation.StatusOffered, createdAtUtc: now);
            var expired = InitialNegotiation(status: Negotiation.StatusDraft, createdAtUtc: now.AddDays(-2));
            var terminal = InitialNegotiation(status: Negotiation.StatusDeclined, createdAtUtc: now);
            await repository.CreateAsync(negotiation);
            await repository.CreateAsync(expired);
            await repository.CreateAsync(terminal);
            await using var app = await CancelNegotiationMcpTests.StartAsync(repository);

            foreach (var stale in new[]
            {
                await CancelNegotiationMcpTests.CallAsync(app, negotiation.Id, version: 2, status: negotiation.Status),
                await CancelNegotiationMcpTests.CallAsync(app, negotiation.Id)
            })
            {
                Assert.Equal("NEGOTIATION_VERSION_CONFLICT", CancelNegotiationMcpTests.ReadCode(stale));
                Assert.Equal(1, stale.StructuredContent!.Value.GetProperty("currentVersion").GetInt32());
                Assert.Equal(Negotiation.StatusOffered,
                    stale.StructuredContent.Value.GetProperty("currentStatus").GetString());
            }

            foreach (var actor in new[] { "taskmaster", "Requester", "other" })
            {
                var denied = await CancelNegotiationMcpTests.CallAsync(app, negotiation.Id, actor: actor);
                Assert.Equal("NEGOTIATION_NOT_FOUND", CancelNegotiationMcpTests.ReadCode(denied));
                Assert.False(denied.StructuredContent!.Value.TryGetProperty("currentStatus", out _));
            }

            Assert.Equal("OFFER_EXPIRED", CancelNegotiationMcpTests.ReadCode(
                await CancelNegotiationMcpTests.CallAsync(app, expired.Id)));
            Assert.Equal("INVALID_NEGOTIATION_TRANSITION", CancelNegotiationMcpTests.ReadCode(
                await CancelNegotiationMcpTests.CallAsync(app, terminal.Id, status: terminal.Status)));
            foreach (var original in new[] { negotiation, expired, terminal })
            {
                var stored = await repository.GetByIdAsync(original.Id);
                Assert.Equal(original.Status, stored!.Status);
                Assert.Null(stored.ActionReceipts);
                Assert.Null(stored.PendingEvents);
            }
        }

        [MongoNegotiationFact]
        public async Task ApprovedCancellation_ConcurrentCrossRecordReuseCommitsExactlyOneForThatActor()
        {
            var repository = Repository();
            var now = DateTime.UtcNow;
            var first = InitialNegotiation(status: Negotiation.StatusDraft, createdAtUtc: now);
            var second = InitialNegotiation(status: Negotiation.StatusDraft, createdAtUtc: now);
            var otherActor = InitialNegotiation(status: Negotiation.StatusDraft, createdAtUtc: now, requesterUsername: "other");
            foreach (var negotiation in new[] { first, second, otherActor })
                await repository.CreateAsync(negotiation);

            var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = 0;
            var synchronized = new Mock<INegotiationRepository>(MockBehavior.Strict);
            synchronized.Setup(r => r.GetRequesterNegotiationForActionAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(repository.GetRequesterNegotiationForActionAsync);
            synchronized.Setup(r => r.GetActionReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(repository.GetActionReceiptAsync);
            synchronized.Setup(r => r.TryCommitApprovedStatusAsync(It.IsAny<string>(), It.IsAny<int>(),
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<NegotiationActionReceipt>(),
                    It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(async (string actor, int version, string status, DateTime expiry,
                    NegotiationActionReceipt receipt, string actionId, string? agentRunId, CancellationToken token) =>
                {
                    if (Interlocked.Increment(ref ready) == 2)
                        bothReady.SetResult();
                    await bothReady.Task.WaitAsync(token);
                    return await repository.TryCommitApprovedStatusAsync(
                        actor, version, status, expiry, receipt, actionId, agentRunId, token);
                });
            await using var app = await CancelNegotiationMcpTests.StartAsync(synchronized.Object);

            var results = await Task.WhenAll(CancelNegotiationMcpTests.CallAsync(app, first.Id),
                CancelNegotiationMcpTests.CallAsync(app, second.Id));
            var success = Assert.Single(results, result => result.IsError != true);
            Assert.Equal("ACTION_ID_REUSED", CancelNegotiationMcpTests.ReadCode(
                Assert.Single(results, result => result.IsError == true)));
            var winnerId = success.StructuredContent!.Value.GetProperty("negotiationId").GetString();
            var winner = await repository.GetByIdAsync(winnerId!);
            var loser = await repository.GetByIdAsync(winnerId == first.Id ? second.Id : first.Id);
            Assert.Equal(Negotiation.StatusCancelled, winner!.Status);
            Assert.Equal(Assert.Single(winner.PendingEvents!).Envelope.EventId, Assert.Single(winner.ActionReceipts!).EventId);
            Assert.Equal(Negotiation.StatusDraft, loser!.Status);
            Assert.Null(loser.ActionReceipts);
            Assert.Null(loser.PendingEvents);
            Assert.NotEqual(true, (await CancelNegotiationMcpTests.CallAsync(app, otherActor.Id, actor: "other")).IsError);
        }

        [MongoNegotiationFact]
        public async Task InitialSend_AtomicallyMakesTheDraftVisibleAndReplaysWithoutChangingIt()
        {
            var repository = Repository();
            var created = DateTime.UtcNow.Date.AddDays(-1).AddHours(12);
            var original = InitialNegotiation(status: Negotiation.StatusAwaitingRequesterApproval,
                createdAtUtc: created, expiresAt: created.AddHours(1));
            await repository.CreateAsync(original);
            var slot = Assert.Single(original.Offers).SlotStart;
            var expiry = slot.AddHours(-1);
            var bookings = new Mock<IBookingService>(MockBehavior.Strict);
            var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = 0;
            bookings.Setup(b => b.GetOccupiedBookingsAsync(original.TaskMasterId, slot, slot.AddHours(3),
                    It.IsAny<CancellationToken>()))
                .Returns(async (string _, DateTime _, DateTime _, CancellationToken token) =>
                {
                    if (Interlocked.Increment(ref ready) == 2)
                        bothReady.SetResult();
                    await bothReady.Task.WaitAsync(token);
                    return new List<Booking>();
                });
            await using var app = await NegotiationOfferMcpTests.StartAsync(repository, bookings.Object);
            Assert.Empty(await repository.ListForTaskMasterAsync(original.TaskMasterUsername));
            Assert.Null(await repository.GetForTaskMasterAsync(original.Id, original.TaskMasterUsername));
            Assert.False((await RawAsync(original.Id)).Contains("PendingEvents"));
            var responses = await Task.WhenAll(Call(), Call());
            var result = responses[0].StructuredContent!.Value;
            Assert.All(responses, response =>
            {
                Assert.NotEqual(true, response.IsError);
                Assert.Equal(result.GetRawText(), response.StructuredContent!.Value.GetRawText());
            });
            Assert.Equal(Negotiation.StatusOffered, result.GetProperty("status").GetString());
            Assert.Equal(1, result.GetProperty("currentOfferVersion").GetInt32());
            var inbox = Assert.Single(await repository.ListForTaskMasterAsync(original.TaskMasterUsername));
            Assert.Equal(original.Id, inbox.Id);
            var sent = Assert.IsType<Negotiation>(await repository.GetForTaskMasterAsync(original.Id, original.TaskMasterUsername));
            Assert.Equal(sent.UpdatedAt, sent.FirstSentAtUtc);
            Assert.Equal(expiry, sent.ExpiresAt);
            Assert.Equal(original.CurrentOfferId, sent.CurrentOfferId);
            Assert.Equal(Assert.Single(original.Offers), Assert.Single(sent.Offers));
            Assert.Null(sent.BookingId);
            var receipt = Assert.Single(sent.ActionReceipts!);
            Assert.Equal(sent.UpdatedAt, receipt.Result.UpdatedAtUtc);
            var entry = AssertOfferedEvent(original, sent, expiry);
            Assert.Equal("action-1", entry.Envelope.ActionId);
            Assert.Equal("agent-run-1", entry.Envelope.AgentRunId);
            Assert.Equal(entry.Envelope.EventId, receipt.EventId);
            Assert.Equal(entry.Envelope.EventId, (await repository.GetActionReceiptAsync(receipt.Key, default))!.EventId);

            var before = await RawAsync(original.Id);
            var replay = await Call(alter: args =>
                args["expiresAtUtc"] = new DateTimeOffset(expiry).ToOffset(TimeSpan.FromHours(-5)),
                agentRunId: "retry-run");
            Assert.NotEqual(true, replay.IsError);
            Assert.Equal(result.GetRawText(), replay.StructuredContent!.Value.GetRawText());
            Assert.Equal("ACTION_ID_REUSED", CancelNegotiationMcpTests.ReadCode(await Call(expiry.AddMinutes(1))));
            Assert.Equal("UNAUTHORIZED", CancelNegotiationMcpTests.ReadCode(await Call(invalid: "expired-proof")));
            Assert.Equal(before, await RawAsync(original.Id));
            bookings.Verify(b => b.GetOccupiedBookingsAsync(original.TaskMasterId, slot, slot.AddHours(3),
                It.IsAny<CancellationToken>()), Times.Exactly(2));

            Task<ModelContextProtocol.Protocol.CallToolResult> Call(DateTime? newExpiry = null, string? invalid = null,
                Action<Dictionary<string, object?>>? alter = null, string agentRunId = "agent-run-1") =>
                NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Start, original.Id,
                    version: 1, status: original.Status, invalid: invalid, alter: alter, sendExpiry: newExpiry ?? expiry,
                    agentRunId: agentRunId);
        }

        [MongoNegotiationFact]
        public async Task InitialSend_RejectsWrongOwnerStaleStateInvalidExpiryAndOccupiedSlot()
        {
            var repository = Repository();
            var original = InitialNegotiation(status: Negotiation.StatusAwaitingRequesterApproval,
                createdAtUtc: DateTime.UtcNow.Date);
            await repository.CreateAsync(original);
            var draft = InitialNegotiation(status: Negotiation.StatusDraft, createdAtUtc: DateTime.UtcNow.Date);
            await repository.CreateAsync(draft);
            var originalBefore = await RawAsync(original.Id);
            var draftBefore = await RawAsync(draft.Id);
            Assert.False(originalBefore.Contains("PendingEvents"));
            Assert.False(draftBefore.Contains("PendingEvents"));
            var slot = Assert.Single(original.Offers).SlotStart;
            var bookings = new Mock<IBookingService>(MockBehavior.Strict);
            bookings.Setup(b => b.GetOccupiedBookingsAsync(original.TaskMasterId, slot, slot.AddHours(3),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking> { new() });
            await using var app = await NegotiationOfferMcpTests.StartAsync(repository, bookings.Object);

            foreach (var actor in new[] { original.TaskMasterUsername, "other", "Requester" })
                Assert.Equal("NEGOTIATION_NOT_FOUND", CancelNegotiationMcpTests.ReadCode(await Call(actor: actor)));
            foreach (var stale in new[] { await Call(version: 2), await Call(status: Negotiation.StatusDraft) })
            {
                Assert.Equal("NEGOTIATION_VERSION_CONFLICT", CancelNegotiationMcpTests.ReadCode(stale));
                Assert.Equal(1, stale.StructuredContent!.Value.GetProperty("currentVersion").GetInt32());
                Assert.Equal(original.Status, stale.StructuredContent.Value.GetProperty("currentStatus").GetString());
            }
            Assert.Equal("INVALID_NEGOTIATION_TRANSITION", CancelNegotiationMcpTests.ReadCode(
                await Call(id: draft.Id, status: draft.Status)));
            foreach (var invalidExpiry in new[] { slot.AddMinutes(1), DateTime.UtcNow.Date.AddDays(-1) })
                Assert.Equal("INVALID_CALENDAR_ARGUMENTS", CancelNegotiationMcpTests.ReadCode(
                    await Call(expiry: invalidExpiry)));
            Assert.Equal("SLOT_UNAVAILABLE", CancelNegotiationMcpTests.ReadCode(await Call()));
            Assert.Empty(await repository.ListForTaskMasterAsync(original.TaskMasterUsername));
            Assert.Equal(originalBefore, await RawAsync(original.Id));
            Assert.Equal(draftBefore, await RawAsync(draft.Id));
            bookings.Verify(b => b.GetOccupiedBookingsAsync(original.TaskMasterId, slot, slot.AddHours(3),
                It.IsAny<CancellationToken>()), Times.Once);

            Task<ModelContextProtocol.Protocol.CallToolResult> Call(string actor = "requester", int version = 1,
                string? status = null, string? id = null, DateTime? expiry = null) =>
                NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Start, id ?? original.Id,
                    actor: actor, version: version, status: status ?? original.Status, sendExpiry: expiry ?? slot.AddHours(-1));
        }

        [MongoNegotiationFact]
        public async Task OfferActions_CommitAndReplayOnlyTheOriginalAuthorizedResult()
        {
            var repository = Repository();
            var bookings = new Mock<IBookingService>(MockBehavior.Strict);
            bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking>());
            await using var app = await NegotiationOfferMcpTests.StartAsync(repository, bookings.Object);
            var terms = NegotiationOfferMcpTests.ProposedTerms();
            foreach (var (operation, authorization, status, eventType) in new[]
            {
                (NegotiationOfferMcpTests.Revise, "policy_authorized", Negotiation.StatusOffered, "NEGOTIATION_OFFERED"),
                (NegotiationOfferMcpTests.Accept, "approved", Negotiation.StatusAgreed, "NEGOTIATION_AGREED"),
                (NegotiationOfferMcpTests.Decline, "pre_authorized", Negotiation.StatusDeclined, "NEGOTIATION_DECLINED"),
                (NegotiationOfferMcpTests.Decline, "approved", Negotiation.StatusDeclined, "NEGOTIATION_DECLINED")
            })
            {
                var original = await CreateAtVersionAsync(2, DateTime.UtcNow);
                var actionId = $"action-{original.Id}";
                var revise = operation == NegotiationOfferMcpTests.Revise;
                var attempts = revise
                    ? await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Call()))
                    : new[] { await Call() };
                var result = attempts[0];
                Assert.All(attempts, attempt =>
                {
                    Assert.NotEqual(true, attempt.IsError);
                    Assert.Equal(result.StructuredContent!.Value.GetRawText(), attempt.StructuredContent!.Value.GetRawText());
                });
                Assert.Equal(status, result.StructuredContent!.Value.GetProperty("status").GetString());
                Assert.Equal(revise ? 3 : 2, result.StructuredContent.Value.GetProperty("currentOfferVersion").GetInt32());
                var stored = Assert.IsType<Negotiation>(await repository.GetByIdAsync(original.Id));
                Assert.Equal(status, stored.Status);
                Assert.Equal(original.Offers, stored.Offers.Take(2));
                Assert.Equal(original.FirstSentAtUtc, stored.FirstSentAtUtc);
                Assert.Null(stored.BookingId);
                var receipt = Assert.Single(stored.ActionReceipts!);
                Assert.Equal(stored.Status, receipt.Result.Status);
                Assert.Equal(stored.UpdatedAt, receipt.Result.UpdatedAtUtc);
                var entry = AssertTransitionEvent(stored, eventType, wasSent: false);
                Assert.Equal(original.PendingEvents!.Count + 1, stored.PendingEvents!.Count);
                Assert.Equal(entry.Envelope.EventId, receipt.EventId);
                Assert.Equal(actionId, entry.Envelope.ActionId);
                Assert.Equal("offer-run", entry.Envelope.AgentRunId);
                if (revise)
                {
                    var appended = stored.Offers[2];
                    Assert.Equal(appended.OfferId, stored.CurrentOfferId);
                    Assert.Equal(OfferRevision.ProposedByRequester, appended.ProposedBy);
                    Assert.Equal(terms.RatePerHour, appended.RatePerHour);
                    Assert.Equal(terms.SlotStartUtc, appended.SlotStart);
                    Assert.Equal(terms.ExpiresAtUtc, stored.ExpiresAt);
                    Assert.Equal(terms.Message, appended.Message);
                }
                else
                {
                    Assert.Equal(2, stored.Offers.Count);
                    Assert.Equal(original.CurrentOfferId, stored.CurrentOfferId);
                    Assert.Equal(original.ExpiresAt, stored.ExpiresAt);
                }

                var beforeReplay = await RawAsync(original.Id);
                Action<Dictionary<string, object?>>? equivalent = revise ? args =>
                {
                    args["slotStartUtc"] = new DateTimeOffset(terms.SlotStartUtc).ToOffset(TimeSpan.FromHours(-5));
                    args["ratePerHour"] = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("425e-1");
                    args["message"] = "  " + terms.Message + "  ";
                } : null;
                var replay = await Call(equivalent);
                Assert.NotEqual(true, replay.IsError);
                Assert.Equal(result.StructuredContent.Value.GetRawText(), replay.StructuredContent!.Value.GetRawText());
                Assert.Equal("UNAUTHORIZED", CancelNegotiationMcpTests.ReadCode(
                    await NegotiationOfferMcpTests.CallAsync(app, operation, original.Id, actionId: actionId,
                        invalid: "expired-proof")));
                Assert.Equal("ACTION_ID_REUSED", CancelNegotiationMcpTests.ReadCode(
                    await CancelNegotiationMcpTests.CallAsync(app, original.Id, actionId: actionId,
                        version: original.CurrentOfferVersion, status: original.Status)));
                if (revise)
                {
                    Assert.Equal("ACTION_ID_REUSED", CancelNegotiationMcpTests.ReadCode(
                        await NegotiationOfferMcpTests.CallAsync(app, operation, original.Id, actionId: actionId,
                            authorization: "approved", terms: terms with { RatePerHour = terms.RatePerHour + 1 })));
                }
                Assert.Equal(beforeReplay, await RawAsync(original.Id));

                Task<ModelContextProtocol.Protocol.CallToolResult> Call(Action<Dictionary<string, object?>>? alter = null) =>
                    NegotiationOfferMcpTests.CallAsync(app, operation, original.Id, actionId: actionId,
                        authorization: authorization, terms: terms, alter: alter, agentRunId: "offer-run");
            }
            bookings.Verify(b => b.GetOccupiedBookingsAsync(It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.AtLeast(2));
        }

        [MongoNegotiationFact]
        public async Task OfferActions_CompetingAcceptanceAndRevisionCommitOnlyOneStateAndReceipt()
        {
            var repository = Repository();
            var original = await CreateAtVersionAsync(2, DateTime.UtcNow);
            var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = 0;
            var bookings = new Mock<IBookingService>(MockBehavior.Strict);
            bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, DateTime _, DateTime _, CancellationToken token) =>
                {
                    if (Interlocked.Increment(ref ready) == 2)
                        bothReady.SetResult();
                    await bothReady.Task.WaitAsync(token);
                    return new List<Booking>();
                });
            await using var app = await NegotiationOfferMcpTests.StartAsync(repository, bookings.Object);
            var attempts = await Task.WhenAll(
                NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Revise, original.Id, actionId: "revise"),
                NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Accept, original.Id, actionId: "accept"));
            var success = Assert.Single(attempts, result => result.IsError != true);
            var conflict = Assert.Single(attempts, result => result.IsError == true);
            Assert.Equal("NEGOTIATION_VERSION_CONFLICT", CancelNegotiationMcpTests.ReadCode(conflict));

            var stored = Assert.IsType<Negotiation>(await repository.GetByIdAsync(original.Id));
            Assert.Equal(stored.Status, success.StructuredContent!.Value.GetProperty("status").GetString());
            Assert.Equal(stored.Status, conflict.StructuredContent!.Value.GetProperty("currentStatus").GetString());
            Assert.Equal(stored.CurrentOfferVersion, conflict.StructuredContent.Value.GetProperty("currentVersion").GetInt32());
            Assert.Equal(stored.Status == Negotiation.StatusOffered ? 3 : 2, stored.Offers.Count);
            Assert.Equal(stored.Status == Negotiation.StatusOffered ? "requester:revise" : "requester:accept",
                Assert.Single(stored.ActionReceipts!).Key);
            Assert.Equal(original.PendingEvents!.Count + 1, stored.PendingEvents!.Count);
            var entry = AssertTransitionEvent(stored,
                stored.Status == Negotiation.StatusOffered ? "NEGOTIATION_OFFERED" : "NEGOTIATION_AGREED", wasSent: false);
            Assert.Equal(entry.Envelope.EventId, Assert.Single(stored.ActionReceipts!).EventId);
        }

        [MongoNegotiationFact]
        public async Task OfferActions_RejectStaleStateAndUnavailableSlotsWithoutRecordingReceipts()
        {
            var repository = Repository();
            var now = DateTime.UtcNow;
            var countered = await CreateAtVersionAsync(2, now);
            var capped = await CreateAtVersionAsync(6, now);
            var expired = await CreateAtVersionAsync(2, now.AddDays(-2));
            var before = new Dictionary<string, BsonDocument>();
            foreach (var original in new[] { countered, capped, expired })
                before.Add(original.Id, await RawAsync(original.Id));
            var bookings = new Mock<IBookingService>(MockBehavior.Strict);
            bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking> { new() });
            await using var app = await NegotiationOfferMcpTests.StartAsync(repository, bookings.Object);

            foreach (var actor in new[] { "taskmaster", "Requester", "other" })
            {
                var denied = await NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Accept,
                    countered.Id, actor: actor, version: 1);
                Assert.Equal("NEGOTIATION_NOT_FOUND", CancelNegotiationMcpTests.ReadCode(denied));
                Assert.False(denied.StructuredContent!.Value.TryGetProperty("currentStatus", out _));
            }
            foreach (var (version, status) in new[] { (1, countered.Status), (2, Negotiation.StatusOffered) })
            {
                var stale = await NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Accept,
                    countered.Id, version: version, status: status);
                Assert.Equal("NEGOTIATION_VERSION_CONFLICT", CancelNegotiationMcpTests.ReadCode(stale));
                Assert.Equal(2, stale.StructuredContent!.Value.GetProperty("currentVersion").GetInt32());
                Assert.Equal(Negotiation.StatusCountered, stale.StructuredContent.Value.GetProperty("currentStatus").GetString());
            }
            foreach (var operation in new[] { NegotiationOfferMcpTests.Accept, NegotiationOfferMcpTests.Revise })
                Assert.Equal("SLOT_UNAVAILABLE", CancelNegotiationMcpTests.ReadCode(
                    await NegotiationOfferMcpTests.CallAsync(app, operation, countered.Id)));
            Assert.Equal("OFFER_LIMIT_REACHED", CancelNegotiationMcpTests.ReadCode(
                await NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Revise, capped.Id, version: 6)));
            Assert.Equal("OFFER_EXPIRED", CancelNegotiationMcpTests.ReadCode(
                await NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Decline, expired.Id)));
            foreach (var original in new[] { countered, capped, expired })
                Assert.Equal(before[original.Id], await RawAsync(original.Id));

            var declined = await NegotiationOfferMcpTests.CallAsync(app, NegotiationOfferMcpTests.Decline, capped.Id, version: 6);
            Assert.NotEqual(true, declined.IsError);
            bookings.Verify(b => b.GetOccupiedBookingsAsync(It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [MongoNegotiationFact]
        public async Task TryAppendOffer_PreservesHistoryThroughSixRevisionsAndRejectsSeventh()
        {
            var repository = Repository();
            var current = await CreateAtVersionAsync(1);
            for (var version = 2; version <= 6; version++)
            {
                var before = await RawAsync(current.Id);
                var offer = NextOffer(current);
                var status = offer.ProposedBy == OfferRevision.ProposedByTaskMaster
                    ? Negotiation.StatusCountered : Negotiation.StatusOffered;
                var startedAt = DateTime.UtcNow;

                var updated = await repository.TryAppendOfferAsync(
                    current.Id, current.CurrentOfferVersion, current.Status, offer, status);

                Assert.NotNull(updated);
                Assert.Equal(version, updated.CurrentOfferVersion);
                Assert.Equal(offer.OfferId, updated.CurrentOfferId);
                Assert.Equal(status, updated.Status);
                Assert.Equal(offer.ExpiresAt, updated.ExpiresAt);
                Assert.Equal(version, updated.Offers.Count);
                Assert.Equal(offer, updated.Offers[^1]);
                Assert.InRange(updated.UpdatedAt, startedAt.AddMilliseconds(-1), DateTime.UtcNow);

                var expected = before.DeepClone().AsBsonDocument;
                expected["Offers"].AsBsonArray.Add(offer.ToBsonDocument());
                expected["CurrentOfferId"] = offer.OfferId;
                expected["CurrentOfferVersion"] = version;
                expected["Status"] = status;
                expected["ExpiresAt"] = new BsonDateTime(offer.ExpiresAt);
                expected["UpdatedAt"] = new BsonDateTime(updated.UpdatedAt);
                var entry = AssertTransitionEvent(updated,
                    status == Negotiation.StatusCountered ? "NEGOTIATION_COUNTERED" : "NEGOTIATION_OFFERED",
                    wasSent: false);
                ExpectAppendedEvent(expected, updated, entry);
                Assert.Equal(expected, await RawAsync(current.Id));
                current = updated;
            }

            var atCap = await RawAsync(current.Id);
            Assert.Null(await repository.TryAppendOfferAsync(
                current.Id, 6, current.Status, NextOffer(current), Negotiation.StatusOffered));
            Assert.Equal(atCap, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task TryAppendOffer_CompetingRepositoriesOnlyOneWinsIncludingAtSixthRevision()
        {
            foreach (var initialVersion in new[] { 1, 5 })
            {
                var original = await CreateAtVersionAsync(initialVersion);
                var firstRepository = Repository();
                var secondRepository = Repository();
                var firstOffer = NextOffer(original);
                var secondOffer = firstOffer with
                {
                    OfferId = Guid.NewGuid().ToString(),
                    RatePerHour = firstOffer.RatePerHour + 1m,
                    Message = "Competing offer"
                };
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<Negotiation?> AppendAfterStartAsync(
                    NegotiationRepository repository, OfferRevision offer)
                {
                    await start.Task;
                    return await repository.TryAppendOfferAsync(
                        original.Id, original.CurrentOfferVersion, original.Status,
                        offer, Negotiation.StatusCountered);
                }

                var first = AppendAfterStartAsync(firstRepository, firstOffer);
                var second = AppendAfterStartAsync(secondRepository, secondOffer);
                start.SetResult();
                var results = await Task.WhenAll(first, second);

                var winner = Assert.IsType<Negotiation>(Assert.Single(results.Where(result => result is not null)));
                Assert.Single(results.Where(result => result is null));
                var stored = await secondRepository.GetByIdAsync(original.Id);
                Assert.NotNull(stored);
                Assert.Equal(initialVersion + 1, stored.CurrentOfferVersion);
                Assert.Equal(initialVersion + 1, stored.Offers.Count);
                Assert.Contains(stored.CurrentOfferId, new[] { firstOffer.OfferId, secondOffer.OfferId });
                Assert.Equal(original.Offers.ToArray(), stored.Offers.Take(initialVersion).ToArray());
                Assert.Equal((original.PendingEvents?.Count ?? 0) + 1, stored.PendingEvents!.Count);
                AssertTransitionEvent(stored, "NEGOTIATION_COUNTERED", wasSent: false);
                Assert.Equal(winner.ToBsonDocument(), stored.ToBsonDocument());
            }
        }

        [MongoNegotiationFact]
        public async Task CounterOffer_CompetingServiceInstancesOnlyOneAppendsAndLoserSeesLatestState()
        {
            var original = InitialNegotiation();
            await Repository().CreateAsync(original);
            var slot = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<object> CounterAfterStartAsync(decimal rate)
            {
                var bookings = new Mock<IBookingService>();
                bookings.Setup(b => b.GetOccupiedBookingsAsync(
                        It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new List<Booking>());
                var service = new NegotiationService(
                    Repository(), Mock.Of<ITaskMasterApiClient>(), bookings.Object,
                    new FixedClock(original.CreatedAt.AddHours(1)));
                await start.Task;
                try
                {
                    return await service.CounterOfferAsync(
                        original.Id, original.TaskMasterUsername, 1, Negotiation.StatusOffered,
                        new ProposeOfferRequest(slot, 2, rate, "USD", slot.AddDays(-1)));
                }
                catch (NegotiationDomainException ex)
                {
                    return ex;
                }
            }

            var first = CounterAfterStartAsync(50m);
            var second = CounterAfterStartAsync(60m);
            start.SetResult();
            var results = await Task.WhenAll(first, second);

            var winner = Assert.Single(results.OfType<Negotiation>());
            var loser = Assert.Single(results.OfType<NegotiationDomainException>());
            Assert.Equal(NegotiationError.StaleWrite, loser.Error);
            Assert.Equal((2, Negotiation.StatusCountered), (loser.CurrentVersion, loser.CurrentStatus));

            var stored = await Repository().GetByIdAsync(original.Id);
            Assert.NotNull(stored);
            Assert.Equal(winner.ToBsonDocument(), stored.ToBsonDocument());
            Assert.Equal(2, stored.Offers.Count);
            Assert.Equal(original.Offers[0], stored.Offers[0]);
            Assert.Equal(OfferRevision.ProposedByTaskMaster, stored.Offers[1].ProposedBy);
        }

        [MongoNegotiationFact]
        public async Task TryAppendOffer_StaleStateOrRepeatedOfferIdLeavesDocumentUnchanged()
        {
            var current = await CreateAtVersionAsync(2);
            var before = await RawAsync(current.Id);
            var offer = NextOffer(current);
            var repository = Repository();

            Assert.Null(await repository.TryAppendOfferAsync(
                current.Id, 1, current.Status, offer with { Version = 2 }, Negotiation.StatusOffered));
            Assert.Null(await repository.TryAppendOfferAsync(
                current.Id, 2, Negotiation.StatusOffered, offer, Negotiation.StatusOffered));
            Assert.Null(await repository.TryAppendOfferAsync(
                current.Id, 2, current.Status,
                offer with { OfferId = current.Offers[0].OfferId }, Negotiation.StatusOffered));
            Assert.Null(await repository.TryAppendOfferAsync(
                ObjectId.GenerateNewId().ToString(), 2, current.Status, offer, Negotiation.StatusOffered));
            Assert.Null(await repository.TryAppendOfferAsync(
                "not-an-object-id", 2, current.Status, offer, Negotiation.StatusOffered));

            Assert.Equal(before, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task TryAppendOffer_InvalidRevisionSequencesLeaveDocumentUnchanged()
        {
            var current = await CreateAtVersionAsync(1);
            var before = await RawAsync(current.Id);
            var offer = NextOffer(current);
            var repository = Repository();
            foreach (var invalidVersion in new[] { 0, 1, 3, int.MinValue })
            {
                await Assert.ThrowsAsync<ArgumentException>(() => repository.TryAppendOfferAsync(
                    current.Id, 1, current.Status,
                    offer with { Version = invalidVersion }, Negotiation.StatusCountered));
            }
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.TryAppendOfferAsync(
                current.Id, 0, current.Status, offer, Negotiation.StatusCountered));
            await Assert.ThrowsAsync<ArgumentException>(() => repository.TryAppendOfferAsync(
                current.Id, int.MaxValue, current.Status,
                offer with { Version = int.MinValue }, Negotiation.StatusCountered));
            await Assert.ThrowsAsync<ArgumentException>(() => repository.TryAppendOfferAsync(
                current.Id, 1, current.Status, offer with { OfferId = "" }, Negotiation.StatusCountered));

            Assert.Equal(before, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task TryAppendOffer_InconsistentHistoryCannotBypassCapOrSkipRevisions()
        {
            foreach (var (offerCount, expectedVersion) in new[] { (6, 5), (1, 2) })
            {
                var current = await CreateAtVersionAsync(offerCount);
                await _database.GetCollection<Negotiation>("Negotiation").UpdateOneAsync(
                    n => n.Id == current.Id,
                    Builders<Negotiation>.Update.Set(n => n.CurrentOfferVersion, expectedVersion));
                var before = await RawAsync(current.Id);
                var offer = NextOffer(current) with { Version = expectedVersion + 1 };

                Assert.Null(await Repository().TryAppendOfferAsync(
                    current.Id, expectedVersion, current.Status, offer, Negotiation.StatusCountered));

                Assert.Equal(before, await RawAsync(current.Id));
            }
        }

        [MongoNegotiationFact]
        public async Task TryUpdateStatus_ChangesStatusAndTimestampAndAppendsEventIncludingAtOfferSix()
        {
            foreach (var version in new[] { 1, 6 })
            {
                var current = await CreateAtVersionAsync(version);
                var before = await RawAsync(current.Id);
                var startedAt = DateTime.UtcNow;

                var updated = await Repository().TryUpdateStatusAsync(
                    current.Id, version, current.Status, Negotiation.StatusAgreed);

                Assert.NotNull(updated);
                Assert.Equal(Negotiation.StatusAgreed, updated.Status);
                Assert.Equal(version, updated.CurrentOfferVersion);
                Assert.Equal(current.CurrentOfferId, updated.CurrentOfferId);
                Assert.Equal(current.Offers.ToArray(), updated.Offers.ToArray());
                Assert.InRange(updated.UpdatedAt, startedAt.AddMilliseconds(-1), DateTime.UtcNow);
                var expected = before.DeepClone().AsBsonDocument;
                expected["Status"] = Negotiation.StatusAgreed;
                expected["UpdatedAt"] = new BsonDateTime(updated.UpdatedAt);
                ExpectAppendedEvent(expected, updated, AssertTransitionEvent(updated, "NEGOTIATION_AGREED", wasSent: false));
                Assert.Equal(expected, await RawAsync(current.Id));
            }
        }

        [MongoNegotiationFact]
        public async Task TryUpdateStatus_CompetingRepositoriesOnlyOneWinsIncludingAtOfferSix()
        {
            foreach (var version in new[] { 1, 6 })
            {
                var current = await CreateAtVersionAsync(version);
                var before = await RawAsync(current.Id);
                var firstRepository = Repository();
                var secondRepository = Repository();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<Negotiation?> UpdateAfterStartAsync(
                    NegotiationRepository repository, string newStatus)
                {
                    await start.Task;
                    return await repository.TryUpdateStatusAsync(
                        current.Id, version, current.Status, newStatus);
                }

                var first = UpdateAfterStartAsync(firstRepository, Negotiation.StatusAgreed);
                var second = UpdateAfterStartAsync(secondRepository, Negotiation.StatusDeclined);
                start.SetResult();
                var results = await Task.WhenAll(first, second);

                var winner = Assert.IsType<Negotiation>(Assert.Single(results.Where(result => result is not null)));
                Assert.Single(results.Where(result => result is null));
                Assert.Contains(winner.Status, new[] { Negotiation.StatusAgreed, Negotiation.StatusDeclined });
                Assert.Equal(version, winner.CurrentOfferVersion);
                Assert.Equal(current.Offers.ToArray(), winner.Offers.ToArray());
                var expected = before.DeepClone().AsBsonDocument;
                expected["Status"] = winner.Status;
                expected["UpdatedAt"] = new BsonDateTime(winner.UpdatedAt);
                ExpectAppendedEvent(expected, winner, AssertTransitionEvent(winner,
                    winner.Status == Negotiation.StatusAgreed ? "NEGOTIATION_AGREED" : "NEGOTIATION_DECLINED",
                    wasSent: false));
                Assert.Equal(expected, await RawAsync(current.Id));
            }
        }

        [MongoNegotiationFact]
        public async Task TryUpdateStatus_StaleStateOrMissingIdLeavesDocumentUnchanged()
        {
            var current = await CreateAtVersionAsync(2);
            var before = await RawAsync(current.Id);
            var repository = Repository();

            Assert.Null(await repository.TryUpdateStatusAsync(
                current.Id, 1, current.Status, Negotiation.StatusAgreed));
            Assert.Null(await repository.TryUpdateStatusAsync(
                current.Id, 2, Negotiation.StatusOffered, Negotiation.StatusAgreed));
            Assert.Null(await repository.TryUpdateStatusAsync(
                ObjectId.GenerateNewId().ToString(), 2, current.Status, Negotiation.StatusAgreed));
            Assert.Null(await repository.TryUpdateStatusAsync(
                "not-an-object-id", 2, current.Status, Negotiation.StatusAgreed));
            Assert.Equal(before, await RawAsync(current.Id));

            Assert.NotNull(await repository.TryUpdateStatusAsync(
                current.Id, 2, current.Status, Negotiation.StatusAgreed));
            var after = await RawAsync(current.Id);
            Assert.Null(await Repository().TryUpdateStatusAsync(
                current.Id, 2, current.Status, Negotiation.StatusAgreed));
            Assert.Equal(after, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task TryUpdateStatus_InvalidVersionOrNoOpLeavesDocumentUnchanged()
        {
            var current = await CreateAtVersionAsync(1);
            var before = await RawAsync(current.Id);
            var repository = Repository();

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.TryUpdateStatusAsync(
                current.Id, 0, current.Status, Negotiation.StatusAgreed));
            await Assert.ThrowsAsync<ArgumentException>(() => repository.TryUpdateStatusAsync(
                current.Id, 1, current.Status, current.Status));

            Assert.Equal(before, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task TryUpdateStatus_RacingOfferAppendOnlyOneStateChangeWins()
        {
            var current = await CreateAtVersionAsync(1);
            var offer = NextOffer(current);
            var statusRepository = Repository();
            var offerRepository = Repository();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<Negotiation?> UpdateAfterStartAsync()
            {
                await start.Task;
                return await statusRepository.TryUpdateStatusAsync(
                    current.Id, 1, current.Status, Negotiation.StatusAgreed);
            }
            async Task<Negotiation?> AppendAfterStartAsync()
            {
                await start.Task;
                return await offerRepository.TryAppendOfferAsync(
                    current.Id, 1, current.Status, offer, Negotiation.StatusCountered);
            }

            var statusUpdate = UpdateAfterStartAsync();
            var offerAppend = AppendAfterStartAsync();
            start.SetResult();
            var results = await Task.WhenAll(statusUpdate, offerAppend);

            var winner = Assert.IsType<Negotiation>(Assert.Single(results.Where(result => result is not null)));
            Assert.Single(results.Where(result => result is null));
            Assert.Equal(current.Offers[0], winner.Offers[0]);
            if (winner.Status == Negotiation.StatusAgreed)
            {
                Assert.Equal(1, winner.CurrentOfferVersion);
                Assert.Single(winner.Offers);
                Assert.Equal(current.CurrentOfferId, winner.CurrentOfferId);
            }
            else
            {
                Assert.Equal(Negotiation.StatusCountered, winner.Status);
                Assert.Equal(2, winner.CurrentOfferVersion);
                Assert.Equal(2, winner.Offers.Count);
                Assert.Equal(offer, winner.Offers[1]);
                Assert.Equal(offer.OfferId, winner.CurrentOfferId);
            }
            Assert.Single(winner.PendingEvents!);
            var stored = Assert.IsType<Negotiation>(await Repository().GetByIdAsync(current.Id));
            Assert.Equal(winner.ToBsonDocument(), stored.ToBsonDocument());
        }

        [MongoNegotiationFact]
        public async Task InitialSend_AtomicallyRecordsFirstSendWithoutChangingHistory()
        {
            var current = InitialNegotiation(status: Negotiation.StatusAwaitingRequesterApproval);
            await Repository().CreateAsync(current);
            var before = await RawAsync(current.Id);
            Assert.False(before.Contains("PendingEvents"));
            var fresh = current.ExpiresAt.AddHours(5);
            var repository = Repository();

            Assert.Null(await repository.TryMarkSentAsync(current.Id, 1, Negotiation.StatusDraft, fresh));
            Assert.Null(await repository.TryMarkSentAsync(current.Id, 2, current.Status, fresh));
            await Assert.ThrowsAsync<ArgumentException>(() => repository.TryMarkSentAsync(
                current.Id, 1, current.Status, DateTime.SpecifyKind(fresh, DateTimeKind.Unspecified)));
            Assert.Equal(before, await RawAsync(current.Id));

            using var activity = new Activity("first-offer-test").SetIdFormat(ActivityIdFormat.W3C).Start();
            var updated = await repository.TryMarkSentAsync(current.Id, 1, current.Status, fresh);

            Assert.NotNull(updated);
            var entry = AssertOfferedEvent(current, updated, fresh);
            Assert.Equal(activity.Id, entry.TraceParent);
            Assert.Null(entry.Envelope.AgentRunId);
            Assert.Null(entry.Envelope.ActionId);
            var expected = before.DeepClone().AsBsonDocument;
            expected["Status"] = Negotiation.StatusOffered;
            expected["ExpiresAt"] = new BsonDateTime(fresh);
            expected["UpdatedAt"] = new BsonDateTime(updated.UpdatedAt);
            expected["FirstSentAtUtc"] = expected["UpdatedAt"];
            ExpectAppendedEvent(expected, updated, entry);
            Assert.Equal(expected, await RawAsync(current.Id));
            Assert.Equal(current.Offers[0], Assert.Single(updated.Offers));
            Assert.Null(await Repository().TryMarkSentAsync(current.Id, 1, current.Status, fresh));
            Assert.Equal(expected, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task InitialSend_PreservesEvidenceAfterCounterReviseAndCancel()
        {
            var initial = InitialNegotiation(status: Negotiation.StatusDraft);
            var repository = Repository();
            await repository.CreateAsync(initial);
            var service = ServiceAt(initial.CreatedAt.AddHours(1));
            var approved = await service.RequestApprovalAsync(initial.Id, initial.RequesterUsername, 1, initial.Status);
            Assert.Null(approved.FirstSentAtUtc);
            Assert.False((await RawAsync(initial.Id)).Contains("PendingEvents"));
            Assert.Empty(await repository.ListForTaskMasterAsync(initial.TaskMasterUsername));

            var slot = initial.Offers[0].SlotStart;
            var sent = await service.SendOfferAsync(initial.Id, initial.RequesterUsername, 1, approved.Status, slot.AddHours(-1));
            Assert.NotNull(sent.FirstSentAtUtc);
            var counter = await service.CounterOfferAsync(initial.Id, initial.TaskMasterUsername, 1, sent.Status,
                new ProposeOfferRequest(slot.Date.AddHours(13), 2, 55m, "USD", slot.AddHours(-2)));
            var revised = await service.ReviseOfferAsync(initial.Id, initial.RequesterUsername, 2, counter.Status,
                new ProposeOfferRequest(slot.Date.AddHours(13), 2, 50m, "USD", slot.AddHours(-2)));
            var cancelled = await service.CancelAsync(initial.Id, initial.RequesterUsername, 3, revised.Status);

            var closed = Assert.Single(await repository.ListForTaskMasterAsync(initial.TaskMasterUsername));
            Assert.Equal(Negotiation.StatusCancelled, closed.Status);
            Assert.Equal(sent.FirstSentAtUtc, closed.FirstSentAtUtc);
            Assert.Equal(Assert.Single(sent.PendingEvents!), closed.PendingEvents![0]);
            Assert.Equal(new[] { "NEGOTIATION_OFFERED", "NEGOTIATION_COUNTERED", "NEGOTIATION_OFFERED", "NEGOTIATION_CANCELLED" },
                closed.PendingEvents!.Select(entry => entry.Envelope.EventType));
            Assert.Equal(4, closed.PendingEvents!.Select(entry => entry.Envelope.EventId).Distinct().Count());
            AssertTransitionEvent(counter, "NEGOTIATION_COUNTERED", wasSent: true);
            AssertTransitionEvent(revised, "NEGOTIATION_OFFERED", wasSent: true);
            AssertTransitionEvent(cancelled, "NEGOTIATION_CANCELLED", wasSent: true);
            Assert.Equal(new[] { 1, 2, 3 }, closed.Offers.Select(offer => offer.Version));
            Assert.Equal(initial.Offers[0], closed.Offers[0]);
        }

        [MongoNegotiationFact]
        public async Task TaskMasterActions_KeepBothStalePreconditionsFromChangingStoredOffers()
        {
            var original = InitialNegotiation(firstSentAtUtc: new DateTime(2026, 12, 10, 13, 0, 0, DateTimeKind.Utc));
            await Repository().CreateAsync(original);
            var service = ServiceAt(original.CreatedAt.AddHours(1));
            var controller = TaskMasterController(service, original.TaskMasterUsername);
            var slot = original.Offers[0].SlotStart.Date.AddHours(13);

            var counter = await controller.Counter(original.Id, new ReviseNegotiationRequest
            {
                ExpectedOfferVersion = 1, ExpectedStatus = Negotiation.StatusOffered,
                SlotStartUtc = slot, DurationHours = 2, RatePerHour = 55m,
                Currency = "USD", ExpiresAtUtc = slot.AddHours(-2)
            }, CancellationToken.None);
            var countered = Assert.IsType<NegotiationResponse>(Assert.IsType<OkObjectResult>(counter.Result).Value);
            Assert.Equal((Negotiation.StatusCountered, 2), (countered.Status, countered.CurrentOfferVersion));
            Assert.Equal(OfferRevision.ProposedByTaskMaster, countered.CurrentOffer.ProposedBy);
            Assert.Equal(original.Offers[0], (await Repository().GetByIdAsync(original.Id))!.Offers[0]);

            var revised = await service.ReviseOfferAsync(original.Id, original.RequesterUsername, 2, Negotiation.StatusCountered,
                new ProposeOfferRequest(slot, 2, 50m, "USD", slot.AddHours(-2)));
            var beforeAccept = await RawAsync(original.Id);
            var staleVersion = await Assert.ThrowsAsync<NegotiationDomainException>(() => controller.Accept(
                original.Id, Preconditions(1), CancellationToken.None));
            Assert.Equal((NegotiationError.StaleWrite, 3, Negotiation.StatusOffered),
                (staleVersion.Error, staleVersion.CurrentVersion, staleVersion.CurrentStatus));
            Assert.Equal(beforeAccept, await RawAsync(original.Id));

            var accepted = await controller.Accept(original.Id, Preconditions(revised.CurrentOfferVersion), CancellationToken.None);
            var agreement = Assert.IsType<NegotiationResponse>(Assert.IsType<OkObjectResult>(accepted.Result).Value);
            Assert.Equal((Negotiation.StatusAgreed, 3), (agreement.Status, agreement.CurrentOfferVersion));
            var agreed = beforeAccept.DeepClone().AsBsonDocument;
            agreed["Status"] = Negotiation.StatusAgreed;
            agreed["UpdatedAt"] = new BsonDateTime(agreement.UpdatedAtUtc);
            var storedAgreement = Assert.IsType<Negotiation>(await Repository().GetByIdAsync(original.Id));
            ExpectAppendedEvent(agreed, storedAgreement, AssertTransitionEvent(storedAgreement, "NEGOTIATION_AGREED", wasSent: true));
            Assert.Equal(agreed, await RawAsync(original.Id));

            var staleStatus = await Assert.ThrowsAsync<NegotiationDomainException>(() => controller.Decline(
                original.Id, Preconditions(3), CancellationToken.None));
            Assert.Equal((NegotiationError.StaleWrite, 3, Negotiation.StatusAgreed),
                (staleStatus.Error, staleStatus.CurrentVersion, staleStatus.CurrentStatus));
            Assert.Equal(agreed, await RawAsync(original.Id));
        }

        [MongoNegotiationFact]
        public async Task TaskMasterActions_RejectHiddenNonOwnedAndExpiredOffersWithoutWriting()
        {
            var legacy = InitialNegotiation();
            var sent = InitialNegotiation(firstSentAtUtc: legacy.CreatedAt.AddMinutes(1));
            var repository = Repository();
            await repository.CreateAsync(legacy);
            await repository.CreateAsync(sent);
            var legacyBefore = await RawAsync(legacy.Id);
            var sentBefore = await RawAsync(sent.Id);
            var service = ServiceAt(sent.ExpiresAt);
            var owner = TaskMasterController(service, sent.TaskMasterUsername);
            var requester = TaskMasterController(service, sent.RequesterUsername);

            var hidden = await Assert.ThrowsAsync<NegotiationDomainException>(() => owner.Decline(
                legacy.Id, Preconditions(2), CancellationToken.None));
            var nonOwned = await Assert.ThrowsAsync<NegotiationDomainException>(() => requester.Accept(
                sent.Id, Preconditions(2), CancellationToken.None));
            var missing = await Assert.ThrowsAsync<NegotiationDomainException>(() => owner.Decline(
                ObjectId.GenerateNewId().ToString(), Preconditions(2), CancellationToken.None));
            Assert.All(new[] { hidden, nonOwned, missing }, error =>
            {
                Assert.Equal(NegotiationError.NotFound, error.Error);
                Assert.Null(error.CurrentVersion);
                Assert.Null(error.CurrentStatus);
            });

            var expired = await Assert.ThrowsAsync<NegotiationDomainException>(() => owner.Decline(
                sent.Id, Preconditions(1), CancellationToken.None));
            Assert.Equal(NegotiationError.OfferExpired, expired.Error);
            Assert.Equal(legacyBefore, await RawAsync(legacy.Id));
            Assert.Equal(sentBefore, await RawAsync(sent.Id));
        }

        [MongoNegotiationFact]
        public async Task AcceptAndDecline_RecordTheCurrentOfferForEitherAuthorizedParticipant()
        {
            var repository = Repository();
            foreach (var requesterActs in new[] { false, true })
            {
                foreach (var accept in new[] { false, true })
                {
                    var now = DateTime.UtcNow.Date;
                    var original = InitialNegotiation(createdAtUtc: now, firstSentAtUtc: now.AddMinutes(1));
                    await repository.CreateAsync(original);
                    var current = requesterActs
                        ? Assert.IsType<Negotiation>(await repository.TryAppendOfferAsync(
                            original.Id, 1, original.Status, NextOffer(original), Negotiation.StatusCountered))
                        : original;
                    var service = ServiceAt(now.AddHours(1));
                    var actor = requesterActs ? current.RequesterUsername : current.TaskMasterUsername;
                    var updated = accept
                        ? await service.AcceptAsync(current.Id, actor, current.CurrentOfferVersion, current.Status)
                        : await service.DeclineAsync(current.Id, actor, current.CurrentOfferVersion, current.Status);

                    Assert.Equal(current.FirstSentAtUtc, updated.FirstSentAtUtc);
                    Assert.Equal(current.Offers, updated.Offers);
                    Assert.Equal((current.PendingEvents?.Count ?? 0) + 1, updated.PendingEvents!.Count);
                    var entry = AssertTransitionEvent(updated,
                        accept ? "NEGOTIATION_AGREED" : "NEGOTIATION_DECLINED", wasSent: true);
                    Assert.Null(entry.Envelope.ActionId);
                    Assert.Null(entry.Envelope.AgentRunId);
                }
            }
        }

        [MongoNegotiationFact]
        public async Task CancelAndExpire_UseFirstSendEvidenceWithoutMakingUnsentRecordsVisible()
        {
            var repository = Repository();
            var now = DateTime.UtcNow.Date;
            foreach (var (status, sent) in new[]
            {
                (Negotiation.StatusDraft, false),
                (Negotiation.StatusOffered, false),
                (Negotiation.StatusOffered, true)
            })
            {
                foreach (var expire in new[] { false, true })
                {
                    var original = InitialNegotiation(status: status, createdAtUtc: now,
                        firstSentAtUtc: sent ? now.AddMinutes(1) : null);
                    await repository.CreateAsync(original);
                    var cutoff = original.ExpiresAt;
                    var service = ServiceAt(expire ? cutoff : now.AddHours(1));
                    var updated = expire
                        ? await service.ExpireAsync(original.Id, 1, status, cutoff)
                        : await service.CancelAsync(original.Id, original.RequesterUsername, 1, status);

                    Assert.Single(updated.PendingEvents!);
                    AssertTransitionEvent(updated, expire ? "NEGOTIATION_EXPIRED" : "NEGOTIATION_CANCELLED", sent);
                    Assert.Equal(original.FirstSentAtUtc, updated.FirstSentAtUtc);
                    Assert.Equal(sent, await repository.GetForTaskMasterAsync(original.Id, original.TaskMasterUsername) is not null);
                }
            }
        }

        [MongoNegotiationFact]
        public async Task AcceptAndCancel_CompetingServiceInstancesAtSameVersionOnlyOneWins()
        {
            var original = InitialNegotiation();
            await Repository().CreateAsync(original);
            var before = await RawAsync(original.Id);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<object> ActAfterStartAsync(bool accept)
            {
                var bookings = new Mock<IBookingService>();
                bookings.Setup(b => b.GetOccupiedBookingsAsync(
                        It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new List<Booking>());
                var service = new NegotiationService(
                    Repository(), Mock.Of<ITaskMasterApiClient>(), bookings.Object,
                    new FixedClock(original.CreatedAt.AddHours(1)));
                await start.Task;
                try
                {
                    return accept
                        ? await service.AcceptAsync(original.Id, original.TaskMasterUsername, 1, Negotiation.StatusOffered)
                        : await service.CancelAsync(original.Id, original.RequesterUsername, 1, Negotiation.StatusOffered);
                }
                catch (NegotiationDomainException ex)
                {
                    return ex;
                }
            }

            var accepted = ActAfterStartAsync(true);
            var cancelled = ActAfterStartAsync(false);
            start.SetResult();
            var results = await Task.WhenAll(accepted, cancelled);

            var winner = Assert.Single(results.OfType<Negotiation>());
            var loser = Assert.Single(results.OfType<NegotiationDomainException>());
            Assert.Contains(winner.Status, new[] { Negotiation.StatusAgreed, Negotiation.StatusCancelled });
            Assert.Equal(NegotiationError.StaleWrite, loser.Error);
            Assert.Equal((1, winner.Status), (loser.CurrentVersion, loser.CurrentStatus));
            var expected = before.DeepClone().AsBsonDocument;
            expected["Status"] = winner.Status;
            expected["UpdatedAt"] = new BsonDateTime(winner.UpdatedAt);
            ExpectAppendedEvent(expected, winner, AssertTransitionEvent(winner,
                winner.Status == Negotiation.StatusAgreed ? "NEGOTIATION_AGREED" : "NEGOTIATION_CANCELLED",
                wasSent: false));
            Assert.Equal(expected, await RawAsync(original.Id));
        }

        [MongoNegotiationFact]
        public async Task Expire_OfferSixAtExactCutoffKeepsHistoryAndAllowsNoFurtherRevision()
        {
            var current = await CreateAtVersionAsync(Negotiation.MaxOfferRevisions);
            var before = await RawAsync(current.Id);
            var cutoff = current.ExpiresAt;
            var service = ServiceAt(cutoff);

            Assert.Equal(NegotiationError.InvalidTransition, (await Assert.ThrowsAsync<NegotiationDomainException>(
                () => service.ExpireAsync(current.Id, current.CurrentOfferVersion, current.Status, cutoff.AddTicks(-1)))).Error);
            Assert.Equal(before, await RawAsync(current.Id));

            var expired = await service.ExpireAsync(current.Id, current.CurrentOfferVersion, current.Status, cutoff);

            Assert.Equal(Negotiation.StatusExpired, expired.Status);
            var expected = before.DeepClone().AsBsonDocument;
            expected["Status"] = Negotiation.StatusExpired;
            expected["UpdatedAt"] = new BsonDateTime(expired.UpdatedAt);
            ExpectAppendedEvent(expected, expired, AssertTransitionEvent(expired, "NEGOTIATION_EXPIRED", wasSent: false));
            Assert.Equal(expected, await RawAsync(current.Id));

            var slot = new DateTime(2027, 1, 10, 9, 0, 0, DateTimeKind.Utc);
            var revise = await Assert.ThrowsAsync<NegotiationDomainException>(() => service.ReviseOfferAsync(
                current.Id, current.RequesterUsername, Negotiation.MaxOfferRevisions, Negotiation.StatusExpired,
                new ProposeOfferRequest(slot, 2, 50m, "USD", slot.AddHours(-1))));
            Assert.Equal(NegotiationError.InvalidTransition, revise.Error);
            Assert.Null(await Repository().TryAppendOfferAsync(
                current.Id, Negotiation.MaxOfferRevisions, Negotiation.StatusExpired, NextOffer(current), Negotiation.StatusOffered));
            Assert.Equal(expected, await RawAsync(current.Id));
        }

        [MongoNegotiationFact]
        public async Task Expire_StaleSnapshotCannotExpireNewerRevisionOrNotYetDueState()
        {
            var snapshot = InitialNegotiation();
            await Repository().CreateAsync(snapshot);
            var cutoff = snapshot.ExpiresAt;
            Assert.NotNull(await Repository().TryAppendOfferAsync(
                snapshot.Id, 1, snapshot.Status, NextOffer(snapshot), Negotiation.StatusCountered));
            var before = await RawAsync(snapshot.Id);

            var error = await Assert.ThrowsAsync<NegotiationDomainException>(
                () => ServiceAt(cutoff).ExpireAsync(snapshot.Id, 1, Negotiation.StatusOffered, cutoff));
            Assert.Equal(NegotiationError.StaleWrite, error.Error);
            Assert.Equal((2, Negotiation.StatusCountered), (error.CurrentVersion, error.CurrentStatus));
            Assert.Null(await Repository().TryExpireAsync(snapshot.Id, 1, Negotiation.StatusOffered, cutoff));
            Assert.Null(await Repository().TryExpireAsync(snapshot.Id, 2, Negotiation.StatusCountered, cutoff));
            Assert.Equal(before, await RawAsync(snapshot.Id));
        }

        [MongoNegotiationFact]
        public async Task Expire_RacingApprovedSendOnlyOneWinsAndNeitherReopensOrTouchesTheOther()
        {
            var draftExpiry = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
            var original = InitialNegotiation(status: Negotiation.StatusAwaitingRequesterApproval, expiresAt: draftExpiry);
            await Repository().CreateAsync(original);
            var now = draftExpiry.AddHours(1);
            var fresh = original.Offers[0].SlotStart.AddHours(-1);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<object> AfterStartAsync(Func<NegotiationService, Task<Negotiation>> action)
            {
                var service = ServiceAt(now);
                await start.Task;
                try { return await action(service); }
                catch (NegotiationDomainException ex) { return ex; }
            }
            Task<Negotiation> Send(NegotiationService s) => s.SendOfferAsync(
                original.Id, original.RequesterUsername, 1, Negotiation.StatusAwaitingRequesterApproval, fresh);
            Task<Negotiation> Expire(NegotiationService s) => s.ExpireAsync(
                original.Id, 1, Negotiation.StatusAwaitingRequesterApproval, now);

            var sent = AfterStartAsync(Send);
            var expired = AfterStartAsync(Expire);
            start.SetResult();
            var results = await Task.WhenAll(sent, expired);

            var winner = Assert.Single(results.OfType<Negotiation>());
            var loser = Assert.Single(results.OfType<NegotiationDomainException>());
            Assert.Equal(NegotiationError.StaleWrite, loser.Error);
            Assert.Equal((1, winner.Status), (loser.CurrentVersion, loser.CurrentStatus));
            Assert.Equal(original.Offers.ToArray(), winner.Offers.ToArray());
            Assert.Equal(
                winner.Status == Negotiation.StatusOffered ? fresh : draftExpiry,
                winner.ExpiresAt);
            Assert.Equal(winner.Status == Negotiation.StatusOffered ? winner.UpdatedAt : (DateTime?)null,
                winner.FirstSentAtUtc);
            if (winner.Status == Negotiation.StatusOffered)
                AssertOfferedEvent(original, winner, fresh);
            else
            {
                Assert.Single(winner.PendingEvents!);
                AssertTransitionEvent(winner, "NEGOTIATION_EXPIRED", wasSent: false);
                Assert.Null(await Repository().GetForTaskMasterAsync(original.Id, original.TaskMasterUsername));
            }
            var afterRace = await RawAsync(original.Id);
            var stored = Assert.IsType<Negotiation>(await Repository().GetByIdAsync(original.Id));
            Assert.Equal(winner.ToBsonDocument(), stored.ToBsonDocument());

            var retry = await Assert.ThrowsAsync<NegotiationDomainException>(() => winner.Status == Negotiation.StatusOffered
                ? Expire(ServiceAt(now)) : Send(ServiceAt(now)));
            Assert.Equal(NegotiationError.StaleWrite, retry.Error);
            Assert.Equal(afterRace, await RawAsync(original.Id));
        }

        private static NegotiationOutboxEntry AssertOfferedEvent(Negotiation original, Negotiation sent, DateTime expiry)
        {
            var entry = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<NegotiationOutboxEntry>>(sent.PendingEvents));
            var envelope = entry.Envelope;
            Assert.True(Guid.TryParse(envelope.EventId, out _));
            Assert.Equal("NEGOTIATION_OFFERED", envelope.EventType);
            Assert.Equal(1, envelope.SchemaVersion);
            Assert.Equal(original.Id, entry.Key);
            Assert.Equal(original.Id, envelope.NegotiationId);
            Assert.Equal(original.RequesterUsername, envelope.RequesterUsername);
            Assert.Equal(original.TaskMasterId, envelope.TaskMasterId);
            Assert.Equal(original.TaskMasterUsername, envelope.TaskMasterUsername);
            Assert.Equal(original.CurrentOfferVersion, envelope.NegotiationVersion);
            Assert.Equal(sent.FirstSentAtUtc, envelope.OccurredAt);
            Assert.Equal(DateTimeKind.Utc, envelope.OccurredAt.Kind);
            Assert.Equal(original.CurrentOfferId, envelope.Payload.OfferId);
            Assert.Equal(expiry, envelope.Payload.ExpiresAtUtc);
            Assert.Equal(DateTimeKind.Utc, envelope.Payload.ExpiresAtUtc.Kind);
            Assert.Null(envelope.Payload.WasSent);
            Assert.Null(entry.DispatchedAtUtc);
            return entry;
        }

        private static NegotiationOutboxEntry AssertTransitionEvent(Negotiation updated, string eventType, bool wasSent)
        {
            var entry = Assert.IsAssignableFrom<IReadOnlyList<NegotiationOutboxEntry>>(updated.PendingEvents)[^1];
            var envelope = entry.Envelope;
            Assert.True(Guid.TryParse(envelope.EventId, out _));
            Assert.Equal(eventType, envelope.EventType);
            Assert.Equal(1, envelope.SchemaVersion);
            Assert.Equal(updated.Id, entry.Key);
            Assert.Equal(updated.Id, envelope.NegotiationId);
            Assert.Equal(updated.RequesterUsername, envelope.RequesterUsername);
            Assert.Equal(updated.TaskMasterId, envelope.TaskMasterId);
            Assert.Equal(updated.TaskMasterUsername, envelope.TaskMasterUsername);
            Assert.Equal(updated.CurrentOfferVersion, envelope.NegotiationVersion);
            Assert.Equal(updated.UpdatedAt, envelope.OccurredAt);
            Assert.Equal(DateTimeKind.Utc, envelope.OccurredAt.Kind);
            Assert.Equal(updated.CurrentOfferId, envelope.Payload.OfferId);
            Assert.Equal(updated.ExpiresAt, envelope.Payload.ExpiresAtUtc);
            Assert.Equal(wasSent, envelope.Payload.WasSent);
            Assert.Null(entry.DispatchedAtUtc);
            return entry;
        }

        private static void ExpectAppendedEvent(BsonDocument expected, Negotiation updated, NegotiationOutboxEntry entry)
        {
            if (!expected.Contains("PendingEvents"))
                expected["PendingEvents"] = new BsonArray();
            expected["PendingEvents"].AsBsonArray.Add(entry.ToBsonDocument());
            Assert.NotNull(updated.NextDispatchAtUtc);
            if (!expected.Contains(DispatchTime))
                expected[DispatchTime] = new BsonDateTime(updated.NextDispatchAtUtc.Value);
        }

        private NegotiationService ServiceAt(DateTime utcNow)
        {
            var bookings = new Mock<IBookingService>();
            bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking>());
            return new NegotiationService(
                Repository(), Mock.Of<ITaskMasterApiClient>(), bookings.Object, new FixedClock(utcNow));
        }

        private static TaskMasterNegotiationController TaskMasterController(NegotiationService service, string username) =>
            new(service)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, username) }, "jwt"))
                    }
                }
            };

        private static NegotiationPrecondition Preconditions(int version) =>
            new() { ExpectedOfferVersion = version, ExpectedStatus = Negotiation.StatusOffered };

        private async Task<Negotiation> CreateAtVersionAsync(int version, DateTime? createdAtUtc = null)
        {
            var repository = Repository();
            var current = InitialNegotiation(createdAtUtc: createdAtUtc);
            await repository.CreateAsync(current);
            while (current.CurrentOfferVersion < version)
            {
                var offer = NextOffer(current);
                var status = offer.ProposedBy == OfferRevision.ProposedByTaskMaster
                    ? Negotiation.StatusCountered : Negotiation.StatusOffered;
                current = Assert.IsType<Negotiation>(await repository.TryAppendOfferAsync(
                    current.Id, current.CurrentOfferVersion, current.Status, offer, status));
            }
            return current;
        }

        private static OfferRevision NextOffer(Negotiation current) => current.Offers[^1] with
        {
            OfferId = Guid.NewGuid().ToString(),
            Version = current.CurrentOfferVersion + 1,
            ProposedBy = current.Offers[^1].ProposedBy == OfferRevision.ProposedByRequester
                ? OfferRevision.ProposedByTaskMaster : OfferRevision.ProposedByRequester,
            RatePerHour = 79.99m + current.CurrentOfferVersion,
            CreatedAt = current.CreatedAt.AddMinutes(current.CurrentOfferVersion),
            ExpiresAt = current.ExpiresAt.AddHours(1)
        };

        private sealed class FixedClock(DateTime utcNow) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utcNow);
        }

        private NegotiationRepository Repository(IMongoDatabase? observedDatabase = null)
        {
            var database = new Mock<IMongoDBService>();
            database.Setup(d => d.GetCollection<Negotiation>("Negotiation"))
                .Returns((observedDatabase ?? _database).GetCollection<Negotiation>("Negotiation"));
            return new NegotiationRepository(database.Object);
        }

        private Task<BsonDocument> RawAsync(string id) =>
            _database.GetCollection<BsonDocument>("Negotiation")
                .Find(new BsonDocument("_id", ObjectId.Parse(id))).SingleAsync();

        private static Negotiation InitialNegotiation(
            string? bookingId = null, string? id = null, decimal rate = 12345678901234567890.12345678m,
            string requesterUsername = "requester", string taskMasterUsername = "taskmaster",
            string status = Negotiation.StatusOffered, DateTime? expiresAt = null, DateTime? createdAtUtc = null,
            DateTime? firstSentAtUtc = null)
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
                ExpiresAt = offer.ExpiresAt,
                FirstSentAtUtc = firstSentAtUtc
            };
        }
    }
}
