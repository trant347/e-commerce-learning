using ai_assistant_service.Services.Tools;

namespace ai_assistant_service.Auth;

internal static class CalendarDelegationPolicy
{
    internal const string BookingsReadScope = "calendar:bookings:read";

    internal static string? GetAuthorizedScope(string toolName, ToolExecutionContext executionContext)
    {
        return executionContext.IsFromValidatedMarketplaceLogin
            && (toolName is "get_booking" or "list_my_bookings")
            && executionContext.AuthorizedScopes.Contains(BookingsReadScope, StringComparer.Ordinal)
            ? BookingsReadScope
            : null;
    }
}
