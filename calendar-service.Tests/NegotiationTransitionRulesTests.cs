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

            var transition = NegotiationTransitionRules.Evaluate(negotiation, action, actor, 2, status, Now);

            Assert.Equal(new NegotiationTransition(nextStatus, appendsOffer, checksAvailability,
                ResetsExpiration: action == SendOffer), transition);
            Assert.Equal(NegotiationError.UnauthorizedParticipant, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, action,
                    actor == Requester ? TaskMaster : Requester, 2, status, Now)).Error);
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
                    () => NegotiationTransitionRules.Evaluate(negotiation, action, Requester, 2, status, Now)).Error);
            }

            Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.EvaluateExpiration(negotiation, 2, status, Now)).Error);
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
                () => NegotiationTransitionRules.EvaluateExpiration(negotiation, 2, status, Now.AddTicks(-1))).Error);
            Assert.Equal(new NegotiationTransition(StatusExpired),
                NegotiationTransitionRules.EvaluateExpiration(negotiation, 2, status, Now));
        }

        [Fact]
        public void AgreementCannotBeRevisedOrDeclined()
        {
            var agreement = InState(StatusAgreed);

            foreach (var action in new[] { ReviseOffer, CounterOffer, Accept, Decline })
            {
                Assert.Equal(NegotiationError.InvalidTransition, Assert.Throws<NegotiationDomainException>(
                    () => NegotiationTransitionRules.Evaluate(agreement, action, Requester, 2, StatusAgreed, Now)).Error);
            }
        }

        [Fact]
        public void StaleStateErrorsDoNotDiscloseCurrentStateToOutsiders()
        {
            var negotiation = InState(StatusOffered);

            var outsider = Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, Accept, "mallory", 1, StatusCountered, Now));
            Assert.Equal(NegotiationError.UnauthorizedParticipant, outsider.Error);
            Assert.Null(outsider.CurrentVersion);
            Assert.Null(outsider.CurrentStatus);

            var stale = Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, Accept, TaskMaster, 1, StatusOffered, Now));
            Assert.Equal(NegotiationError.StaleWrite, stale.Error);
            Assert.Equal(2, stale.CurrentVersion);
            Assert.Equal(StatusOffered, stale.CurrentStatus);
            Assert.Equal(NegotiationError.ValidationFailed, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, Accept, TaskMaster, 0, StatusOffered, Now)).Error);
        }

        [Fact]
        public void RevisionCapDoesNotPreventAcceptingCurrentTerms()
        {
            var negotiation = InState(StatusCountered, version: MaxOfferRevisions);

            Assert.Equal(NegotiationError.OfferLimitReached, Assert.Throws<NegotiationDomainException>(
                () => NegotiationTransitionRules.Evaluate(negotiation, ReviseOffer, Requester,
                    MaxOfferRevisions, StatusCountered, Now)).Error);
            Assert.Equal(StatusAgreed,
                NegotiationTransitionRules.Evaluate(negotiation, Accept, Requester,
                    MaxOfferRevisions, StatusCountered, Now).NewStatus);
        }

        [Fact]
        public void SlotLossDoesNotPreventDeclineOrCancellation()
        {
            var currentOffer = InState(StatusOffered);

            var acceptance = NegotiationTransitionRules.Evaluate(currentOffer, Accept, TaskMaster, 2, StatusOffered, Now);
            Assert.Equal(NegotiationError.SlotUnavailable,
                Assert.Throws<NegotiationDomainException>(() => acceptance.EnsureSlotAvailable(false)).Error);
            acceptance.EnsureSlotAvailable(true);

            var decline = NegotiationTransitionRules.Evaluate(currentOffer, Decline, TaskMaster, 2, StatusOffered, Now);
            decline.EnsureSlotAvailable(false);
            Assert.Equal(StatusDeclined, decline.NewStatus);
            var cancel = NegotiationTransitionRules.Evaluate(currentOffer, Cancel, Requester, 2, StatusOffered, Now);
            cancel.EnsureSlotAvailable(false);
            Assert.Equal(StatusCancelled, cancel.NewStatus);
        }

        [Fact]
        public void CancelRejectsTheClientsOfferedStatusAfterAcceptanceAtTheSameVersion()
        {
            var agreement = InState(StatusAgreed);

            var error = Assert.Throws<NegotiationDomainException>(() =>
                NegotiationTransitionRules.Evaluate(agreement, Cancel, Requester, 2, StatusOffered, Now));

            Assert.Equal(NegotiationError.StaleWrite, error.Error);
            Assert.Equal(2, error.CurrentVersion);
            Assert.Equal(StatusAgreed, error.CurrentStatus);
            Assert.Equal(StatusCancelled,
                NegotiationTransitionRules.Evaluate(agreement, Cancel, Requester, 2, StatusAgreed, Now).NewStatus);
        }

        [Theory]
        [InlineData(1, StatusAgreed)]
        [InlineData(2, StatusOffered)]
        [InlineData(1, StatusOffered)]
        public void ExpirationRejectsEitherStaleVersionOrStatus(int expectedVersion, string expectedStatus)
        {
            var agreement = InState(StatusAgreed, expiresAt: Now);

            var error = Assert.Throws<NegotiationDomainException>(() =>
                NegotiationTransitionRules.EvaluateExpiration(agreement, expectedVersion, expectedStatus, Now));

            Assert.Equal(NegotiationError.StaleWrite, error.Error);
            Assert.Equal(2, error.CurrentVersion);
            Assert.Equal(StatusAgreed, error.CurrentStatus);
        }

        [Theory]
        [InlineData("Alice", Cancel)]
        [InlineData(" alice", Cancel)]
        [InlineData("alice ", Cancel)]
        [InlineData("Bob", Accept)]
        [InlineData(" bob ", Accept)]
        [InlineData("", Accept)]
        [InlineData(null, Accept)]
        public void ParticipantNamesMustMatchExactly(string? caller, NegotiationAction action)
        {
            var error = Assert.Throws<NegotiationDomainException>(() =>
                NegotiationTransitionRules.Evaluate(InState(StatusOffered), action, caller, 2, StatusOffered, Now));

            Assert.Equal(NegotiationError.UnauthorizedParticipant, error.Error);
            Assert.Null(error.CurrentVersion);
            Assert.Null(error.CurrentStatus);
        }

        [Theory]
        [InlineData(StatusOffered, Accept, TaskMaster)]
        [InlineData(StatusCountered, Accept, Requester)]
        [InlineData(StatusOffered, CounterOffer, TaskMaster)]
        [InlineData(StatusCountered, ReviseOffer, Requester)]
        [InlineData(StatusOffered, Decline, TaskMaster)]
        [InlineData(StatusCountered, Decline, Requester)]
        [InlineData(StatusOffered, Cancel, Requester)]
        [InlineData(StatusCountered, Cancel, Requester)]
        [InlineData(StatusAgreed, Cancel, Requester)]
        [InlineData(StatusDraft, Cancel, Requester)]
        [InlineData(StatusAwaitingRequesterApproval, Cancel, Requester)]
        [InlineData(StatusDraft, RequestApproval, Requester)]
        public void ExpiredNegotiationsRejectParticipantActions(string status, NegotiationAction action, string caller)
        {
            foreach (var expiry in new[] { Now, Now.AddTicks(-1) })
            {
                var error = Assert.Throws<NegotiationDomainException>(() =>
                    NegotiationTransitionRules.Evaluate(InState(status, expiresAt: expiry), action, caller, 2, status, Now));

                Assert.Equal(NegotiationError.OfferExpired, error.Error);
            }
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(0)]
        [InlineData(1)]
        public void SendingAnApprovedDraftRequiresANewExpirationRegardlessOfDraftExpiry(int expiryOffsetHours)
        {
            var negotiation = InState(StatusAwaitingRequesterApproval, expiresAt: Now.AddHours(expiryOffsetHours));

            var transition = NegotiationTransitionRules.Evaluate(
                negotiation, SendOffer, Requester, 2, StatusAwaitingRequesterApproval, Now);

            Assert.Equal(StatusOffered, transition.NewStatus);
            Assert.True(transition.ResetsExpiration);
            Assert.True(transition.RequiresAvailabilityCheck);
            Assert.False(transition.AppendsOffer);
            Assert.Equal(Now.AddHours(expiryOffsetHours), negotiation.ExpiresAt);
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
