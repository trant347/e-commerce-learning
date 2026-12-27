using calendar_service.Model;

namespace calendar_service.Services.DAO
{
    public interface INegotiationRepository
    {
        Task CreateAsync(Negotiation negotiation, CancellationToken cancellationToken = default);
        Task<Negotiation?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
        Task<Negotiation?> GetForTaskMasterAsync(
            string id, string taskMasterUsername, CancellationToken cancellationToken = default);

        Task<Negotiation?> GetRequesterNegotiationForActionAsync(
            string id, string actor, CancellationToken cancellationToken);
        Task<NegotiationActionReceipt?> GetActionReceiptAsync(string key, CancellationToken cancellationToken);
        Task<NegotiationActionReceipt?> TryCommitApprovedStatusAsync(
            string actor, int expectedOfferVersion, string expectedStatus, DateTime approvalExpiresAtUtc,
            NegotiationActionReceipt receipt, string actionId, string? agentRunId, CancellationToken cancellationToken);
        Task<NegotiationActionReceipt?> TryCommitAuthorizedOfferActionAsync(
            string actor, int expectedOfferVersion, DateTime authorizationExpiresAtUtc,
            NegotiationActionReceipt receipt, OfferRevision? offer, string actionId, string? agentRunId,
            CancellationToken cancellationToken);
        Task<NegotiationActionReceipt?> TryCommitApprovedSendAsync(
            string actor, int expectedOfferVersion, DateTime approvalExpiresAtUtc, DateTime newExpiresAtUtc,
            NegotiationActionReceipt receipt, string actionId, string? agentRunId, CancellationToken cancellationToken);

        /// <summary>Atomically appends the next revision and event, or returns null if the state, history, or offer cap no longer permits it.</summary>
        Task<Negotiation?> TryAppendOfferAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            OfferRevision offer, string newStatus, CancellationToken cancellationToken = default);

        /// <summary>Atomically changes status and timestamp and appends any corresponding event, or returns null if the expected state does not match.</summary>
        Task<Negotiation?> TryUpdateStatusAsync(
            string id, int expectedOfferVersion, string expectedStatus,
            string newStatus, CancellationToken cancellationToken = default);

        /// <summary>Atomically records the initial send, fresh expiry and its event, or returns null if the offer is no longer awaiting its first send.</summary>
        Task<Negotiation?> TryMarkSentAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime newExpiresAtUtc,
            CancellationToken cancellationToken = default);

        Task<List<Negotiation>> ListForRequesterAsync(
            string requesterUsername, CancellationToken cancellationToken = default);
        Task<List<Negotiation>> ListForTaskMasterAsync(
            string taskMasterUsername, CancellationToken cancellationToken = default);

        /// <summary>Returns non-terminal negotiations whose current offer expires at or before cutoffUtc.</summary>
        Task<List<Negotiation>> FindDueForExpirationAsync(
            DateTime cutoffUtc, CancellationToken cancellationToken = default);

        /// <summary>Atomically marks a negotiation EXPIRED and appends its event only if its version and status still match and it is due at cutoffUtc.</summary>
        Task<Negotiation?> TryExpireAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime cutoffUtc,
            CancellationToken cancellationToken = default);
    }
}
