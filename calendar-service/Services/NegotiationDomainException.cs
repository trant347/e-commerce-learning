namespace calendar_service.Services
{
    public enum NegotiationError
    {
        InvalidTransition,
        UnauthorizedParticipant,
        StaleWrite,
        ValidationFailed,
        SlotUnavailable,
        OfferLimitReached,
        OfferExpired,
        NotFound,
        ActionIdReused,
        ApprovalExpired
    }

    public sealed class NegotiationDomainException : InvalidOperationException
    {
        public NegotiationDomainException(
            NegotiationError error, string message, int? currentVersion = null, string? currentStatus = null)
            : base(message)
        {
            Error = error;
            CurrentVersion = currentVersion;
            CurrentStatus = currentStatus;
        }

        public NegotiationError Error { get; }
        public int? CurrentVersion { get; }
        public string? CurrentStatus { get; }
    }
}
