using System.Security.Cryptography;
using System.Text.Json;
using calendar_service.Auth;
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

            var taskMaster = await taskMasters.GetForNegotiationAsync(request.TaskMasterId, bearerToken, cancellationToken)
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

        public async Task<Negotiation> GetForTaskMasterAsync(
            string id, string? callerUsername, CancellationToken cancellationToken = default) =>
            await repository.GetForTaskMasterAsync(id, RequireCaller(callerUsername), cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");

        public Task<List<Negotiation>> ListForTaskMasterAsync(
            string? callerUsername, CancellationToken cancellationToken = default) =>
            repository.ListForTaskMasterAsync(RequireCaller(callerUsername), cancellationToken);

        public Task<Negotiation> ReviseOfferAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            ProposeOfferRequest request, CancellationToken cancellationToken = default) =>
            ProposeAsync(id, callerUsername, expectedOfferVersion, expectedStatus, request,
                NegotiationAction.ReviseOffer, OfferRevision.ProposedByRequester, cancellationToken);

        public Task<Negotiation> CounterOfferAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            ProposeOfferRequest request, CancellationToken cancellationToken = default) =>
            ProposeAsync(id, callerUsername, expectedOfferVersion, expectedStatus, request,
                NegotiationAction.CounterOffer, OfferRevision.ProposedByTaskMaster, cancellationToken);

        private async Task<Negotiation> ProposeAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            ProposeOfferRequest request, NegotiationAction action, string proposedBy,
            CancellationToken cancellationToken)
        {
            var caller = RequireCaller(callerUsername);
            ArgumentNullException.ThrowIfNull(request);
            if (string.IsNullOrWhiteSpace(expectedStatus))
                throw Invalid("The expected negotiation status is required.");
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var message = ValidateTerms(
                request.SlotStartUtc, request.DurationHours, request.RatePerHour, request.Currency,
                request.ExpiresAtUtc, request.Message, now);

            var negotiation = await repository.GetByIdAsync(id, cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");
            var transition = NegotiationTransitionRules.Evaluate(
                negotiation, action, caller, expectedOfferVersion, expectedStatus, now);

            var offer = await PrepareRevisionAsync(negotiation, request, transition, proposedBy, message, now,
                cancellationToken);
            var updated = await repository.TryAppendOfferAsync(
                negotiation.Id, expectedOfferVersion, expectedStatus, offer, transition.NewStatus, cancellationToken);
            return updated ?? await ThrowLostRaceAsync(negotiation.Id, cancellationToken);
        }

        private async Task<OfferRevision> PrepareRevisionAsync(
            Negotiation negotiation, ProposeOfferRequest request, NegotiationTransition transition,
            string proposedBy, string? message, DateTime now, CancellationToken cancellationToken)
        {
            var current = GetCurrentOffer(negotiation);
            if (!string.Equals(request.Currency, current.Currency, StringComparison.Ordinal))
                throw Invalid("A revision cannot change the negotiation currency.");

            await EnsureSlotAvailableAsync(negotiation, request.SlotStartUtc, request.DurationHours, transition,
                cancellationToken);

            return new OfferRevision
            {
                OfferId = Guid.NewGuid().ToString(),
                Version = negotiation.CurrentOfferVersion + 1,
                ProposedBy = proposedBy,
                SlotStart = request.SlotStartUtc,
                DurationHours = request.DurationHours,
                RatePerHour = request.RatePerHour,
                Currency = request.Currency,
                Message = message,
                CreatedAt = now,
                ExpiresAt = request.ExpiresAtUtc
            };
        }

        public Task<Negotiation> RequestApprovalAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default) =>
            TransitionAsync(id, callerUsername, expectedOfferVersion, expectedStatus,
                NegotiationAction.RequestApproval, null, cancellationToken);

        public Task<Negotiation> SendOfferAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            DateTime expiresAtUtc, CancellationToken cancellationToken = default) =>
            TransitionAsync(id, callerUsername, expectedOfferVersion, expectedStatus,
                NegotiationAction.SendOffer, expiresAtUtc, cancellationToken);

        public Task<Negotiation> AcceptAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default) =>
            TransitionAsync(id, callerUsername, expectedOfferVersion, expectedStatus,
                NegotiationAction.Accept, null, cancellationToken);

        public Task<Negotiation> DeclineAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default) =>
            TransitionAsync(id, callerUsername, expectedOfferVersion, expectedStatus,
                NegotiationAction.Decline, null, cancellationToken);

        public Task<Negotiation> CancelAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            CancellationToken cancellationToken = default) =>
            TransitionAsync(id, callerUsername, expectedOfferVersion, expectedStatus,
                NegotiationAction.Cancel, null, cancellationToken);

        public async Task<NegotiationActionResult> CancelApprovedAsync(
            ApprovedCancellation approval, CancellationToken cancellationToken)
        {
            EnsureApprovalCurrent(approval.ExpiresAtUtc);
            var negotiation = await LoadOwnedNegotiationAsync(approval.NegotiationId, approval.Actor, cancellationToken);
            // The action ID cannot contain ':', so the last separator unambiguously scopes it to the actor.
            var key = $"{approval.Actor}:{approval.ActionId}";
            var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { operation = ApprovedCancellation.Operation, id = approval.NegotiationId,
                    version = approval.ExpectedOfferVersion, status = approval.ExpectedStatus })));
            var committed = await repository.GetActionReceiptAsync(key, cancellationToken);
            if (committed is not null)
                return ResolveReceipt(approval.NegotiationId, approval.ExpiresAtUtc, fingerprint, committed);

            EnsureApprovalCurrent(approval.ExpiresAtUtc);
            var now = timeProvider.GetUtcNow();
            var transition = NegotiationTransitionRules.Evaluate(negotiation, NegotiationAction.Cancel, approval.Actor,
                approval.ExpectedOfferVersion, approval.ExpectedStatus, now.UtcDateTime);
            var result = new NegotiationActionResult(negotiation.Id, negotiation.CurrentOfferVersion,
                transition.NewStatus, DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()).UtcDateTime);
            committed = await repository.TryCommitApprovedStatusAsync(
                approval.Actor, approval.ExpectedOfferVersion, approval.ExpectedStatus, approval.ExpiresAtUtc,
                new NegotiationActionReceipt(key, fingerprint, result), approval.ActionId, approval.AgentRunId, cancellationToken);
            if (committed is not null)
                return ResolveReceipt(approval.NegotiationId, approval.ExpiresAtUtc, fingerprint, committed);

            var latest = await LoadOwnedNegotiationAsync(approval.NegotiationId, approval.Actor, cancellationToken);
            committed = await repository.GetActionReceiptAsync(key, cancellationToken);
            if (committed is not null)
                return ResolveReceipt(approval.NegotiationId, approval.ExpiresAtUtc, fingerprint, committed);

            EnsureApprovalCurrent(approval.ExpiresAtUtc);
            NegotiationTransitionRules.Evaluate(latest, NegotiationAction.Cancel, approval.Actor,
                approval.ExpectedOfferVersion, approval.ExpectedStatus, timeProvider.GetUtcNow().UtcDateTime);
            throw new NegotiationDomainException(NegotiationError.StaleWrite,
                "The negotiation changed before this action was saved.", latest.CurrentOfferVersion, latest.Status);
        }

        public async Task<NegotiationActionResult> ApplyAuthorizedOfferActionAsync(
            AuthorizedOfferAction authorization, CancellationToken cancellationToken)
        {
            var (actor, id, version, status, expiresAt, fingerprint) = (authorization.Actor,
                authorization.NegotiationId, authorization.ExpectedOfferVersion, authorization.ExpectedStatus,
                authorization.ExpiresAtUtc, authorization.Fingerprint);
            EnsureApprovalCurrent(expiresAt);
            var negotiation = await LoadOwnedNegotiationAsync(id, actor, cancellationToken);
            var key = $"{actor}:{authorization.ActionId}";
            var committed = await repository.GetActionReceiptAsync(key, cancellationToken);
            if (committed is not null)
                return ResolveReceipt(id, expiresAt, fingerprint, committed);

            var now = timeProvider.GetUtcNow();
            EnsureApprovalCurrent(expiresAt);
            var transition = EvaluateAction(negotiation, now.UtcDateTime);
            OfferRevision? revision = null;
            if (authorization.Offer is { } offer)
            {
                var message = ValidateTerms(offer.SlotStartUtc, offer.DurationHours, offer.RatePerHour,
                    offer.Currency, offer.ExpiresAtUtc, offer.Message, now.UtcDateTime);
                revision = await PrepareRevisionAsync(negotiation, offer, transition,
                    OfferRevision.ProposedByRequester, message, now.UtcDateTime, cancellationToken);
            }
            else if (transition.RequiresAvailabilityCheck)
            {
                var current = GetCurrentOffer(negotiation);
                await EnsureSlotAvailableAsync(negotiation, current.SlotStart, current.DurationHours, transition,
                    cancellationToken);
            }

            EnsureApprovalCurrent(expiresAt);
            var result = new NegotiationActionResult(id, revision?.Version ?? version,
                transition.NewStatus, DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()).UtcDateTime);
            var receipt = new NegotiationActionReceipt(key, fingerprint, result);
            committed = authorization.SentOfferExpiresAtUtc is { } sendExpiry
                ? await repository.TryCommitApprovedSendAsync(actor, version, expiresAt, sendExpiry, receipt,
                    authorization.ActionId, authorization.AgentRunId, cancellationToken)
                : await repository.TryCommitAuthorizedOfferActionAsync(actor, version, expiresAt, receipt, revision,
                    authorization.ActionId, authorization.AgentRunId, cancellationToken);
            if (committed is not null)
                return ResolveReceipt(id, expiresAt, fingerprint, committed);

            var latest = await LoadOwnedNegotiationAsync(id, actor, cancellationToken);
            committed = await repository.GetActionReceiptAsync(key, cancellationToken);
            if (committed is not null)
                return ResolveReceipt(id, expiresAt, fingerprint, committed);

            EnsureApprovalCurrent(expiresAt);
            var retryNow = timeProvider.GetUtcNow().UtcDateTime;
            EvaluateAction(latest, retryNow);
            if (revision is not null && revision.ExpiresAt <= retryNow)
                throw new NegotiationDomainException(NegotiationError.OfferExpired, "The replacement offer has expired.");
            throw new NegotiationDomainException(NegotiationError.StaleWrite,
                "The negotiation changed before this action was saved.", latest.CurrentOfferVersion, latest.Status);

            NegotiationTransition EvaluateAction(Negotiation current, DateTime utcNow)
            {
                if (authorization.Action != NegotiationAction.SendOffer
                    && current.CurrentOfferVersion == version && current.Status == status
                    && current.Status != Negotiation.StatusCountered)
                    throw new NegotiationDomainException(NegotiationError.InvalidTransition,
                        "Only a TaskMaster counteroffer can be answered with this action.");
                var evaluated = NegotiationTransitionRules.Evaluate(current, authorization.Action, actor, version, status, utcNow);
                if (authorization.SentOfferExpiresAtUtc is { } expiry
                    && (expiry <= utcNow || expiry > GetCurrentOffer(current).SlotStart))
                    throw Invalid("Offer expiration must be in the future and no later than the slot start.");
                return evaluated;
            }
        }

        private async Task<Negotiation> LoadOwnedNegotiationAsync(
            string id, string actor, CancellationToken cancellationToken) =>
            await repository.GetRequesterNegotiationForActionAsync(id, actor, cancellationToken)
            ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");

        private NegotiationActionResult ResolveReceipt(
            string id, DateTime expiresAtUtc, string fingerprint, NegotiationActionReceipt receipt)
        {
            EnsureApprovalCurrent(expiresAtUtc);
            if (receipt.ArgumentFingerprint != fingerprint || receipt.Result.NegotiationId != id)
                throw new NegotiationDomainException(NegotiationError.ActionIdReused,
                    "This action ID was already used with different arguments.");
            return receipt.Result;
        }

        private void EnsureApprovalCurrent(DateTime expiresAtUtc)
        {
            if (expiresAtUtc <= timeProvider.GetUtcNow().UtcDateTime)
                throw new NegotiationDomainException(NegotiationError.ApprovalExpired, "The action approval has expired.");
        }

        public async Task<Negotiation> ExpireAsync(
            string id, int expectedOfferVersion, string expectedStatus, DateTime cutoffUtc,
            CancellationToken cancellationToken = default)
        {
            if (cutoffUtc.Kind != DateTimeKind.Utc)
                throw Invalid("The expiration cutoff must be a UTC time.");

            var negotiation = await repository.GetByIdAsync(id, cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");
            NegotiationTransitionRules.EvaluateExpiration(negotiation, expectedOfferVersion, expectedStatus, cutoffUtc);

            var updated = await repository.TryExpireAsync(
                negotiation.Id, expectedOfferVersion, expectedStatus, cutoffUtc, cancellationToken);
            return updated ?? await ThrowLostRaceAsync(negotiation.Id, cancellationToken);
        }

        /// <summary>Status-only transitions; offer history and version never change.</summary>
        private async Task<Negotiation> TransitionAsync(
            string id, string? callerUsername, int expectedOfferVersion, string expectedStatus,
            NegotiationAction action, DateTime? newExpiresAtUtc, CancellationToken cancellationToken)
        {
            var caller = RequireCaller(callerUsername);
            if (string.IsNullOrWhiteSpace(expectedStatus))
                throw Invalid("The expected negotiation status is required.");
            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (action == NegotiationAction.SendOffer
                && (newExpiresAtUtc is not { Kind: DateTimeKind.Utc } || newExpiresAtUtc <= now))
                throw Invalid("A sent offer requires a future UTC expiration.");

            var negotiation = await repository.GetByIdAsync(id, cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");
            var transition = NegotiationTransitionRules.Evaluate(
                negotiation, action, caller, expectedOfferVersion, expectedStatus, now);

            var current = GetCurrentOffer(negotiation);
            if (transition.ResetsExpiration && newExpiresAtUtc > current.SlotStart)
                throw Invalid("Offer expiration must be no later than the slot start.");

            if (transition.RequiresAvailabilityCheck)
                await EnsureSlotAvailableAsync(negotiation, current.SlotStart, current.DurationHours, transition,
                    cancellationToken);

            var updated = transition.ResetsExpiration
                ? await repository.TryMarkSentAsync(
                    negotiation.Id, expectedOfferVersion, expectedStatus, newExpiresAtUtc!.Value, cancellationToken)
                : await repository.TryUpdateStatusAsync(
                    negotiation.Id, expectedOfferVersion, expectedStatus, transition.NewStatus, cancellationToken);
            return updated ?? await ThrowLostRaceAsync(negotiation.Id, cancellationToken);
        }

        private static OfferRevision GetCurrentOffer(Negotiation negotiation) =>
            negotiation.Offers.FirstOrDefault(o => o.OfferId == negotiation.CurrentOfferId)
                ?? throw new InvalidOperationException($"Negotiation '{negotiation.Id}' has no current offer.");

        private async Task EnsureSlotAvailableAsync(
            Negotiation negotiation, DateTime slotStart, int durationHours, NegotiationTransition transition,
            CancellationToken cancellationToken)
        {
            // Checked without reserving: pending bookings and other negotiations do not occupy the slot.
            var occupied = await bookings.GetOccupiedBookingsAsync(
                negotiation.TaskMasterId, slotStart, slotStart.AddHours(durationHours), cancellationToken);
            transition.EnsureSlotAvailable(occupied.Count == 0);
        }

        /// <summary>The caller already passed participant authorization; participants are immutable, so it may see the winning state.</summary>
        private async Task<Negotiation> ThrowLostRaceAsync(string id, CancellationToken cancellationToken)
        {
            var latest = await repository.GetByIdAsync(id, cancellationToken)
                ?? throw new NegotiationDomainException(NegotiationError.NotFound, "Negotiation could not be found.");
            throw new NegotiationDomainException(NegotiationError.StaleWrite,
                "The negotiation changed before this action was saved.", latest.CurrentOfferVersion, latest.Status);
        }

        private static string? Validate(StartNegotiationRequest request, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(request.TaskMasterId) || request.TaskMasterId != request.TaskMasterId.Trim())
                throw Invalid("A valid TaskMaster ID is required.");
            return ValidateTerms(
                request.SlotStartUtc, request.DurationHours, request.RatePerHour, request.Currency,
                request.ExpiresAtUtc, request.Message, now);
        }

        private static string? ValidateTerms(
            DateTime slotStartUtc, int durationHours, decimal ratePerHour, string? currency,
            DateTime expiresAtUtc, string? requestMessage, DateTime now)
        {
            if (slotStartUtc.Kind != DateTimeKind.Utc || expiresAtUtc.Kind != DateTimeKind.Utc)
                throw Invalid("Slot start and expiration must be UTC times.");
            if (slotStartUtc.Ticks % TimeSpan.TicksPerHour != 0)
                throw Invalid("Slot start must be on the hour.");
            if (slotStartUtc <= now)
                throw Invalid("Slot must be in the future.");
            if (durationHours < 1 || durationHours > Booking.MaxDurationHours)
                throw Invalid($"Duration must be between 1 and {Booking.MaxDurationHours} hours.");
            if (slotStartUtc > DateTime.MaxValue.AddHours(-durationHours))
                throw Invalid("Slot end is out of range.");
            if (ratePerHour <= 0 || decimal.Round(ratePerHour, 2) != ratePerHour)
                throw Invalid("Rate per hour must be positive with at most two decimal places.");
            if (currency is null || !SupportedCurrencies.Contains(currency))
                throw Invalid("Currency must be a supported uppercase three-letter code.");
            if (expiresAtUtc <= now || expiresAtUtc > slotStartUtc)
                throw Invalid("Offer expiration must be in the future and no later than the slot start.");

            var message = string.IsNullOrWhiteSpace(requestMessage) ? null : requestMessage.Trim();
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
