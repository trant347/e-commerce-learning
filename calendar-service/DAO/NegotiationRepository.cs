using calendar_service.Model;
using MongoDB.Bson;
using MongoDB.Driver;

namespace calendar_service.Services.DAO
{
    public sealed class NegotiationRepository : INegotiationRepository
    {
        private readonly IMongoCollection<Negotiation> _collection;

        public NegotiationRepository(IMongoDBService database)
        {
            _collection = database.GetCollection<Negotiation>("Negotiation");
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
                    new CreateIndexOptions { Name = "status_expiresat" })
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
            return _collection.Find(n => n.TaskMasterUsername == taskMasterUsername)
                .SortByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
                .ToListAsync(cancellationToken);
        }

        public Task<List<Negotiation>> FindDueForExpirationAsync(
            DateTime cutoffUtc, CancellationToken cancellationToken = default)
        {
            var filter = Builders<Negotiation>.Filter;
            var due = filter.In(n => n.Status, new[]
                {
                    Negotiation.StatusDraft,
                    Negotiation.StatusAwaitingRequesterApproval,
                    Negotiation.StatusOffered,
                    Negotiation.StatusCountered,
                    Negotiation.StatusAgreed
                })
                & filter.Lte(n => n.ExpiresAt, cutoffUtc);

            return _collection.Find(due)
                .SortBy(n => n.ExpiresAt).ThenBy(n => n.Id)
                .ToListAsync(cancellationToken);
        }
    }
}
