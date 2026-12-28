namespace calendar_service.Auth;

public sealed class ApprovedCancellation
{
    internal const string Operation = "cancel_negotiation";
    internal const string Scope = "calendar:negotiations:cancel";

    internal ApprovedCancellation(
        string actor, string actionId, string negotiationId, int expectedOfferVersion,
        string expectedStatus, DateTime expiresAtUtc, string? agentRunId)
    {
        Actor = actor;
        ActionId = actionId;
        NegotiationId = negotiationId;
        ExpectedOfferVersion = expectedOfferVersion;
        ExpectedStatus = expectedStatus;
        ExpiresAtUtc = expiresAtUtc;
        AgentRunId = agentRunId;
    }

    public string Actor { get; }
    public string ActionId { get; }
    public string NegotiationId { get; }
    public int ExpectedOfferVersion { get; }
    public string ExpectedStatus { get; }
    public DateTime ExpiresAtUtc { get; }
    internal string? AgentRunId { get; }
}
