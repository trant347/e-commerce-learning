using calendar_service.Model;
using calendar_service.Services;
using calendar_service.Services.Clients;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using Moq;
using Xunit;

namespace calendar_service.Tests
{
    public class NegotiationServiceTests
    {
        private const string Requester = "alice";
        private const string Owner = "bob";
        private const string TaskMasterId = "tm-1";
        private static readonly DateTime Now = new(2026, 1, 1, 12, 30, 0, DateTimeKind.Utc);
        private static readonly DateTime Slot = new(2026, 1, 3, 9, 0, 0, DateTimeKind.Utc);

        private readonly Mock<INegotiationRepository> _repository = new();
        private readonly Mock<ITaskMasterApiClient> _taskMasters = new();
        private readonly Mock<IBookingService> _bookings = new();
        private readonly NegotiationService _service;

        public NegotiationServiceTests()
        {
            _taskMasters.Setup(c => c.GetForNegotiationAsync(TaskMasterId, "token", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TaskMasterLookup { Id = TaskMasterId, OwnerUsername = Owner });
            _bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking>());
            _service = new NegotiationService(_repository.Object, _taskMasters.Object, _bookings.Object, new FixedClock());
        }

        [Fact]
        public async Task StartDraft_PersistsDraftWithImmutableInitialOfferFromTrustedIdentities()
        {
            Negotiation? stored = null;
            _repository.Setup(r => r.CreateAsync(It.IsAny<Negotiation>(), It.IsAny<CancellationToken>()))
                .Callback<Negotiation, CancellationToken>((n, _) => stored = n);

            var result = await _service.StartDraftAsync(Requester, "token", Request() with { Message = "  Bring tools  " });

            Assert.Same(stored, result);
            Assert.Equal(Negotiation.StatusDraft, result.Status);
            Assert.Equal((Requester, Owner, TaskMasterId), (result.RequesterUsername, result.TaskMasterUsername, result.TaskMasterId));
            var offer = Assert.Single(result.Offers);
            Assert.Equal((1, offer.OfferId, offer.ExpiresAt), (result.CurrentOfferVersion, result.CurrentOfferId, result.ExpiresAt));
            Assert.Equal(new OfferRevision
            {
                OfferId = offer.OfferId,
                Version = 1,
                ProposedBy = OfferRevision.ProposedByRequester,
                SlotStart = Slot,
                DurationHours = 3,
                RatePerHour = 42.50m,
                Currency = "USD",
                Message = "Bring tools",
                CreatedAt = Now,
                ExpiresAt = Slot.AddHours(-1)
            }, offer);
            Assert.Equal((Now, Now), (result.CreatedAt, result.UpdatedAt));
            _bookings.Verify(b => b.GetOccupiedBookingsAsync(TaskMasterId, Slot, Slot.AddHours(3), It.IsAny<CancellationToken>()));
        }

        [Fact]
        public async Task StartDraft_RejectsOccupiedSlotWithoutPersisting()
        {
            _bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    TaskMasterId, Slot, Slot.AddHours(3), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking> { new() { Status = Booking.StatusAccepted } });

            await AssertError(NegotiationError.SlotUnavailable, () => _service.StartDraftAsync(Requester, "token", Request()));
            AssertNotCreated();
        }

        public static TheoryData<StartNegotiationRequest> InvalidRequests => new()
        {
            Request() with { TaskMasterId = " " },
            Request() with { TaskMasterId = " tm-1" },
            Request() with { SlotStartUtc = DateTime.SpecifyKind(Slot, DateTimeKind.Unspecified) },
            Request() with { ExpiresAtUtc = DateTime.SpecifyKind(Slot.AddHours(-1), DateTimeKind.Local) },
            Request() with { SlotStartUtc = Slot.AddMinutes(30) },
            Request() with { SlotStartUtc = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), ExpiresAtUtc = Now.AddMinutes(-10) },
            Request() with { DurationHours = 0 },
            Request() with { DurationHours = Booking.MaxDurationHours + 1 },
            Request() with { RatePerHour = 0m },
            Request() with { RatePerHour = 10.005m },
            Request() with { Currency = "usd" },
            Request() with { Currency = "EUR" },
            Request() with { Currency = null! },
            Request() with { ExpiresAtUtc = Now },
            Request() with { ExpiresAtUtc = Slot.AddTicks(1) },
            Request() with { Message = new string('x', NegotiationService.MaxMessageLength + 1) }
        };

        [Theory]
        [MemberData(nameof(InvalidRequests))]
        public async Task StartDraft_RejectsInvalidStructuredTermsBeforeExternalLookups(StartNegotiationRequest request)
        {
            await AssertError(NegotiationError.ValidationFailed, () => _service.StartDraftAsync(Requester, "token", request));
            _taskMasters.VerifyNoOtherCalls();
            _bookings.VerifyNoOtherCalls();
            AssertNotCreated();
        }

        [Theory]
        [InlineData(null, NegotiationError.NotFound)]
        [InlineData("", NegotiationError.ValidationFailed)]
        [InlineData(Requester, NegotiationError.ValidationFailed)]
        [InlineData("ALICE", NegotiationError.ValidationFailed)]
        public async Task StartDraft_RequiresAnotherAuthoritativeOwner(string? owner, NegotiationError expected)
        {
            _taskMasters.Setup(c => c.GetForNegotiationAsync(TaskMasterId, "token", It.IsAny<CancellationToken>()))
                .ReturnsAsync(owner is null ? null : new TaskMasterLookup { Id = TaskMasterId, OwnerUsername = owner });

            await AssertError(expected, () => _service.StartDraftAsync(Requester, "token", Request()));
            _bookings.VerifyNoOtherCalls();
            AssertNotCreated();
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ")]
        public async Task StartDraft_RequiresTrustedCaller(string? caller)
        {
            await AssertError(NegotiationError.UnauthorizedParticipant, () => _service.StartDraftAsync(caller, "token", Request()));
            _taskMasters.VerifyNoOtherCalls();
            AssertNotCreated();
        }

        [Theory]
        [InlineData(Requester)]
        [InlineData(Owner)]
        public async Task Get_ReturnsNegotiationToExactParticipants(string caller)
        {
            var negotiation = Existing();
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);

            Assert.Same(negotiation, await _service.GetAsync(negotiation.Id, caller));
        }

        [Theory]
        [InlineData("mallory")]
        [InlineData("Alice")]
        [InlineData(" bob")]
        [InlineData(null)]
        public async Task Get_RejectsOutsidersAndInexactParticipantNames(string? caller)
        {
            var negotiation = Existing();
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);

            await AssertError(NegotiationError.UnauthorizedParticipant, () => _service.GetAsync(negotiation.Id, caller));
        }

        [Fact]
        public async Task Get_ReportsMissingNegotiation()
        {
            await AssertError(NegotiationError.NotFound, () => _service.GetAsync("missing", Requester));
        }

        [Fact]
        public async Task Lists_AreScopedToTheTrustedCallerRole()
        {
            var asRequester = new List<Negotiation> { Existing() };
            var asTaskMaster = new List<Negotiation>();
            _repository.Setup(r => r.ListForRequesterAsync(Requester, It.IsAny<CancellationToken>())).ReturnsAsync(asRequester);
            _repository.Setup(r => r.ListForTaskMasterAsync(Requester, It.IsAny<CancellationToken>())).ReturnsAsync(asTaskMaster);

            Assert.Same(asRequester, await _service.ListForRequesterAsync(Requester));
            Assert.Same(asTaskMaster, await _service.ListForTaskMasterAsync(Requester));
            await AssertError(NegotiationError.UnauthorizedParticipant, () => _service.ListForRequesterAsync(""));
            await AssertError(NegotiationError.UnauthorizedParticipant, () => _service.ListForTaskMasterAsync(null));
        }

        private static StartNegotiationRequest Request() =>
            new(TaskMasterId, Slot, 3, 42.50m, "USD", Slot.AddHours(-1));

        private static readonly DateTime NewSlot = Slot.AddDays(1);

        public static TheoryData<string, int, string, string, string, string> Proposals => new()
        {
            { Negotiation.StatusOffered, 1, Owner, nameof(NegotiationService.CounterOfferAsync), OfferRevision.ProposedByTaskMaster, Negotiation.StatusCountered },
            { Negotiation.StatusCountered, 2, Requester, nameof(NegotiationService.ReviseOfferAsync), OfferRevision.ProposedByRequester, Negotiation.StatusOffered },
            { Negotiation.StatusOffered, 5, Owner, nameof(NegotiationService.CounterOfferAsync), OfferRevision.ProposedByTaskMaster, Negotiation.StatusCountered }
        };

        [Theory]
        [MemberData(nameof(Proposals))]
        public async Task Propose_AppendsAttributedRevisionAfterFreshAvailabilityCheck(
            string status, int version, string caller, string method, string proposedBy, string newStatus)
        {
            var negotiation = Open(status, version);
            OfferRevision? appended = null;
            var updated = new Negotiation();
            _repository.Setup(r => r.TryAppendOfferAsync(
                    negotiation.Id, version, status, It.IsAny<OfferRevision>(), newStatus, It.IsAny<CancellationToken>()))
                .Callback<string, int, string, OfferRevision, string, CancellationToken>((_, _, _, offer, _, _) => appended = offer)
                .ReturnsAsync(updated);

            var result = await Propose(method, negotiation, caller, version, status, Proposal() with { Message = " Counter " });

            Assert.Same(updated, result);
            Assert.NotNull(appended);
            Assert.NotEqual(negotiation.CurrentOfferId, appended.OfferId);
            Assert.Equal(new OfferRevision
            {
                OfferId = appended.OfferId,
                Version = version + 1,
                ProposedBy = proposedBy,
                SlotStart = NewSlot,
                DurationHours = 4,
                RatePerHour = 55.25m,
                Currency = "USD",
                Message = "Counter",
                CreatedAt = Now,
                ExpiresAt = NewSlot.AddHours(-2)
            }, appended);
            _bookings.Verify(b => b.GetOccupiedBookingsAsync(TaskMasterId, NewSlot, NewSlot.AddHours(4), It.IsAny<CancellationToken>()));
        }

        [Theory]
        [InlineData(Negotiation.StatusOffered, Requester, nameof(NegotiationService.CounterOfferAsync))]
        [InlineData(Negotiation.StatusCountered, Owner, nameof(NegotiationService.ReviseOfferAsync))]
        [InlineData(Negotiation.StatusOffered, "mallory", nameof(NegotiationService.CounterOfferAsync))]
        [InlineData(Negotiation.StatusCountered, "Alice", nameof(NegotiationService.ReviseOfferAsync))]
        public async Task Propose_RejectsWrongSideAndOutsidersWithoutDisclosingState(string status, string caller, string method)
        {
            var negotiation = Open(status, 2);

            var error = await AssertProposeError(NegotiationError.UnauthorizedParticipant,
                () => Propose(method, negotiation, caller, 2, status, Proposal()));
            Assert.Null(error.CurrentVersion);
            Assert.Null(error.CurrentStatus);
            AssertNotAppended();
        }

        [Theory]
        [InlineData(1, Negotiation.StatusOffered)]
        [InlineData(2, Negotiation.StatusCountered)]
        public async Task Propose_RejectsStaleExpectedVersionOrStatusBeforeAvailability(int expectedVersion, string expectedStatus)
        {
            var negotiation = Open(Negotiation.StatusOffered, 2);

            var error = await AssertProposeError(NegotiationError.StaleWrite,
                () => Propose(nameof(NegotiationService.CounterOfferAsync), negotiation, Owner, expectedVersion, expectedStatus, Proposal()));
            Assert.Equal((2, Negotiation.StatusOffered), (error.CurrentVersion, error.CurrentStatus));
            _bookings.VerifyNoOtherCalls();
            AssertNotAppended();
        }

        [Fact]
        public async Task Propose_LostAtomicAppendRaceReturnsLatestStateToParticipant()
        {
            var negotiation = Open(Negotiation.StatusOffered, 1);
            _repository.SetupSequence(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(negotiation)
                .ReturnsAsync(Open(Negotiation.StatusAgreed, 1));

            var error = await AssertProposeError(NegotiationError.StaleWrite,
                () => _service.CounterOfferAsync(negotiation.Id, Owner, 1, Negotiation.StatusOffered, Proposal()));

            Assert.Equal((1, Negotiation.StatusAgreed), (error.CurrentVersion, error.CurrentStatus));
        }

        [Fact]
        public async Task Propose_RejectsSeventhRevisionWithoutAppending()
        {
            var negotiation = Open(Negotiation.StatusCountered, Negotiation.MaxOfferRevisions);

            await AssertProposeError(NegotiationError.OfferLimitReached, () => Propose(
                nameof(NegotiationService.ReviseOfferAsync), negotiation, Requester,
                Negotiation.MaxOfferRevisions, Negotiation.StatusCountered, Proposal()));
            AssertNotAppended();
        }

        [Fact]
        public async Task Propose_RejectsExpiredCurrentOffer()
        {
            var negotiation = Open(Negotiation.StatusOffered, 1, expiresAt: Now);

            await AssertProposeError(NegotiationError.OfferExpired, () => Propose(
                nameof(NegotiationService.CounterOfferAsync), negotiation, Owner, 1, Negotiation.StatusOffered, Proposal()));
            AssertNotAppended();
        }

        [Theory]
        [InlineData(Requester, nameof(NegotiationService.ReviseOfferAsync))]
        [InlineData(Owner, nameof(NegotiationService.CounterOfferAsync))]
        public async Task Propose_CannotReviseAgreedTerms(string caller, string method)
        {
            var negotiation = Open(Negotiation.StatusAgreed, 2);

            await AssertProposeError(NegotiationError.InvalidTransition,
                () => Propose(method, negotiation, caller, 2, Negotiation.StatusAgreed, Proposal()));
            AssertNotAppended();
        }

        [Fact]
        public async Task Propose_RejectsOccupiedSlotWithoutAppending()
        {
            var negotiation = Open(Negotiation.StatusOffered, 1);
            _bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    TaskMasterId, NewSlot, NewSlot.AddHours(4), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking> { new() { Status = Booking.StatusInProgress } });

            await AssertProposeError(NegotiationError.SlotUnavailable, () => Propose(
                nameof(NegotiationService.CounterOfferAsync), negotiation, Owner, 1, Negotiation.StatusOffered, Proposal()));
            AssertNotAppended();
        }

        [Fact]
        public async Task Propose_CannotChangeTheNegotiationCurrency()
        {
            var negotiation = Open(Negotiation.StatusOffered, 1, currency: "EUR");

            await AssertProposeError(NegotiationError.ValidationFailed, () => Propose(
                nameof(NegotiationService.CounterOfferAsync), negotiation, Owner, 1, Negotiation.StatusOffered, Proposal()));
            _bookings.VerifyNoOtherCalls();
            AssertNotAppended();
        }

        public static TheoryData<ProposeOfferRequest> InvalidProposals => new()
        {
            Proposal() with { SlotStartUtc = DateTime.SpecifyKind(NewSlot, DateTimeKind.Unspecified) },
            Proposal() with { SlotStartUtc = NewSlot.AddMinutes(15) },
            Proposal() with { DurationHours = 0 },
            Proposal() with { RatePerHour = -1m },
            Proposal() with { Currency = "usd" },
            Proposal() with { ExpiresAtUtc = NewSlot.AddHours(1) },
            Proposal() with { Message = new string('x', NegotiationService.MaxMessageLength + 1) }
        };

        [Theory]
        [MemberData(nameof(InvalidProposals))]
        public async Task Propose_RejectsInvalidTermsBeforeLoading(ProposeOfferRequest request)
        {
            await AssertProposeError(NegotiationError.ValidationFailed,
                () => _service.CounterOfferAsync("id", Owner, 1, Negotiation.StatusOffered, request));
            _repository.VerifyNoOtherCalls();
            _bookings.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(null, "")]
        [InlineData(Owner, " ")]
        public async Task Propose_RequiresTrustedCallerAndExpectedStatus(string? caller, string expectedStatus)
        {
            await Assert.ThrowsAsync<NegotiationDomainException>(
                () => _service.CounterOfferAsync("id", caller, 1, expectedStatus, Proposal()));
            _repository.VerifyNoOtherCalls();
        }

        public static TheoryData<string, string, int, string, string, bool> Responses => new()
        {
            { nameof(NegotiationService.AcceptAsync), Negotiation.StatusOffered, 1, Owner, Negotiation.StatusAgreed, true },
            { nameof(NegotiationService.AcceptAsync), Negotiation.StatusCountered, 2, Requester, Negotiation.StatusAgreed, true },
            { nameof(NegotiationService.AcceptAsync), Negotiation.StatusCountered, Negotiation.MaxOfferRevisions, Requester, Negotiation.StatusAgreed, true },
            { nameof(NegotiationService.DeclineAsync), Negotiation.StatusOffered, 1, Owner, Negotiation.StatusDeclined, false },
            { nameof(NegotiationService.DeclineAsync), Negotiation.StatusCountered, Negotiation.MaxOfferRevisions, Requester, Negotiation.StatusDeclined, false },
            { nameof(NegotiationService.CancelAsync), Negotiation.StatusDraft, 1, Requester, Negotiation.StatusCancelled, false },
            { nameof(NegotiationService.CancelAsync), Negotiation.StatusAwaitingRequesterApproval, 1, Requester, Negotiation.StatusCancelled, false },
            { nameof(NegotiationService.CancelAsync), Negotiation.StatusOffered, 3, Requester, Negotiation.StatusCancelled, false },
            { nameof(NegotiationService.CancelAsync), Negotiation.StatusCountered, 2, Requester, Negotiation.StatusCancelled, false },
            { nameof(NegotiationService.CancelAsync), Negotiation.StatusAgreed, 2, Requester, Negotiation.StatusCancelled, false },
            { nameof(NegotiationService.RequestApprovalAsync), Negotiation.StatusDraft, 1, Requester, Negotiation.StatusAwaitingRequesterApproval, false }
        };

        [Theory]
        [MemberData(nameof(Responses))]
        public async Task Respond_ChangesOnlyStatusUnderExpectedStateAndChecksAvailabilityOnlyWhenRequired(
            string method, string status, int version, string caller, string newStatus, bool checksAvailability)
        {
            var negotiation = Open(status, version);
            var updated = new Negotiation();
            _repository.Setup(r => r.TryUpdateStatusAsync(
                    negotiation.Id, version, status, newStatus, It.IsAny<CancellationToken>()))
                .ReturnsAsync(updated);

            Assert.Same(updated, await Respond(method, negotiation, caller, version, status));

            _bookings.Verify(b => b.GetOccupiedBookingsAsync(
                    TaskMasterId, Slot, Slot.AddHours(3), It.IsAny<CancellationToken>()),
                checksAvailability ? Times.Once() : Times.Never());
            AssertNotAppended();
        }

        [Fact]
        public async Task Accept_RejectsOccupiedCurrentSlotWithoutWriting()
        {
            var negotiation = Open(Negotiation.StatusOffered, 1);
            OccupySlot();

            await AssertProposeError(NegotiationError.SlotUnavailable, () => Respond(
                nameof(NegotiationService.AcceptAsync), negotiation, Owner, 1, Negotiation.StatusOffered));
            AssertNoStatusWrite();
        }

        [Theory]
        [InlineData(nameof(NegotiationService.DeclineAsync), Owner)]
        [InlineData(nameof(NegotiationService.CancelAsync), Requester)]
        public async Task DeclineAndCancel_IgnoreLostAvailability(string method, string caller)
        {
            var negotiation = Open(Negotiation.StatusOffered, 1);
            OccupySlot();
            _repository.Setup(r => r.TryUpdateStatusAsync(
                    negotiation.Id, 1, Negotiation.StatusOffered, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Negotiation());

            await Respond(method, negotiation, caller, 1, Negotiation.StatusOffered);
            _bookings.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(nameof(NegotiationService.AcceptAsync), Owner)]
        [InlineData(nameof(NegotiationService.DeclineAsync), Owner)]
        [InlineData(nameof(NegotiationService.CancelAsync), Requester)]
        public async Task Respond_RejectsExpiredOfferPendingSystemExpiration(string method, string caller)
        {
            var negotiation = Open(Negotiation.StatusOffered, 1, expiresAt: Now);

            await AssertProposeError(NegotiationError.OfferExpired,
                () => Respond(method, negotiation, caller, 1, Negotiation.StatusOffered));
            _bookings.VerifyNoOtherCalls();
            AssertNoStatusWrite();
        }

        [Theory]
        [InlineData(nameof(NegotiationService.AcceptAsync), Negotiation.StatusOffered, Requester)]
        [InlineData(nameof(NegotiationService.DeclineAsync), Negotiation.StatusCountered, Owner)]
        [InlineData(nameof(NegotiationService.CancelAsync), Negotiation.StatusOffered, Owner)]
        [InlineData(nameof(NegotiationService.AcceptAsync), Negotiation.StatusOffered, "mallory")]
        [InlineData(nameof(NegotiationService.CancelAsync), Negotiation.StatusOffered, "Alice")]
        public async Task Respond_RejectsWrongSideAndOutsidersWithoutDisclosingState(string method, string status, string caller)
        {
            var negotiation = Open(status, 2);

            var error = await AssertProposeError(NegotiationError.UnauthorizedParticipant,
                () => Respond(method, negotiation, caller, 2, status));
            Assert.Null(error.CurrentVersion);
            Assert.Null(error.CurrentStatus);
            AssertNoStatusWrite();
        }

        [Fact]
        public async Task Cancel_RejectsClientsOfferedStatusAfterSameVersionAcceptance()
        {
            var negotiation = Open(Negotiation.StatusAgreed, 2);

            var error = await AssertProposeError(NegotiationError.StaleWrite, () => Respond(
                nameof(NegotiationService.CancelAsync), negotiation, Requester, 2, Negotiation.StatusOffered));
            Assert.Equal((2, Negotiation.StatusAgreed), (error.CurrentVersion, error.CurrentStatus));
            AssertNoStatusWrite();
        }

        [Fact]
        public async Task Respond_LostSameVersionRaceReturnsLatestStateToParticipant()
        {
            var negotiation = Open(Negotiation.StatusOffered, 2);
            _repository.SetupSequence(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(negotiation)
                .ReturnsAsync(Open(Negotiation.StatusAgreed, 2));

            var error = await AssertProposeError(NegotiationError.StaleWrite,
                () => _service.CancelAsync(negotiation.Id, Requester, 2, Negotiation.StatusOffered));

            Assert.Equal((2, Negotiation.StatusAgreed), (error.CurrentVersion, error.CurrentStatus));
        }

        [Fact]
        public async Task Send_SetsOfferedAndFreshExpirationAtomicallyAfterAvailabilityEvenWhenDraftExpired()
        {
            var negotiation = Open(Negotiation.StatusAwaitingRequesterApproval, 1, expiresAt: Now.AddHours(-1));
            var fresh = Slot.AddHours(-2);
            var updated = new Negotiation();
            _repository.Setup(r => r.TryUpdateStatusAndExpirationAsync(
                    negotiation.Id, 1, Negotiation.StatusAwaitingRequesterApproval, Negotiation.StatusOffered,
                    fresh, It.IsAny<CancellationToken>()))
                .ReturnsAsync(updated);

            Assert.Same(updated, await Send(negotiation, Requester, fresh));

            _bookings.Verify(b => b.GetOccupiedBookingsAsync(TaskMasterId, Slot, Slot.AddHours(3), It.IsAny<CancellationToken>()));
            AssertNoStatusWrite();
            AssertNotAppended();
        }

        [Fact]
        public async Task Send_RejectsOccupiedSlotWithoutWriting()
        {
            var negotiation = Open(Negotiation.StatusAwaitingRequesterApproval, 1);
            OccupySlot();

            await AssertProposeError(NegotiationError.SlotUnavailable, () => Send(negotiation, Requester, Slot.AddHours(-2)));
            AssertNoSendWrite();
        }

        public static TheoryData<DateTime> InvalidSendExpirations => new()
        {
            Now,
            DateTime.SpecifyKind(Slot.AddHours(-2), DateTimeKind.Unspecified),
            Slot.AddTicks(1)
        };

        [Theory]
        [MemberData(nameof(InvalidSendExpirations))]
        public async Task Send_RequiresFutureUtcExpirationNoLaterThanSlot(DateTime expiresAt)
        {
            var negotiation = Open(Negotiation.StatusAwaitingRequesterApproval, 1);

            await AssertProposeError(NegotiationError.ValidationFailed, () => Send(negotiation, Requester, expiresAt));
            _bookings.VerifyNoOtherCalls();
            AssertNoSendWrite();
        }

        [Theory]
        [InlineData(Negotiation.StatusDraft, Requester, NegotiationError.InvalidTransition)]
        [InlineData(Negotiation.StatusAwaitingRequesterApproval, Owner, NegotiationError.UnauthorizedParticipant)]
        public async Task Send_RequiresApprovalStateAndRequester(string status, string caller, NegotiationError expected)
        {
            var negotiation = Open(status, 1);

            await AssertProposeError(expected, () => Send(negotiation, caller, Slot.AddHours(-2)));
            AssertNoSendWrite();
        }

        [Fact]
        public async Task RequestApproval_RejectsExpiredDraft()
        {
            var negotiation = Open(Negotiation.StatusDraft, 1, expiresAt: Now);

            await AssertProposeError(NegotiationError.OfferExpired, () => Respond(
                nameof(NegotiationService.RequestApprovalAsync), negotiation, Requester, 1, Negotiation.StatusDraft));
            AssertNoStatusWrite();
        }

        public static TheoryData<string> OpenStatuses => new()
        {
            Negotiation.StatusDraft, Negotiation.StatusAwaitingRequesterApproval, Negotiation.StatusOffered,
            Negotiation.StatusCountered, Negotiation.StatusAgreed
        };

        [Theory]
        [MemberData(nameof(OpenStatuses))]
        public async Task Expire_MarksOpenNegotiationDueAtExactCutoffUnderExpectedState(string status)
        {
            var negotiation = Open(status, 2, expiresAt: Now);
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);
            var updated = new Negotiation();
            _repository.Setup(r => r.TryExpireAsync(negotiation.Id, 2, status, Now, It.IsAny<CancellationToken>()))
                .ReturnsAsync(updated);

            Assert.Same(updated, await _service.ExpireAsync(negotiation.Id, 2, status, Now));
            AssertNoStatusWrite();
            AssertNotAppended();
        }

        [Theory]
        [InlineData(Negotiation.StatusOffered, 1)]
        [InlineData(Negotiation.StatusBookingCreated, 0)]
        [InlineData(Negotiation.StatusDeclined, 0)]
        [InlineData(Negotiation.StatusExpired, 0)]
        [InlineData(Negotiation.StatusCancelled, 0)]
        public async Task Expire_RejectsNotYetDueOrTerminalWithoutWriting(string status, int ticksAfterCutoff)
        {
            var negotiation = Open(status, 2, expiresAt: Now.AddTicks(ticksAfterCutoff));
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);

            await AssertProposeError(NegotiationError.InvalidTransition,
                () => _service.ExpireAsync(negotiation.Id, 2, status, Now));
            AssertNoExpireWrite();
        }

        [Theory]
        [InlineData(1, Negotiation.StatusOffered)]
        [InlineData(2, Negotiation.StatusCountered)]
        public async Task Expire_RejectsStaleSnapshotWithoutWriting(int expectedVersion, string expectedStatus)
        {
            var negotiation = Open(Negotiation.StatusOffered, 2, expiresAt: Now);
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);

            var error = await AssertProposeError(NegotiationError.StaleWrite,
                () => _service.ExpireAsync(negotiation.Id, expectedVersion, expectedStatus, Now));
            Assert.Equal((2, Negotiation.StatusOffered), (error.CurrentVersion, error.CurrentStatus));
            AssertNoExpireWrite();
        }

        [Fact]
        public async Task Expire_LostRaceReportsLatestState()
        {
            var negotiation = Open(Negotiation.StatusAwaitingRequesterApproval, 1, expiresAt: Now);
            _repository.SetupSequence(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(negotiation)
                .ReturnsAsync(Open(Negotiation.StatusOffered, 1));

            var error = await AssertProposeError(NegotiationError.StaleWrite,
                () => _service.ExpireAsync(negotiation.Id, 1, Negotiation.StatusAwaitingRequesterApproval, Now));
            Assert.Equal((1, Negotiation.StatusOffered), (error.CurrentVersion, error.CurrentStatus));
        }

        [Fact]
        public async Task Expire_RequiresUtcCutoffAndExistingNegotiation()
        {
            await AssertProposeError(NegotiationError.ValidationFailed, () => _service.ExpireAsync(
                "id", 1, Negotiation.StatusOffered, DateTime.SpecifyKind(Now, DateTimeKind.Unspecified)));
            _repository.VerifyNoOtherCalls();
            await AssertProposeError(NegotiationError.NotFound,
                () => _service.ExpireAsync("missing", 1, Negotiation.StatusOffered, Now));
            AssertNoExpireWrite();
        }

        private void AssertNoExpireWrite() =>
            _repository.Verify(r => r.TryExpireAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()), Times.Never);

        private Task<Negotiation> Respond(string method, Negotiation negotiation, string caller, int version, string status)
        {
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);
            return method switch
            {
                nameof(NegotiationService.AcceptAsync) => _service.AcceptAsync(negotiation.Id, caller, version, status),
                nameof(NegotiationService.DeclineAsync) => _service.DeclineAsync(negotiation.Id, caller, version, status),
                nameof(NegotiationService.CancelAsync) => _service.CancelAsync(negotiation.Id, caller, version, status),
                _ => _service.RequestApprovalAsync(negotiation.Id, caller, version, status)
            };
        }

        private Task<Negotiation> Send(Negotiation negotiation, string caller, DateTime expiresAt)
        {
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);
            return _service.SendOfferAsync(negotiation.Id, caller, 1, negotiation.Status, expiresAt);
        }

        private void OccupySlot() =>
            _bookings.Setup(b => b.GetOccupiedBookingsAsync(
                    TaskMasterId, Slot, Slot.AddHours(3), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Booking> { new() { Status = Booking.StatusAccepted } });

        private void AssertNoStatusWrite() =>
            _repository.Verify(r => r.TryUpdateStatusAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()), Times.Never);

        private void AssertNoSendWrite() =>
            _repository.Verify(r => r.TryUpdateStatusAndExpirationAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);

        private Task<Negotiation> Propose(
            string method, Negotiation negotiation, string caller, int version, string status, ProposeOfferRequest request)
        {
            _repository.Setup(r => r.GetByIdAsync(negotiation.Id, It.IsAny<CancellationToken>())).ReturnsAsync(negotiation);
            return method == nameof(NegotiationService.CounterOfferAsync)
                ? _service.CounterOfferAsync(negotiation.Id, caller, version, status, request)
                : _service.ReviseOfferAsync(negotiation.Id, caller, version, status, request);
        }

        private static ProposeOfferRequest Proposal() =>
            new(NewSlot, 4, 55.25m, "USD", NewSlot.AddHours(-2));

        private static Negotiation Open(string status, int version, DateTime? expiresAt = null, string currency = "USD")
        {
            var offers = Enumerable.Range(1, version).Select(v => new OfferRevision
            {
                OfferId = $"offer-{v}",
                Version = v,
                ProposedBy = v % 2 == 1 ? OfferRevision.ProposedByRequester : OfferRevision.ProposedByTaskMaster,
                SlotStart = Slot,
                DurationHours = 3,
                RatePerHour = 40m + v,
                Currency = currency,
                CreatedAt = Now.AddHours(-v),
                ExpiresAt = expiresAt ?? Slot.AddHours(-1)
            }).ToArray();
            return new Negotiation
            {
                RequesterUsername = Requester,
                TaskMasterUsername = Owner,
                TaskMasterId = TaskMasterId,
                Status = status,
                CurrentOfferVersion = version,
                CurrentOfferId = offers[^1].OfferId,
                Offers = offers,
                ExpiresAt = offers[^1].ExpiresAt
            };
        }

        private void AssertNotAppended() =>
            _repository.Verify(r => r.TryAppendOfferAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<OfferRevision>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        private static async Task<NegotiationDomainException> AssertProposeError(NegotiationError expected, Func<Task> action)
        {
            var error = await Assert.ThrowsAsync<NegotiationDomainException>(action);
            Assert.Equal(expected, error.Error);
            return error;
        }

        private static Negotiation Existing() => new()
        {
            RequesterUsername = Requester,
            TaskMasterUsername = Owner,
            TaskMasterId = TaskMasterId,
            Status = Negotiation.StatusDraft,
            CurrentOfferVersion = 1
        };

        private void AssertNotCreated() =>
            _repository.Verify(r => r.CreateAsync(It.IsAny<Negotiation>(), It.IsAny<CancellationToken>()), Times.Never);

        private static async Task AssertError(NegotiationError expected, Func<Task> action) =>
            Assert.Equal(expected, (await Assert.ThrowsAsync<NegotiationDomainException>(action)).Error);

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(Now);
        }
    }
}
