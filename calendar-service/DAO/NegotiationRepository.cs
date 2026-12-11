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
    }
}
