using calendar_service.Model;
using calendar_service.Services;
using Xunit;
using static calendar_service.Model.Negotiation;
using static calendar_service.Services.NegotiationAction;

namespace calendar_service.Tests
{
    public class NegotiationTransitionRulesTests
    {
        private const string Requester = "alice";
        private const string TaskMaster = "bob";
        private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData(StatusDraft, RequestApproval, Requester, StatusAwaitingRequesterApproval, false, false)]
        [InlineData(StatusAwaitingRequesterApproval, SendOffer, Requester, StatusOffered, false, true)]
        [InlineData(StatusOffered, CounterOffer, TaskMaster, StatusCountered, true, true)]
        [InlineData(StatusCountered, ReviseOffer, Requester, StatusOffered, true, true)]
        [InlineData(StatusOffered, Accept, TaskMaster, StatusAgreed, false, true)]
        [InlineData(StatusCountered, Accept, Requester, StatusAgreed, false, true)]
        [InlineData(StatusOffered, Decline, TaskMaster, StatusDeclined, false, false)]
        [InlineData(StatusCountered, Decline, Requester, StatusDeclined, false, false)]
        [InlineData(StatusDraft, Cancel, Requester, StatusCancelled, false, false)]
        [InlineData(StatusAwaitingRequesterApproval, Cancel, Requester, StatusCancelled, false, false)]
        [InlineData(StatusOffered, Cancel, Requester, StatusCancelled, false, false)]
        [InlineData(StatusCountered, Cancel, Requester, StatusCancelled, false, false)]
        [InlineData(StatusAgreed, Cancel, Requester, StatusCancelled, false, false)]
        public void AllowsOnlyTheDesignatedParticipantForEachTransition(
            string status, NegotiationAction action, string actor, string nextStatus, bool appendsOffer, bool checksAvailability)
        {
            var negotiation = InState(status);

            var transition = NegotiationTransitionRules.Evaluate(negotiation, action, $" {actor.ToUpperInvariant()} ", 2, Now);

            Assert.Equal(new NegotiationTransition(nextStatus, appendsOffer, checksAvailability), transition);
            Assert.Equal(NegotiationError.UnauthorizedParticipant, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, action, actor == Requester ? TaskMaster : Requester, 2, Now)).Error);
        }

        [Theory]
        [InlineData(StatusBookingCreated)]
        [InlineData(StatusDeclined)]
        [InlineData(StatusExpired)]
        [InlineData(StatusCancelled)]
        public void TerminalNegotiationsCannotTransition(string status)
        {
            var negotiation = InState(status, expiresAt: Now);

            foreach (var action in Enum.GetValues<NegotiationAction>())
            {
                Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                    () => NegotiationTransitionRules.Evaluate(negotiation, action, Requester, 2, Now)).Error);
            }

            Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.EvaluateExpiration(negotiation, 2, Now)).Error);
        }

        [Theory]
        [InlineData(StatusDraft)]
        [InlineData(StatusAwaitingRequesterApproval)]
        [InlineData(StatusOffered)]
        [InlineData(StatusCountered)]
        [InlineData(StatusAgreed)]
        public void SystemCanExpireAnOpenNegotiationAtTheCutoffButNotBefore(string status)
        {
            var negotiation = InState(status, expiresAt: Now);

            Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.EvaluateExpiration(negotiation, 2, Now.AddTicks(-1))).Error);
            Assert.Equal(new NegotiationTransition(StatusExpired),
                NegotiationTransitionRules.EvaluateExpiration(negotiation, 2, Now));
        }

        [Fact]
        public void AgreementCannotBeRevisedOrDeclined()
        {
            var agreement = InState(StatusAgreed);

            foreach (var action in new[] { ReviseOffer, CounterOffer, Accept, Decline })
            {
                Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                    () => NegotiationTransitionRules.Evaluate(agreement, action, Requester, 2, Now)).Error);
            }
        }

        [Fact]
        public void VersionErrorsDoNotDiscloseCurrentVersionToOutsiders()
        {
            var negotiation = InState(StatusOffered);

            var outsider = Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, Accept, "mallory", 1, Now));
            Assert.Equal(NegotiationError.UnauthorizedParticipant, outsider.Error);
            Assert.Null(outsider.CurrentVersion);

            var stale = Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, Accept, TaskMaster, 1, Now));
            Assert.Equal(NegotiationError.StaleWrite, stale.Error);
            Assert.Equal(2, stale.CurrentVersion);
            Assert.Equal(NegotiationError.ValidationFailed, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, Accept, TaskMaster, 0, Now)).Error);
        }

        [Fact]
        public void RevisionCapDoesNotPreventAcceptingCurrentTerms()
        {
            var negotiation = InState(StatusCountered, version: MaxOfferRevisions);

            Assert.Equal(NegotiationError.ValidationFailed, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, ReviseOffer, Requester, MaxOfferRevisions, Now)).Error);
            Assert.Equal(StatusAgreed,
                NegotiationTransitionRules.Evaluate(negotiation, Accept, Requester, MaxOfferRevisions, Now).NewStatus);
        }

        [Fact]
        public void ExpiryAndSlotLossDoNotPreventDeclineOrCancellation()
        {
            var expiredOffer = InState(StatusOffered, expiresAt: Now);
            var currentOffer = InState(StatusOffered);

            Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(expiredOffer, Accept, TaskMaster, 2, Now)).Error);
            var acceptance = NegotiationTransitionRules.Evaluate(currentOffer, Accept, TaskMaster, 2, Now);
            Assert.Equal(NegotiationError.SlotUnavailable,
                Assert.Throws<NegotiationDomainException>(() => acceptance.EnsureSlotAvailable(false)).Error);
            acceptance.EnsureSlotAvailable(true);

            var decline = NegotiationTransitionRules.Evaluate(expiredOffer, Decline, TaskMaster, 2, Now);
            decline.EnsureSlotAvailable(false);
            Assert.Equal(StatusDeclined, decline.NewStatus);
            var cancel = NegotiationTransitionRules.Evaluate(expiredOffer, Cancel, Requester, 2, Now);
            cancel.EnsureSlotAvailable(false);
            Assert.Equal(StatusCancelled, cancel.NewStatus);
        }

        private static Negotiation InState(string status, int version = 2, DateTime? expiresAt = null) =>
            new()
            {
                Status = status,
                RequesterUsername = Requester,
                TaskMasterUsername = TaskMaster,
                CurrentOfferVersion = version,
                ExpiresAt = expiresAt ?? Now.AddHours(1)
            };
    }
}
