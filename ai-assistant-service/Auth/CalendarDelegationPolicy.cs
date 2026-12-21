using ai_assistant_service.Services.Tools;

namespace ai_assistant_service.Auth;

internal static class CalendarDelegationPolicy
{
    internal const string BookingsReadScope = "calendar:bookings:read";
    internal const string BookingsAdminReadScope = "calendar:bookings:read:admin";
    internal const string AvailabilityReadScope = "calendar:availability:read";
    internal const string NegotiationsReadScope = "calendar:negotiations:read";
    internal const string CancelNegotiationTool = "cancel_negotiation";

    internal static string? RequiredScope(string toolName) =>
        toolName switch
        {
            "get_booking" or "list_my_bookings" => BookingsReadScope,
            "get_taskmaster_availability" => AvailabilityReadScope,
            "get_negotiation" or "list_my_negotiations" => NegotiationsReadScope,
            _ => null
        };

    internal static string? GetAuthorizedScope(string toolName, ToolExecutionContext executionContext)
    {
        var requiredScope = RequiredScope(toolName);
        return executionContext.IsFromValidatedMarketplaceLogin && requiredScope is not null
            && executionContext.AuthorizedScopes.Contains(requiredScope, StringComparer.Ordinal)
            ? requiredScope
            : null;
    }
}
