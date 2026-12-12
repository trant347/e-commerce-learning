using calendar_service.Model;
using static calendar_service.Model.Negotiation;

namespace calendar_service.Services
{
    public enum NegotiationAction
    {
        RequestApproval,
        SendOffer,
        ReviseOffer,
        CounterOffer,
        Accept,
        Decline,
        Cancel
    }

    public sealed record NegotiationTransition(
        string NewStatus, bool AppendsOffer = false, bool RequiresAvailabilityCheck = false)
    {
        public void EnsureSlotAvailable(bool isAvailable)
        {
            if (RequiresAvailabilityCheck && !isAvailable)
                throw new NegotiationDomainException(NegotiationError.SlotUnavailable,
                    "The proposed slot is no longer available.");
        }
    }

    public static class NegotiationTransitionRules
    {
        private enum Party { Requester, TaskMaster }

        public static NegotiationTransition Evaluate(
            Negotiation negotiation, NegotiationAction action, string? callerUsername,
            int expectedOfferVersion, DateTime utcNow)
        {
            if (string.IsNullOrWhiteSpace(callerUsername))
                throw Unauthorized();

            var username = callerUsername.Trim();
            var isRequester = string.Equals(username, negotiation.RequesterUsername, StringComparison.OrdinalIgnoreCase);
            var isTaskMaster = string.Equals(username, negotiation.TaskMasterUsername, StringComparison.OrdinalIgnoreCase);
            if (!isRequester && !isTaskMaster)
                throw Unauthorized();

            EnsureExpectedVersion(negotiation, expectedOfferVersion);

            (Party Actor, NegotiationTransition Transition) rule = (negotiation.Status, action) switch
            {
                (StatusDraft, NegotiationAction.RequestApproval) => (Party.Requester, new(StatusAwaitingRequesterApproval)),
                (StatusAwaitingRequesterApproval, NegotiationAction.SendOffer) =>
                    (Party.Requester, new(StatusOffered, RequiresAvailabilityCheck: true)),
                (StatusOffered, NegotiationAction.CounterOffer) =>
                    (Party.TaskMaster, new(StatusCountered, AppendsOffer: true, RequiresAvailabilityCheck: true)),
                (StatusCountered, NegotiationAction.ReviseOffer) =>
                    (Party.Requester, new(StatusOffered, AppendsOffer: true, RequiresAvailabilityCheck: true)),
                (StatusOffered, NegotiationAction.Accept) => (Party.TaskMaster, new(StatusAgreed, RequiresAvailabilityCheck: true)),
                (StatusCountered, NegotiationAction.Accept) => (Party.Requester, new(StatusAgreed, RequiresAvailabilityCheck: true)),
                (StatusOffered, NegotiationAction.Decline) => (Party.TaskMaster, new(StatusDeclined)),
                (StatusCountered, NegotiationAction.Decline) => (Party.Requester, new(StatusDeclined)),
                (var status, NegotiationAction.Cancel) when IsOpen(status) => (Party.Requester, new(StatusCancelled)),
                _ => throw new NegotiationDomainException(NegotiationError.InvalidTransition,
                    $"Cannot {action} in negotiation status '{negotiation.Status}'.")
            };

            if (rule.Actor == Party.Requester ? !isRequester : !isTaskMaster)
                throw Unauthorized();

            if (action is not (NegotiationAction.Decline or NegotiationAction.Cancel) && negotiation.ExpiresAt <= utcNow)
                throw new NegotiationDomainException(NegotiationError.InvalidTransition, "The current offer has expired.");

            if (rule.Transition.AppendsOffer && negotiation.CurrentOfferVersion >= MaxOfferRevisions)
                throw new NegotiationDomainException(NegotiationError.ValidationFailed,
                    "The negotiation has reached its offer revision limit.");

            return rule.Transition;
        }

        public static NegotiationTransition EvaluateExpiration(
            Negotiation negotiation, int expectedOfferVersion, DateTime cutoffUtc)
        {
            EnsureExpectedVersion(negotiation, expectedOfferVersion);

            if (!IsOpen(negotiation.Status) || negotiation.ExpiresAt > cutoffUtc)
                throw new NegotiationDomainException(NegotiationError.InvalidTransition,
                    "Only an open negotiation that has reached its expiration can be expired.");

            return new(StatusExpired);
        }

        private static bool IsOpen(string status) =>
            status is StatusDraft or StatusAwaitingRequesterApproval or StatusOffered or StatusCountered or StatusAgreed;

        private static void EnsureExpectedVersion(Negotiation negotiation, int expectedOfferVersion)
        {
            if (expectedOfferVersion < 1)
                throw new NegotiationDomainException(NegotiationError.ValidationFailed,
                    "The expected offer version must be at least 1.");

            if (expectedOfferVersion != negotiation.CurrentOfferVersion)
                throw new NegotiationDomainException(NegotiationError.StaleWrite,
                    "The negotiation no longer has the expected offer version.", negotiation.CurrentOfferVersion);
        }

        private static NegotiationDomainException Unauthorized() =>
            new(NegotiationError.UnauthorizedParticipant, "The caller is not authorized for this negotiation action.");
    }
}
