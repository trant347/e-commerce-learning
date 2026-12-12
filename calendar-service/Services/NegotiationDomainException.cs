namespace calendar_service.Services
{
    public enum NegotiationError
    {
        InvalidTransition,
        UnauthorizedParticipant,
        StaleWrite,
        ValidationFailed,
        SlotUnavailable
    }

    public sealed class NegotiationDomainException : InvalidOperationException
    {
        public NegotiationDomainException(NegotiationError error, string message, int? currentVersion = null)
            : base(message)
        {
            Error = error;
            CurrentVersion = currentVersion;
        }

        public NegotiationError Error { get; }
        public int? CurrentVersion { get; }
    }
}
