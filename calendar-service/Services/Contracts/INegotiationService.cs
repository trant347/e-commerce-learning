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

    /// <summary>Structured replacement terms for the next immutable revision.</summary>
    public sealed record ProposeOfferRequest(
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

        /// <summary>Requester answers a TaskMaster counteroffer with new terms (COUNTERED to OFFERED).</summary>
        Task<Negotiation> ReviseOfferAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            ProposeOfferRequest request, CancellationToken cancellationToken = default);

        /// <summary>TaskMaster answers a requester offer with new terms (OFFERED to COUNTERED).</summary>
        Task<Negotiation> CounterOfferAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            ProposeOfferRequest request, CancellationToken cancellationToken = default);

        Task<Negotiation> GetAsync(string id, string? callerUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForRequesterAsync(string? callerUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForTaskMasterAsync(string? callerUsername, CancellationToken cancellationToken = default);
    }
}
