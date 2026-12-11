using calendar_service.Model;

namespace calendar_service.Services.DAO
{
    public interface INegotiationRepository
    {
        Task CreateAsync(Negotiation negotiation, CancellationToken cancellationToken = default);
        Task<Negotiation?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForRequesterAsync(
            string requesterUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForTaskMasterAsync(
            string taskMasterUsername, CancellationToken cancellationToken = default);

        /// <summary>Returns non-terminal negotiations whose current offer expires at or before cutoffUtc.</summary>
        Task<List<Negotiation>> FindDueForExpirationAsync(
            DateTime cutoffUtc, CancellationToken cancellationToken = default);
    }
}
