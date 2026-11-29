using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using calendar_service.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace calendar_service.Tests;

public sealed class CalendarDelegationValidatorTests
{
    private const string ReadScope = "calendar:bookings:read";
    private const string MarketplaceKey = "test-only-marketplace-key-for-calendar";
    private const string DelegationKey = "test-only-delegation-key-for-calendar-token-validation";
    private static readonly IOptions<JwtSettings> MarketplaceSettings =
        Options.Create(new JwtSettings { Secret = MarketplaceKey });

    [Fact]
    public async Task DelegationAndLegacyMiddlewareKeepTheirIdentitiesSeparate()
    {
        var validator = CreateValidator();
        var middleware = new JwtAuthMiddleware(
            _ => Task.CompletedTask, MarketplaceSettings, NullLogger<JwtAuthMiddleware>.Instance);
        var delegated = CreateRequest(CreateToken());
        await middleware.InvokeAsync(delegated.HttpContext);

        Assert.False(delegated.HttpContext.User.Identity?.IsAuthenticated ?? false);
        Assert.Equal(new CalendarDelegatedActor("alice", "run-1", "action-1"),
            validator.Validate(delegated, ReadScope));
        Assert.Null(validator.Validate(delegated, "calendar:bookings:write"));
        Assert.False(delegated.HttpContext.User.Identity?.IsAuthenticated ?? false);

        var login = CreateRequest(CreateToken("marketplace"));
        await middleware.InvokeAsync(login.HttpContext);

        Assert.Equal("alice", login.HttpContext.User.Identity?.Name);
        Assert.Null(validator.Validate(login, ReadScope));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("expired")]
    [InlineData("no-expiration")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-audience")]
    [InlineData("wrong-type")]
    [InlineData("wrong-algorithm")]
    [InlineData("wrong-key")]
    [InlineData("no-actor")]
    [InlineData("wrong-scope")]
    public void Validate_RejectsInvalidDelegation(string scenario)
    {
        var token = scenario switch
        {
            "missing" => null,
            "malformed" => "not-a-token",
            _ => CreateToken(scenario)
        };

        Assert.Null(CreateValidator().Validate(CreateRequest(token), ReadScope));
    }

    [Fact]
    public void Validate_WithoutConfiguredKey_RejectsDelegation()
    {
        Assert.Null(CreateValidator(null).Validate(CreateRequest(CreateToken()), ReadScope));
    }

    [Theory]
    [InlineData(MarketplaceKey)]
    [InlineData("too-short")]
    public void Constructor_RejectsReusedOrShortKey(string key)
    {
        Assert.Throws<InvalidOperationException>(() => CreateValidator(key));
    }

    private static CalendarDelegationValidator CreateValidator(string? key = DelegationKey) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CalendarDelegation:SigningKey"] = key
        }).Build(), MarketplaceSettings);

    private static HttpRequest CreateRequest(string? token)
    {
        var request = new DefaultHttpContext().Request;
        if (token is not null)
            request.Headers.Authorization = $"Bearer {token}";
        return request;
    }

    private static string CreateToken(string? scenario = null)
    {
        var marketplace = scenario == "marketplace";
        var key = scenario is "marketplace" or "wrong-key" ? MarketplaceKey : DelegationKey;
        var now = DateTime.UtcNow;
        var claims = new List<Claim>();
        if (scenario != "no-actor")
            claims.Add(new Claim(JwtRegisteredClaimNames.Sub, "alice"));
        if (!marketplace)
        {
            claims.Add(new Claim("scope", scenario == "wrong-scope" ? $"{ReadScope}:other" : ReadScope));
            claims.Add(new Claim("agentRunId", "run-1"));
            claims.Add(new Claim("actionId", "action-1"));
        }

        return new JwtSecurityTokenHandler { SetDefaultTimesOnTokenCreation = false }
            .CreateEncodedJwt(new SecurityTokenDescriptor
            {
                Issuer = marketplace ? null : scenario == "wrong-issuer" ? "other" : "ai-assistant-service",
                Audience = marketplace ? null : scenario == "wrong-audience" ? "other" : "calendar-service",
                TokenType = marketplace || scenario == "wrong-type" ? "JWT" : "calendar-delegation+jwt",
                Subject = new ClaimsIdentity(claims),
                NotBefore = now.AddMinutes(-2),
                Expires = scenario == "no-expiration" ? null
                    : scenario == "expired" ? now.AddMinutes(-1) : now.AddMinutes(1),
                SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                    scenario == "wrong-algorithm" ? SecurityAlgorithms.HmacSha384 : SecurityAlgorithms.HmacSha256)
            });
    }
}
