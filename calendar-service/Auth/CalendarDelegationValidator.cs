using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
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

    private readonly TokenValidationParameters? _validationParameters;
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

        _validationParameters = new TokenValidationParameters
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateIssuer = true,
            ValidIssuer = "ai-assistant-service",
            ValidateAudience = true,
            RequireAudience = true,
            ValidAudience = "calendar-service",
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidTypes = ["calendar-delegation+jwt"],
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero
        };
    }

    public CalendarDelegatedActor? Validate(HttpRequest request, string requiredScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredScope);

        if (_validationParameters is null
            || !request.Headers.TryGetValue("Authorization", out var headers)
            || headers.Count != 1
            || !AuthenticationHeaderValue.TryParse(headers[0], out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter)
            || !_handler.CanReadToken(header.Parameter))
        {
            return null;
        }

        try
        {
            var principal = _handler.ValidateToken(header.Parameter, _validationParameters, out _);
            var subjects = principal.FindAll(JwtRegisteredClaimNames.Sub).Take(2).ToArray();
            var scopes = principal.FindAll("scope")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .ToHashSet(StringComparer.Ordinal);
            if (subjects.Length != 1 || string.IsNullOrWhiteSpace(subjects[0].Value)
                || !scopes.Contains(requiredScope))
            {
                return null;
            }

            return new CalendarDelegatedActor(
                subjects[0].Value,
                principal.FindFirst("agentRunId")?.Value,
                principal.FindFirst("actionId")?.Value)
            {
                IsBookingAdmin = requiredScope == BookingsReadScope && scopes.Contains(BookingsAdminReadScope)
            };
        }
        catch (SecurityTokenException)
        {
            return null;
        }
    }
}
