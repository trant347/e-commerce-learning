using System.Diagnostics;
using calendar_service.Contracts;
using calendar_service.Model;
using MongoDB.Bson;
using MongoDB.Driver;

namespace calendar_service.Services.DAO
{
    public sealed partial class NegotiationRepository : INegotiationRepository
    {
        private static readonly string[] OpenStatuses =
        {
            Negotiation.StatusDraft,
            Negotiation.StatusAwaitingRequesterApproval,
            Negotiation.StatusOffered,
            Negotiation.StatusCountered,
            Negotiation.StatusAgreed
        };

        private static readonly string[] TaskMasterVisibleStatuses =
        {
            Negotiation.StatusOffered,
            Negotiation.StatusCountered,
            Negotiation.StatusAgreed,
            Negotiation.StatusBookingCreated,
            Negotiation.StatusDeclined,
            Negotiation.StatusExpired,
            Negotiation.StatusCancelled
        };

        private readonly IMongoCollection<Negotiation> _collection;
        private readonly IMongoCollection<Negotiation> _durableCollection;
        private const string ReceiptKeyPath = "ActionReceipts.Key";

        public NegotiationRepository(IMongoDBService database)
        {
            _collection = database.GetCollection<Negotiation>("Negotiation");
            _durableCollection = _collection
                .WithReadPreference(ReadPreference.Primary)
                .WithReadConcern(ReadConcern.Majority)
                .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
            EnsureIndexes();
        }

        private void EnsureIndexes()
        {
            var keys = Builders<Negotiation>.IndexKeys;
            _collection.Indexes.CreateMany(new[]
            {
                new CreateIndexModel<Negotiation>(
                    keys.Ascending(n => n.RequesterUsername)
                        .Descending(n => n.CreatedAt).Descending(n => n.Id),
                    new CreateIndexOptions { Name = "requester_createdat_desc" }),
                new CreateIndexModel<Negotiation>(
                    keys.Ascending(n => n.TaskMasterUsername)
                        .Descending(n => n.CreatedAt).Descending(n => n.Id),
                    new CreateIndexOptions { Name = "taskmaster_createdat_desc" }),
                new CreateIndexModel<Negotiation>(
                    keys.Ascending(n => n.Status)
                        .Ascending(n => n.ExpiresAt).Ascending(n => n.Id),
                    new CreateIndexOptions { Name = "status_expiresat" }),
                new CreateIndexModel<Negotiation>(
                    keys.Ascending(ReceiptKeyPath),
                    new CreateIndexOptions
                    {
                        Name = "action_receipt_key_unique", Sparse = true, Unique = true, Collation = Collation.Simple
                    }),
                DispatchIndex()
            });
        }

        public Task CreateAsync(Negotiation negotiation, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(negotiation);
            if (negotiation.Offers.Count != 1
                || negotiation.Offers[0].Version != 1
                || negotiation.CurrentOfferVersion != 1
                || string.IsNullOrWhiteSpace(negotiation.CurrentOfferId)
                || negotiation.CurrentOfferId != negotiation.Offers[0].OfferId)
            {
                throw new ArgumentException(
                    "A new negotiation must reference its single initial offer at revision 1.",
                    nameof(negotiation));
            }

            return _collection.InsertOneAsync(negotiation, cancellationToken: cancellationToken);
        }

        public async Task<Negotiation?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
        {
            if (!ObjectId.TryParse(id, out _))
                return null;

            return await _collection.Find(n => n.Id == id).FirstOrDefaultAsync(cancellationToken);
        }

        public async Task<Negotiation?> GetForTaskMasterAsync(
            string id, string taskMasterUsername, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskMasterUsername);
            if (!ObjectId.TryParse(id, out _))
                return null;

            var match = VisibleForTaskMaster(taskMasterUsername) & Builders<Negotiation>.Filter.Eq(n => n.Id, id);
            return await _collection.Find(match, new FindOptions { Collation = Collation.Simple })
                .FirstOrDefaultAsync(cancellationToken);
        }

        public async Task<Negotiation?> GetRequesterNegotiationForActionAsync(
            string id, string actor, CancellationToken cancellationToken) =>
            await _durableCollection.Find(n => n.Id == id && n.RequesterUsername == actor,
                    new FindOptions { Collation = Collation.Simple })
                .FirstOrDefaultAsync(cancellationToken);

        public async Task<NegotiationActionReceipt?> GetActionReceiptAsync(string key, CancellationToken cancellationToken)
        {
            var receipts = await _durableCollection.Find(Builders<Negotiation>.Filter.Eq(ReceiptKeyPath, key),
                    new FindOptions { Collation = Collation.Simple })
                .Project(n => n.ActionReceipts)
                .FirstOrDefaultAsync(cancellationToken);
            return receipts?.Single(receipt => receipt.Key == key);
        }

        public Task<NegotiationActionReceipt?> TryCommitApprovedStatusAsync(
            string actor, int expectedOfferVersion, string expectedStatus, DateTime approvalExpiresAtUtc,
            NegotiationActionReceipt receipt, string actionId, string? agentRunId, CancellationToken cancellationToken) =>
            TryCommitActionAsync(actor, expectedOfferVersion, expectedStatus, approvalExpiresAtUtc,
                receipt, null, actionId, agentRunId, cancellationToken);

        public Task<NegotiationActionReceipt?> TryCommitAuthorizedOfferActionAsync(
            string actor, int expectedOfferVersion, DateTime authorizationExpiresAtUtc,
            NegotiationActionReceipt receipt, OfferRevision? offer, string actionId, string? agentRunId,
            CancellationToken cancellationToken) =>
            TryCommitActionAsync(actor, expectedOfferVersion, Negotiation.StatusCountered, authorizationExpiresAtUtc,
                receipt, offer, actionId, agentRunId, cancellationToken);

        public Task<NegotiationActionReceipt?> TryCommitApprovedSendAsync(
            string actor, int expectedOfferVersion, DateTime approvalExpiresAtUtc, DateTime newExpiresAtUtc,
            NegotiationActionReceipt receipt, string actionId, string? agentRunId, CancellationToken cancellationToken) =>
            TryCommitActionAsync(actor, expectedOfferVersion, Negotiation.StatusAwaitingRequesterApproval,
                approvalExpiresAtUtc, receipt, null, actionId, agentRunId, cancellationToken, newExpiresAtUtc);

        private async Task<NegotiationActionReceipt?> TryCommitActionAsync(
            string actor, int expectedOfferVersion, string expectedStatus, DateTime authorizationExpiresAtUtc,
            NegotiationActionReceipt receipt, OfferRevision? offer, string actionId, string? agentRunId,
            CancellationToken cancellationToken, DateTime? sentOfferExpiresAtUtc = null)
        {
            var result = receipt.Result;
            if (result.Status == expectedStatus && offer is null)
                throw new ArgumentException("The new status must differ from the expected status.", nameof(receipt));

            var filter = Builders<Negotiation>.Filter;
            var deadlines = new BsonArray
            {
                new BsonDocument("$gt", new BsonArray
                    { sentOfferExpiresAtUtc is { } sendExpiry ? new BsonDateTime(sendExpiry) : "$ExpiresAt", "$$NOW" }),
                new BsonDocument("$gt", new BsonArray { authorizationExpiresAtUtc, "$$NOW" })
            };
            var match = filter.Eq(n => n.Id, result.NegotiationId)
                & filter.Eq(n => n.RequesterUsername, actor)
                & filter.Eq(n => n.CurrentOfferVersion, expectedOfferVersion)
                & filter.Eq(n => n.Status, expectedStatus)
                & filter.Ne(ReceiptKeyPath, receipt.Key);
            var fields = new BsonDocument
            {
                { nameof(Negotiation.Status), result.Status },
                { nameof(Negotiation.UpdatedAt), result.UpdatedAtUtc }
            };
            if (offer is not null)
            {
                if (offer.Version != (long)expectedOfferVersion + 1 || offer.Version != result.CurrentOfferVersion)
                    throw new ArgumentException("The offer must be the next sequential revision.", nameof(offer));

                deadlines.Add(new BsonDocument("$gt", new BsonArray { offer.ExpiresAt, "$$NOW" }));
                match &= filter.Lt(n => n.CurrentOfferVersion, Negotiation.MaxOfferRevisions)
                    & filter.Size(n => n.Offers, expectedOfferVersion)
                    & filter.Not(filter.ElemMatch(n => n.Offers, revision => revision.OfferId == offer.OfferId));
                fields.AddRange(OfferFields(offer).Elements);
            }
            match &= new BsonDocument("$expr", new BsonDocument("$and", deadlines));
            if (sentOfferExpiresAtUtc.HasValue)
                match &= filter.Eq(n => n.FirstSentAtUtc, null);

            var current = await _durableCollection.Find(match, new FindOptions { Collation = Collation.Simple })
                .FirstOrDefaultAsync(cancellationToken);
            if (current is null)
                return await GetActionReceiptAsync(receipt.Key, cancellationToken);

            var entry = CreateEventEntry(current, result.Status, result.UpdatedAtUtc, offer, sentOfferExpiresAtUtc,
                actionId, agentRunId);
            receipt = receipt with { EventId = entry.Envelope.EventId };
            var update = sentOfferExpiresAtUtc.HasValue
                ? FirstSendUpdate(entry, receipt)
                : AppendEvent(entry, fields, offer, receipt);

            try
            {
                var write = await _durableCollection.UpdateOneAsync(
                    match, update,
                    new UpdateOptions { Collation = Collation.Simple }, cancellationToken);
                if (write.MatchedCount == 1)
                    return receipt;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey
                || ex.WriteConcernError is not null)
            {
                var committed = await GetActionReceiptAsync(receipt.Key, cancellationToken);
                if (committed is not null)
                    return committed;
                throw;
            }
            catch (MongoException ex) when (ex is MongoConnectionException or MongoWriteConcernException
                || ex.HasErrorLabel("RetryableWriteError"))
            {
                var committed = await GetActionReceiptAsync(receipt.Key, cancellationToken);
                if (committed is not null)
                    return committed;
                throw;
            }

            return await GetActionReceiptAsync(receipt.Key, cancellationToken);
        }

        public async Task<Negotiation?> TryAppendOfferAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            OfferRevision offer, string newStatus, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(offer);
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedStatus);
            ArgumentException.ThrowIfNullOrWhiteSpace(newStatus);
            ArgumentException.ThrowIfNullOrWhiteSpace(offer.OfferId);
            if (expectedOfferVersion < 1)
                throw new ArgumentOutOfRangeException(nameof(expectedOfferVersion));
            if (offer.Version != (long)expectedOfferVersion + 1)
                throw new ArgumentException("The offer must be the next sequential revision.", nameof(offer));
            if (!ObjectId.TryParse(id, out _))
                return null;

            var filter = Builders<Negotiation>.Filter;
            var match = filter.Eq(n => n.Id, id)
                & filter.Eq(n => n.CurrentOfferVersion, expectedOfferVersion)
                & filter.Eq(n => n.Status, expectedStatus)
                & filter.Lt(n => n.CurrentOfferVersion, Negotiation.MaxOfferRevisions)
                & filter.Size(n => n.Offers, expectedOfferVersion)
                & filter.Not(filter.ElemMatch(n => n.Offers, revision => revision.OfferId == offer.OfferId));
            var current = await _durableCollection.Find(match).FirstOrDefaultAsync(cancellationToken);
            if (current is null)
                return null;

            var entry = CreateEventEntry(current, newStatus, DateTime.UtcNow, offer);
            var fields = OfferFields(offer)
                .Add(nameof(Negotiation.Status), newStatus)
                .Add(nameof(Negotiation.UpdatedAt), entry.Envelope.OccurredAt);
            var update = AppendEvent(entry, fields, offer);

            return await _durableCollection.FindOneAndUpdateAsync(
                match, update,
                new FindOneAndUpdateOptions<Negotiation> { ReturnDocument = ReturnDocument.After },
                cancellationToken);
        }

        public Task<Negotiation?> TryUpdateStatusAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            string newStatus, CancellationToken cancellationToken = default) =>
            TryUpdateStateAsync(id, expectedOfferVersion, expectedStatus, newStatus, null, cancellationToken);

        public async Task<Negotiation?> TryMarkSentAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime newExpiresAtUtc,
            CancellationToken cancellationToken = default)
        {
            if (newExpiresAtUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("The new expiration must be a UTC time.", nameof(newExpiresAtUtc));
            if (expectedStatus != Negotiation.StatusAwaitingRequesterApproval)
                return null;
            if (expectedOfferVersion < 1)
                throw new ArgumentOutOfRangeException(nameof(expectedOfferVersion));
            if (!ObjectId.TryParse(id, out _))
                return null;

            var filter = Builders<Negotiation>.Filter;
            var match = filter.Eq(n => n.Id, id)
                & filter.Eq(n => n.CurrentOfferVersion, expectedOfferVersion)
                & filter.Eq(n => n.Status, expectedStatus)
                & filter.Eq(n => n.FirstSentAtUtc, null);
            var current = await _durableCollection.Find(match).FirstOrDefaultAsync(cancellationToken);
            if (current is null)
                return null;

            var entry = CreateEventEntry(current, Negotiation.StatusOffered, DateTime.UtcNow, firstSendExpiry: newExpiresAtUtc);
            return await _durableCollection.FindOneAndUpdateAsync(
                match, FirstSendUpdate(entry),
                new FindOneAndUpdateOptions<Negotiation> { ReturnDocument = ReturnDocument.After },
                cancellationToken);
        }

        private static NegotiationOutboxEntry CreateEventEntry(
            Negotiation current, string newStatus, DateTime occurredAt, OfferRevision? offer = null,
            DateTime? firstSendExpiry = null, string? actionId = null, string? agentRunId = null)
        {
            var eventType = newStatus switch
            {
                Negotiation.StatusOffered => NegotiationEventV1.Offered,
                Negotiation.StatusCountered => NegotiationEventV1.Countered,
                Negotiation.StatusAgreed => NegotiationEventV1.Agreed,
                Negotiation.StatusDeclined => NegotiationEventV1.Declined,
                Negotiation.StatusExpired => NegotiationEventV1.Expired,
                Negotiation.StatusCancelled => NegotiationEventV1.Cancelled,
                _ => throw new ArgumentException("The status does not have a supported negotiation event.", nameof(newStatus))
            };
            var payload = new NegotiationOfferSnapshotV1(
                offer?.OfferId ?? current.CurrentOfferId, firstSendExpiry ?? offer?.ExpiresAt ?? current.ExpiresAt)
            {
                WasSent = firstSendExpiry.HasValue ? null : current.FirstSentAtUtc.HasValue
            };
            return new NegotiationOutboxEntry(current.Id,
                new NegotiationEventV1(Guid.NewGuid().ToString(), eventType, NegotiationEventV1.Version,
                    occurredAt, current.Id, current.RequesterUsername, current.TaskMasterId, current.TaskMasterUsername,
                    offer?.Version ?? current.CurrentOfferVersion, payload, agentRunId, actionId),
                Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null);
        }

        private static BsonDocument OfferFields(OfferRevision offer) => new()
        {
            { nameof(Negotiation.CurrentOfferId), offer.OfferId },
            { nameof(Negotiation.CurrentOfferVersion), offer.Version },
            { nameof(Negotiation.ExpiresAt), offer.ExpiresAt }
        };

        private static UpdateDefinition<Negotiation> FirstSendUpdate(
            NegotiationOutboxEntry entry, NegotiationActionReceipt? receipt = null) =>
            AppendEvent(entry, new BsonDocument
            {
                { nameof(Negotiation.Status), Negotiation.StatusOffered },
                { nameof(Negotiation.UpdatedAt), entry.Envelope.OccurredAt },
                { nameof(Negotiation.FirstSentAtUtc), entry.Envelope.OccurredAt },
                { nameof(Negotiation.ExpiresAt), entry.Envelope.Payload.ExpiresAtUtc }
            }, receipt: receipt);

        public Task<Negotiation?> TryExpireAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime cutoffUtc,
            CancellationToken cancellationToken = default)
        {
            if (cutoffUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("The expiration cutoff must be a UTC time.", nameof(cutoffUtc));
            if (!OpenStatuses.Contains(expectedStatus))
                throw new ArgumentException("Only an open negotiation can expire.", nameof(expectedStatus));
            return TryUpdateStateAsync(
                id, expectedOfferVersion, expectedStatus, Negotiation.StatusExpired, cutoffUtc, cancellationToken);
        }

        private async Task<Negotiation?> TryUpdateStateAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            string newStatus, DateTime? dueAtOrBeforeUtc, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedStatus);
            ArgumentException.ThrowIfNullOrWhiteSpace(newStatus);
            if (expectedOfferVersion < 1)
                throw new ArgumentOutOfRangeException(nameof(expectedOfferVersion));
            if (newStatus == expectedStatus)
                throw new ArgumentException("The new status must differ from the expected status.", nameof(newStatus));
            if (!ObjectId.TryParse(id, out _))
                return null;

            var filter = Builders<Negotiation>.Filter;
            var match = filter.Eq(n => n.Id, id)
                & filter.Eq(n => n.CurrentOfferVersion, expectedOfferVersion)
                & filter.Eq(n => n.Status, expectedStatus);
            if (dueAtOrBeforeUtc is { } cutoff)
                match &= filter.Lte(n => n.ExpiresAt, cutoff);
            var occurredAt = DateTime.UtcNow;
            var update = Builders<Negotiation>.Update
                .Set(n => n.Status, newStatus)
                .Set(n => n.UpdatedAt, occurredAt);
            var collection = _collection;
            if (newStatus != Negotiation.StatusAwaitingRequesterApproval)
            {
                collection = _durableCollection;
                var current = await collection.Find(match).FirstOrDefaultAsync(cancellationToken);
                if (current is null)
                    return null;

                update = AppendEvent(CreateEventEntry(current, newStatus, occurredAt), new BsonDocument
                {
                    { nameof(Negotiation.Status), newStatus },
                    { nameof(Negotiation.UpdatedAt), occurredAt }
                });
            }

            return await collection.FindOneAndUpdateAsync(
                match, update,
                new FindOneAndUpdateOptions<Negotiation> { ReturnDocument = ReturnDocument.After },
                cancellationToken);
        }

        public Task<List<Negotiation>> ListForRequesterAsync(
            string requesterUsername, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(requesterUsername);
            return _collection.Find(n => n.RequesterUsername == requesterUsername)
                .SortByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
                .ToListAsync(cancellationToken);
        }

        public Task<List<Negotiation>> ListForTaskMasterAsync(
            string taskMasterUsername, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskMasterUsername);
            return _collection.Find(VisibleForTaskMaster(taskMasterUsername), new FindOptions { Collation = Collation.Simple })
                .SortByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
                .ToListAsync(cancellationToken);
        }

        private static FilterDefinition<Negotiation> VisibleForTaskMaster(string taskMasterUsername)
        {
            var filter = Builders<Negotiation>.Filter;
            return filter.Eq(n => n.TaskMasterUsername, taskMasterUsername)
                & filter.Ne(n => n.FirstSentAtUtc, null)
                & filter.In(n => n.Status, TaskMasterVisibleStatuses);
        }

        public Task<List<Negotiation>> FindDueForExpirationAsync(
            DateTime cutoffUtc, CancellationToken cancellationToken = default)
        {
            var filter = Builders<Negotiation>.Filter;
            var due = filter.In(n => n.Status, OpenStatuses)
                & filter.Lte(n => n.ExpiresAt, cutoffUtc);

            return _collection.Find(due)
                .SortBy(n => n.ExpiresAt).ThenBy(n => n.Id)
                .ToListAsync(cancellationToken);
        }
    }
}
