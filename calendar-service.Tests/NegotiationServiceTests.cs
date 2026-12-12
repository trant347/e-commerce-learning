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
            _taskMasters.Setup(c => c.GetByIdAsync(TaskMasterId, "token", It.IsAny<CancellationToken>()))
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
            _taskMasters.Setup(c => c.GetByIdAsync(TaskMasterId, "token", It.IsAny<CancellationToken>()))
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
