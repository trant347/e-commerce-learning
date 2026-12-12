using calendar_service.Model;

namespace calendar_service.Services.Contracts
{
    /// <summary>Structured initial terms. Identities come from the trusted caller and product-service, never from this request.</summary>
    public sealed record StartNegotiationRequest(
        string TaskMasterId,
        DateTime SlotStartUtc,
        int DurationHours,
        decimal RatePerHour,
        string Currency,
        DateTime ExpiresAtUtc,
        string? Message = null);

    public interface INegotiationService
    {
        /// <summary>Creates a DRAFT with the requester's immutable initial offer; sending it remains a separate approved transition.</summary>
        Task<Negotiation> StartDraftAsync(
            string? callerUsername, string? bearerToken, StartNegotiationRequest request,
            CancellationToken cancellationToken = default);

        Task<Negotiation> GetAsync(string id, string? callerUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForRequesterAsync(string? callerUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForTaskMasterAsync(string? callerUsername, CancellationToken cancellationToken = default);
    }
}
