using calendar_service.Auth;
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

        /// <summary>Requester submits a draft for approval (DRAFT to AWAITING_REQUESTER_APPROVAL).</summary>
        Task<Negotiation> RequestApprovalAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Requester sends the approved draft (AWAITING_REQUESTER_APPROVAL to OFFERED), recording first-send time and fresh expiry.
        /// Proof of human approval is not verified here; AH-09 must require an approval-bound scope or claim.
        /// </summary>
        Task<Negotiation> SendOfferAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            DateTime expiresAtUtc, CancellationToken cancellationToken = default);

        /// <summary>The party responding to the current terms accepts them (OFFERED or COUNTERED to AGREED).</summary>
        Task<Negotiation> AcceptAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default);

        /// <summary>The party responding to the current terms declines them (OFFERED or COUNTERED to DECLINED).</summary>
        Task<Negotiation> DeclineAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default);

        /// <summary>Requester cancels a non-terminal negotiation.</summary>
        Task<Negotiation> CancelAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default);

        Task<NegotiationActionResult> CancelApprovedAsync(
            ApprovedCancellation approval, CancellationToken cancellationToken);

        Task<NegotiationActionResult> ApplyAuthorizedOfferActionAsync(
            AuthorizedOfferAction authorization, CancellationToken cancellationToken);

        /// <summary>
        /// System-only: marks an open negotiation EXPIRED if it is still at the expected version and status
        /// and due at the UTC cutoff. Not exposed to participants.
        /// </summary>
        Task<Negotiation> ExpireAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime cutoffUtc,
            CancellationToken cancellationToken = default);

        Task<Negotiation> GetAsync(string id, string? callerUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForRequesterAsync(string? callerUsername, CancellationToken cancellationToken = default);
        Task<Negotiation> GetForTaskMasterAsync(string id, string? callerUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForTaskMasterAsync(string? callerUsername, CancellationToken cancellationToken = default);
    }
}
