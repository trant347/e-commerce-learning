using System.IdentityModel.Tokens.Jwt;
using System.Text;
using ai_assistant_service.Auth;
using ai_assistant_service.Services.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace ai_assistant_service.Tests;

public sealed class CalendarDelegationTokenIssuerTests
{
    private const string MarketplaceKey = "test-marketplace-key-for-token-validation";
    private const string DelegationKey = "test-only-calendar-delegation-signing-key";

    [Theory]
    [InlineData(null, null)]
    [InlineData("run-1", "action-1")]
    public void CreateToken_SignsOnlyGrantedScopeAndIncludesApplicableIds(string? runId, string? actionId)
    {
        var context = new ToolExecutionContext(
            "alice", ["calendar:bookings:read", "other:scope"], "trace", runId, actionId);
        var issuer = CreateIssuer(DelegationKey);
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };

        var encoded = issuer.CreateToken(context, "calendar:bookings:read", "get_booking");
        var identity = handler.ValidateToken(encoded, new TokenValidationParameters
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(DelegationKey)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidIssuer = "ai-assistant-service",
            ValidAudience = "calendar-service",
            ValidTypes = ["calendar-delegation+jwt"]
        }, out var validatedToken);

        Assert.Equal("alice", identity.FindFirst("sub")?.Value);
        Assert.Equal("calendar:bookings:read", Assert.Single(identity.FindAll("scope")).Value);
        Assert.Equal(runId, identity.FindFirst("agentRunId")?.Value);
        Assert.Equal(actionId, identity.FindFirst("actionId")?.Value);
        Assert.Equal(TimeSpan.FromMinutes(2), validatedToken.ValidTo - validatedToken.ValidFrom);
    }

    [Theory]
    [InlineData("ROLE_ADMIN", "get_booking", true)]
    [InlineData("ADMIN", "get_booking", true)]
    [InlineData("ROLE_USER", "get_booking", false)]
    [InlineData("ROLE_ADMIN", "list_my_bookings", false)]
    public void CreateToken_GrantsAdminReadOnlyForAnAuthenticatedAdminLookingUpABooking(
        string role, string tool, bool expected)
    {
        var context = ToolExecutionContext.ForAuthenticatedChat(new UserAccessor(role), "trace");
        var encoded = CreateIssuer(DelegationKey).CreateToken(context, CalendarDelegationPolicy.BookingsReadScope, tool);
        var scopes = new JwtSecurityTokenHandler().ReadJwtToken(encoded).Claims
            .Where(claim => claim.Type == "scope").Select(claim => claim.Value);

        Assert.Equal(expected, scopes.Contains(CalendarDelegationPolicy.BookingsAdminReadScope));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData(MarketplaceKey)]
    public void CreateToken_RejectsMissingShortOrReusedKey(string? signingKey)
    {
        var issuer = CreateIssuer(signingKey);
        var context = new ToolExecutionContext("alice", ["calendar:bookings:read"], "trace");

        var error = Assert.Throws<InvalidOperationException>(
            () => issuer.CreateToken(context, "calendar:bookings:read", "get_booking"));
        Assert.Contains("CalendarDelegation:SigningKey", error.Message);
        Assert.DoesNotContain(MarketplaceKey, error.Message);
    }

    private static CalendarDelegationTokenIssuer CreateIssuer(string? signingKey) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CalendarDelegation:SigningKey"] = signingKey,
            ["JwtSettings:Secret"] = MarketplaceKey
        }).Build(), TimeProvider.System);

    private sealed class UserAccessor(string role) : ICurrentUserAccessor
    {
        public CurrentUser GetRequiredUser() => new("alice", [role])
        {
            Scopes = [CalendarDelegationPolicy.BookingsAdminReadScope]
        };
    }
}
