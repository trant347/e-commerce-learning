using ai_assistant_service.Services.Tools;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace ai_assistant_service.Auth
{
    public sealed class CalendarDelegationTokenIssuer(
        IConfiguration configuration,
        TimeProvider timeProvider)
    {
        internal const string SigningKeySetting = "CalendarDelegation:SigningKey";
        internal const string Issuer = "ai-assistant-service";
        internal const string Audience = "calendar-service";
        internal const string TokenType = "calendar-delegation+jwt";

        internal string CreateToken(ToolExecutionContext executionContext, string authorizedScope, string toolName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(authorizedScope);

            var signingKey = configuration[SigningKeySetting];
            if (string.IsNullOrWhiteSpace(signingKey)
                || Encoding.UTF8.GetByteCount(signingKey) < 32
                || string.Equals(signingKey, configuration["JwtSettings:Secret"], StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{SigningKeySetting} must be a dedicated signing key of at least 32 bytes.");
            }

            var credentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
                SecurityAlgorithms.HmacSha256);

            var claims = new List<Claim>
            {
                new(JwtRegisteredClaimNames.Sub, executionContext.Actor),
                new("scope", authorizedScope)
            };
            if (toolName == "get_booking" && authorizedScope == CalendarDelegationPolicy.BookingsReadScope
                && executionContext.IsBookingAdmin)
                claims.Add(new Claim("scope", CalendarDelegationPolicy.BookingsAdminReadScope));
            if (executionContext.AgentRunId is { } runId)
                claims.Add(new Claim("agentRunId", runId));
            if (executionContext.ActionId is { } actionId)
                claims.Add(new Claim("actionId", actionId));

            var now = timeProvider.GetUtcNow().UtcDateTime;
            return new JwtSecurityTokenHandler().CreateEncodedJwt(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                TokenType = TokenType,
                Subject = new ClaimsIdentity(claims),
                IssuedAt = now,
                NotBefore = now,
                Expires = now.AddMinutes(2),
                SigningCredentials = credentials
            });
        }
    }
}
