using calendar_service.Model;
using MongoDB.Bson;
using MongoDB.Driver;

namespace calendar_service.Services.DAO
{
    public sealed class NegotiationRepository : INegotiationRepository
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
        private readonly IMongoCollection<Negotiation> _actionCollection;
        private const string ReceiptKeyPath = "ActionReceipts.Key";

        public NegotiationRepository(IMongoDBService database)
        {
            _collection = database.GetCollection<Negotiation>("Negotiation");
            _actionCollection = _collection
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
                    })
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
            await _actionCollection.Find(n => n.Id == id && n.RequesterUsername == actor,
                    new FindOptions { Collation = Collation.Simple })
                .FirstOrDefaultAsync(cancellationToken);

        public async Task<NegotiationActionReceipt?> GetActionReceiptAsync(string key, CancellationToken cancellationToken)
        {
            var receipts = await _actionCollection.Find(Builders<Negotiation>.Filter.Eq(ReceiptKeyPath, key),
                    new FindOptions { Collation = Collation.Simple })
                .Project(n => n.ActionReceipts)
                .FirstOrDefaultAsync(cancellationToken);
            return receipts?.Single(receipt => receipt.Key == key);
        }

        public Task<NegotiationActionReceipt?> TryCommitApprovedStatusAsync(
            string actor, int expectedOfferVersion, string expectedStatus, DateTime approvalExpiresAtUtc,
            NegotiationActionReceipt receipt, CancellationToken cancellationToken) =>
            TryCommitActionAsync(actor, expectedOfferVersion, expectedStatus, approvalExpiresAtUtc,
                receipt, null, cancellationToken);

        public Task<NegotiationActionReceipt?> TryCommitAuthorizedOfferActionAsync(
            string actor, int expectedOfferVersion, DateTime authorizationExpiresAtUtc,
            NegotiationActionReceipt receipt, OfferRevision? offer, CancellationToken cancellationToken) =>
            TryCommitActionAsync(actor, expectedOfferVersion, Negotiation.StatusCountered, authorizationExpiresAtUtc,
                receipt, offer, cancellationToken);

        public Task<NegotiationActionReceipt?> TryCommitApprovedSendAsync(
            string actor, int expectedOfferVersion, DateTime approvalExpiresAtUtc, DateTime newExpiresAtUtc,
            NegotiationActionReceipt receipt, CancellationToken cancellationToken) =>
            TryCommitActionAsync(actor, expectedOfferVersion, Negotiation.StatusAwaitingRequesterApproval,
                approvalExpiresAtUtc, receipt, null, cancellationToken, newExpiresAtUtc);

        private async Task<NegotiationActionReceipt?> TryCommitActionAsync(
            string actor, int expectedOfferVersion, string expectedStatus, DateTime authorizationExpiresAtUtc,
            NegotiationActionReceipt receipt, OfferRevision? offer, CancellationToken cancellationToken,
            DateTime? sentOfferExpiresAtUtc = null)
        {
            var result = receipt.Result;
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
            var update = Builders<Negotiation>.Update
                .Set(n => n.Status, result.Status)
                .Set(n => n.UpdatedAt, result.UpdatedAtUtc)
                .Push(n => n.ActionReceipts, receipt);
            if (sentOfferExpiresAtUtc is { } expiresAt)
            {
                match &= filter.Eq(n => n.FirstSentAtUtc, null);
                update = update.Set(n => n.FirstSentAtUtc, result.UpdatedAtUtc)
                    .Set(n => n.ExpiresAt, expiresAt);
            }
            else if (offer is not null)
            {
                if (offer.Version != (long)expectedOfferVersion + 1 || offer.Version != result.CurrentOfferVersion)
                    throw new ArgumentException("The offer must be the next sequential revision.", nameof(offer));

                deadlines.Add(new BsonDocument("$gt", new BsonArray { offer.ExpiresAt, "$$NOW" }));
                match &= filter.Lt(n => n.CurrentOfferVersion, Negotiation.MaxOfferRevisions)
                    & filter.Size(n => n.Offers, expectedOfferVersion)
                    & filter.Not(filter.ElemMatch(n => n.Offers, revision => revision.OfferId == offer.OfferId));
                update = update.Push(n => n.Offers, offer)
                    .Set(n => n.CurrentOfferId, offer.OfferId)
                    .Set(n => n.CurrentOfferVersion, offer.Version)
                    .Set(n => n.ExpiresAt, offer.ExpiresAt);
            }
            match &= new BsonDocument("$expr", new BsonDocument("$and", deadlines));

            try
            {
                var write = await _actionCollection.UpdateOneAsync(
                    match, update, new UpdateOptions { Collation = Collation.Simple }, cancellationToken);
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
            var update = Builders<Negotiation>.Update
                .Push(n => n.Offers, offer)
                .Set(n => n.CurrentOfferId, offer.OfferId)
                .Set(n => n.CurrentOfferVersion, offer.Version)
                .Set(n => n.Status, newStatus)
                .Set(n => n.ExpiresAt, offer.ExpiresAt)
                .Set(n => n.UpdatedAt, DateTime.UtcNow);

            return await _collection.FindOneAndUpdateAsync(
                match, update,
                new FindOneAndUpdateOptions<Negotiation> { ReturnDocument = ReturnDocument.After },
                cancellationToken);
        }

        public Task<Negotiation?> TryUpdateStatusAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            string newStatus, CancellationToken cancellationToken = default) =>
            TryUpdateStateAsync(id, expectedOfferVersion, expectedStatus, newStatus, null, null, cancellationToken);

        public Task<Negotiation?> TryMarkSentAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime newExpiresAtUtc,
            CancellationToken cancellationToken = default)
        {
            if (newExpiresAtUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("The new expiration must be a UTC time.", nameof(newExpiresAtUtc));
            if (expectedStatus != Negotiation.StatusAwaitingRequesterApproval)
                return Task.FromResult<Negotiation?>(null);

            return TryUpdateStateAsync(id, expectedOfferVersion, expectedStatus, Negotiation.StatusOffered,
                newExpiresAtUtc, null, cancellationToken);
        }

        public Task<Negotiation?> TryExpireAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime cutoffUtc,
            CancellationToken cancellationToken = default)
        {
            if (cutoffUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("The expiration cutoff must be a UTC time.", nameof(cutoffUtc));
            if (!OpenStatuses.Contains(expectedStatus))
                throw new ArgumentException("Only an open negotiation can expire.", nameof(expectedStatus));
            return TryUpdateStateAsync(
                id, expectedOfferVersion, expectedStatus, Negotiation.StatusExpired, null, cutoffUtc, cancellationToken);
        }

        private async Task<Negotiation?> TryUpdateStateAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            string newStatus, DateTime? sentOfferExpiresAtUtc, DateTime? dueAtOrBeforeUtc, CancellationToken cancellationToken)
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
            var updatedAt = DateTime.UtcNow;
            var update = Builders<Negotiation>.Update
                .Set(n => n.Status, newStatus)
                .Set(n => n.UpdatedAt, updatedAt);
            if (sentOfferExpiresAtUtc is { } expiresAt)
            {
                match &= filter.Eq(n => n.FirstSentAtUtc, null);
                update = update.Set(n => n.ExpiresAt, expiresAt).Set(n => n.FirstSentAtUtc, updatedAt);
            }

            return await _collection.FindOneAndUpdateAsync(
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
