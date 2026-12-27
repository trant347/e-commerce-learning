using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace calendar_service.Auth;

public sealed record CalendarDelegatedActor(string Actor, string? AgentRunId, string? ActionId)
{
    public bool IsBookingAdmin { get; init; }
}

public sealed class CalendarDelegationValidator
{
    internal const string BookingsReadScope = "calendar:bookings:read";
    internal const string AvailabilityReadScope = "calendar:availability:read";
    internal const string NegotiationsReadScope = "calendar:negotiations:read";
    private const string BookingsAdminReadScope = "calendar:bookings:read:admin";
    internal const string ApprovalHeader = "Calendar-Action-Approval";

    private readonly TokenValidationParameters? _validationParameters;
    private readonly TokenValidationParameters? _approvalParameters;
    private readonly JwtSecurityTokenHandler _handler = new() { MapInboundClaims = false };

    public CalendarDelegationValidator(IConfiguration configuration, IOptions<JwtSettings> marketplaceSettings)
    {
        var key = configuration["CalendarDelegation:SigningKey"];
        if (string.IsNullOrWhiteSpace(key))
            return;

        if (Encoding.UTF8.GetByteCount(key) < 32
            || string.Equals(key, marketplaceSettings.Value.Secret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "CalendarDelegation:SigningKey must be a dedicated signing key of at least 32 bytes.");
        }

        _validationParameters = Parameters(key, "ai-assistant-service", "calendar-delegation+jwt");

        var approvalKey = configuration["CalendarDelegation:ApprovalVerificationKey"];
        if (string.IsNullOrWhiteSpace(approvalKey))
            return;

        if (Encoding.UTF8.GetByteCount(approvalKey) < 32
            || string.Equals(approvalKey, key, StringComparison.Ordinal)
            || string.Equals(approvalKey, marketplaceSettings.Value.Secret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "CalendarDelegation:ApprovalVerificationKey must be a separate approval key of at least 32 bytes.");
        }

        _approvalParameters = Parameters(approvalKey, "hiring-action-approval", "calendar-action-approval+jwt");
    }

    private static TokenValidationParameters Parameters(string key, string issuer, string type) =>
        new()
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            RequireAudience = true,
            ValidAudience = "calendar-service",
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidTypes = [type],
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero
        };
    public CalendarDelegatedActor? Validate(HttpRequest request, string requiredScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredScope);
        if (requiredScope == ApprovedCancellation.Scope
            || ValidateDelegation(request, requiredScope) is not { } delegation)
            return null;

        var (principal, actor, scopes, _) = delegation;
        return new CalendarDelegatedActor(
            actor, principal.FindFirst("agentRunId")?.Value, principal.FindFirst("actionId")?.Value)
        {
            IsBookingAdmin = requiredScope == BookingsReadScope && scopes.Contains(BookingsAdminReadScope)
        };
    }

    internal ApprovedCancellation? ValidateCancellation(
        HttpRequest request, string id, int expectedVersion, string expectedStatus)
    {
        if (_approvalParameters is null
            || ValidateDelegation(request, ApprovedCancellation.Scope) is not { } delegation
            || OneString(delegation.Principal, "actionId") is not { } actionId
            || actionId.Length is < 1 or > 128
            || actionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            || !request.Headers.TryGetValue(ApprovalHeader, out var headers) || headers.Count != 1
            || headers[0] is not { } encoded
            || ReadToken(encoded, _approvalParameters) is not { } approval
            || OneString(approval.Principal, JwtRegisteredClaimNames.Sub) != delegation.Actor
            || OneString(approval.Principal, "actionId") != actionId
            || OneString(approval.Principal, "operation") != ApprovedCancellation.Operation
            || OneString(approval.Principal, "negotiationId") != id
            || OneString(approval.Principal, "expectedStatus") != expectedStatus
            || !approval.Token.Payload.TryGetValue("expectedOfferVersion", out var version)
            || !(version is int intVersion && intVersion == expectedVersion
                || version is long longVersion && longVersion == expectedVersion))
            return null;

        var expiresAt = approval.Token.ValidTo < delegation.ExpiresAt ? approval.Token.ValidTo : delegation.ExpiresAt;
        return new ApprovedCancellation(delegation.Actor, actionId, id, expectedVersion, expectedStatus, expiresAt);
    }

    private (ClaimsPrincipal Principal, string Actor, HashSet<string> Scopes, DateTime ExpiresAt)?
        ValidateDelegation(HttpRequest request, string requiredScope)
    {
        if (_validationParameters is null
            || !request.Headers.TryGetValue("Authorization", out var headers)
            || headers.Count != 1
            || !AuthenticationHeaderValue.TryParse(headers[0], out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter)
            || ReadToken(header.Parameter, _validationParameters) is not { } verified)
        {
            return null;
        }

        var scopes = verified.Principal.FindAll("scope")
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        var actor = OneString(verified.Principal, JwtRegisteredClaimNames.Sub);
        return !string.IsNullOrWhiteSpace(actor) && scopes.Contains(requiredScope)
            ? (verified.Principal, actor, scopes, verified.Token.ValidTo)
            : null;
    }

    private (ClaimsPrincipal Principal, JwtSecurityToken Token)? ReadToken(
        string encoded, TokenValidationParameters parameters)
    {
        if (!_handler.CanReadToken(encoded))
            return null;

        try
        {
            var principal = _handler.ValidateToken(encoded, parameters, out var token);
            return token is JwtSecurityToken jwt ? (principal, jwt) : null;
        }
        catch (SecurityTokenException)
        {
            return null;
        }
    }

    private static string? OneString(ClaimsPrincipal principal, string name)
    {
        var matches = principal.FindAll(name).Take(2).ToArray();
        return matches is [{ ValueType: ClaimValueTypes.String } claim] ? claim.Value : null;
    }
}
