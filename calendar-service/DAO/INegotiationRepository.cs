using calendar_service.Model;

namespace calendar_service.Services.DAO
{
    public interface INegotiationRepository
    {
        Task CreateAsync(Negotiation negotiation, CancellationToken cancellationToken = default);
        Task<Negotiation?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    }
}
