using calendar_service.Model;
using calendar_service.Services.Clients;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;

namespace calendar_service.Services.Implementation
{
    public sealed class NegotiationService(
        INegotiationRepository repository,
        ITaskMasterApiClient taskMasters,
        IBookingService bookings,
        TimeProvider timeProvider) : INegotiationService
    {
        public const int MaxMessageLength = 1000;
        public static readonly IReadOnlySet<string> SupportedCurrencies =
            new HashSet<string>(StringComparer.Ordinal) { "USD" };

        public async Task<Negotiation> StartDraftAsync(
            string? callerUsername, string? bearerToken, StartNegotiationRequest request,
            CancellationToken cancellationToken = default)
        {
            var requester = RequireCaller(callerUsername);
            ArgumentNullException.ThrowIfNull(request);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var message = Validate(request, now);

            var taskMaster = await taskMasters.GetByIdAsync(request.TaskMasterId, bearerToken, cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "TaskMaster could not be found.");
            var owner = taskMaster.OwnerUsername;
            if (string.IsNullOrWhiteSpace(owner))
                throw Invalid("This TaskMaster does not have an owner and cannot be hired.");
            if (string.Equals(owner, requester, StringComparison.OrdinalIgnoreCase))
                throw Invalid("You cannot negotiate with your own TaskMaster profile.");

            // Pending direct bookings and other open negotiations do not occupy the slot.
            var occupied = await bookings.GetOccupiedBookingsAsync(
                request.TaskMasterId, request.SlotStartUtc, request.SlotStartUtc.AddHours(request.DurationHours),
                cancellationToken);
            if (occupied.Count > 0)
                throw new NegotiationDomainException(NegotiationError.SlotUnavailable,
                    "The proposed slot is no longer available.");

            var offer = new OfferRevision
            {
                OfferId = Guid.NewGuid().ToString(),
                Version = 1,
                ProposedBy = OfferRevision.ProposedByRequester,
                SlotStart = request.SlotStartUtc,
                DurationHours = request.DurationHours,
                RatePerHour = request.RatePerHour,
                Currency = request.Currency,
                Message = message,
                CreatedAt = now,
                ExpiresAt = request.ExpiresAtUtc
            };
            var negotiation = new Negotiation
            {
                RequesterUsername = requester,
                TaskMasterId = request.TaskMasterId,
                TaskMasterUsername = owner,
                Status = Negotiation.StatusDraft,
                CurrentOfferVersion = offer.Version,
                CurrentOfferId = offer.OfferId,
                Offers = new[] { offer },
                ExpiresAt = offer.ExpiresAt,
                CreatedAt = now,
                UpdatedAt = now
            };

            await repository.CreateAsync(negotiation, cancellationToken);
            return negotiation;
        }

        public async Task<Negotiation> GetAsync(
            string id, string? callerUsername, CancellationToken cancellationToken = default)
        {
            var caller = RequireCaller(callerUsername);
            var negotiation = await repository.GetByIdAsync(id, cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");

            if (!string.Equals(caller, negotiation.RequesterUsername, StringComparison.Ordinal)
                && !string.Equals(caller, negotiation.TaskMasterUsername, StringComparison.Ordinal))
                throw Unauthorized();

            return negotiation;
        }

        public Task<List<Negotiation>> ListForRequesterAsync(
            string? callerUsername, CancellationToken cancellationToken = default) =>
            repository.ListForRequesterAsync(RequireCaller(callerUsername), cancellationToken);

        public Task<List<Negotiation>> ListForTaskMasterAsync(
            string? callerUsername, CancellationToken cancellationToken = default) =>
            repository.ListForTaskMasterAsync(RequireCaller(callerUsername), cancellationToken);

        private static string? Validate(StartNegotiationRequest request, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(request.TaskMasterId) || request.TaskMasterId != request.TaskMasterId.Trim())
                throw Invalid("A valid TaskMaster ID is required.");
            if (request.SlotStartUtc.Kind != DateTimeKind.Utc || request.ExpiresAtUtc.Kind != DateTimeKind.Utc)
                throw Invalid("Slot start and expiration must be UTC times.");
            if (request.SlotStartUtc.Ticks % TimeSpan.TicksPerHour != 0)
                throw Invalid("Slot start must be on the hour.");
            if (request.SlotStartUtc <= now)
                throw Invalid("Slot must be in the future.");
            if (request.DurationHours < 1 || request.DurationHours > Booking.MaxDurationHours)
                throw Invalid($"Duration must be between 1 and {Booking.MaxDurationHours} hours.");
            if (request.RatePerHour <= 0 || decimal.Round(request.RatePerHour, 2) != request.RatePerHour)
                throw Invalid("Rate per hour must be positive with at most two decimal places.");
            if (request.Currency is null || !SupportedCurrencies.Contains(request.Currency))
                throw Invalid("Currency must be a supported uppercase three-letter code.");
            if (request.ExpiresAtUtc <= now || request.ExpiresAtUtc > request.SlotStartUtc)
                throw Invalid("Offer expiration must be in the future and no later than the slot start.");

            var message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim();
            if (message?.Length > MaxMessageLength)
                throw Invalid($"Message must be at most {MaxMessageLength} characters.");
            return message;
        }

        private static string RequireCaller(string? callerUsername) =>
            string.IsNullOrWhiteSpace(callerUsername) ? throw Unauthorized() : callerUsername;

        private static NegotiationDomainException Invalid(string message) =>
            new(NegotiationError.ValidationFailed, message);

        private static NegotiationDomainException Unauthorized() =>
            new(NegotiationError.UnauthorizedParticipant, "The caller is not authorized for this negotiation.");
    }
}
