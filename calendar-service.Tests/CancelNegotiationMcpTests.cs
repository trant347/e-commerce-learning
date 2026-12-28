using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Mcp;
using calendar_service.Model;
using calendar_service.Services.Clients;
using calendar_service.Services.Contracts;
using calendar_service.Services.DAO;
using calendar_service.Services.Implementation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using Xunit;

namespace calendar_service.Tests;

public sealed class CancelNegotiationMcpTests
{
    private const string Id = "507f1f77bcf86cd799439011";
    private const string Scope = "calendar:negotiations:cancel";
    internal const string DelegationKey = "fixture-calendar-delegation-key-material";
    internal const string ApprovalKey = "fixture-independent-approval-key-material";
    internal const string MarketplaceKey = "fixture-marketplace-secret-key-material";

    [Theory]
    [InlineData("missing")]
    [InlineData("flag")]
    [InlineData("wrong-key")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-type")]
    [InlineData("wrong-audience")]
    [InlineData("expired")]
    [InlineData("actor")]
    [InlineData("operation")]
    [InlineData("target")]
    [InlineData("version")]
    [InlineData("string-version")]
    [InlineData("status")]
    [InlineData("action")]
    [InlineData("invalid-action-id")]
    [InlineData("no-action-id")]
    [InlineData("multiple-action-ids")]
    [InlineData("read-scope")]
    [InlineData("no-delegation")]
    [InlineData("no-approval-verifier")]
    public async Task DeniedProof_CannotQueryOrWrite(string invalid)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        await using var app = await StartAsync(repository.Object, approvalConfigured: invalid != "no-approval-verifier");
        var result = await CallAsync(app, Id, invalid: invalid);

        Assert.Equal("UNAUTHORIZED", ReadCode(result));
        Assert.False(result.StructuredContent!.Value.TryGetProperty("currentVersion", out _));
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("id", "null")]
    [InlineData("id", "\"none\"")]
    [InlineData("expectedStatus", null)]
    [InlineData("expectedStatus", "[]")]
    [InlineData("expectedStatus", "\"NONE\"")]
    [InlineData("expectedStatus", "\" DRAFT \"")]
    [InlineData("expectedOfferVersion", null)]
    [InlineData("expectedOfferVersion", "\"1\"")]
    [InlineData("expectedOfferVersion", "1.0")]
    [InlineData("expectedOfferVersion", "1e0")]
    [InlineData("expectedOfferVersion", "2147483648")]
    [InlineData("expectedOfferVersion", "0")]
    [InlineData("approval_token", "\"asserted\"")]
    [InlineData("actionId", "\"model-action\"")]
    [InlineData("actor", "\"alice\"")]
    public async Task InvalidArguments_CannotQueryOrWrite(string field, string? json)
    {
        var repository = new Mock<INegotiationRepository>(MockBehavior.Strict);
        await using var app = await StartAsync(repository.Object);
        var arguments = Arguments(Id, 1, Negotiation.StatusDraft);
        if (json is null)
            arguments.Remove(field);
        else
            arguments[field] = JsonSerializer.Deserialize<JsonElement>(json);

        var result = await CallAsync(app, Id, overrideArguments: arguments);

        Assert.Equal("INVALID_CALENDAR_ARGUMENTS", ReadCode(result));
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Schema_AdvertisesOnlyRequiredBusinessArguments()
    {
        await using var app = await StartAsync(Mock.Of<INegotiationRepository>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectAsync(app, null, null, timeout.Token);

        var schema = Assert.Single(await client.ListToolsAsync(cancellationToken: timeout.Token)).JsonSchema;
        Assert.Equal(["id", "expectedOfferVersion", "expectedStatus"],
            schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("expectedOfferVersion")
            .GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    internal static async Task<WebApplication> StartAsync(INegotiationRepository repository,
        bool approvalConfigured = true, McpServerTool[]? tools = null, IBookingService? bookingService = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["CalendarDelegation:SigningKey"] = DelegationKey;
        if (approvalConfigured)
            builder.Configuration["CalendarDelegation:ApprovalVerificationKey"] = ApprovalKey;
        builder.Services.Configure<JwtSettings>(settings => settings.Secret = MarketplaceKey);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<CalendarDelegationValidator>();
        builder.Services.AddSingleton(repository);
        builder.Services.AddSingleton(bookingService ?? Mock.Of<IBookingService>());
        builder.Services.AddSingleton(Mock.Of<ITaskMasterApiClient>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<INegotiationService, NegotiationService>();
        builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true)
            .WithTools(tools ?? [new CancelNegotiationTool()]);
        var app = builder.Build();
        app.UseMiddleware<JwtAuthMiddleware>();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return app;
    }

    internal static async Task<CallToolResult> CallAsync(
        WebApplication app, string id, string actor = "requester", string actionId = "action-1",
        int version = 1, string status = Negotiation.StatusDraft, string? invalid = null,
        Dictionary<string, object?>? overrideArguments = null, string? agentRunId = null)
    {
        if (invalid == "invalid-action-id")
            actionId = "action:1";
        var delegation = invalid == "no-delegation" ? null : Sign(DelegationKey, "ai-assistant-service",
            "calendar-delegation+jwt", new Dictionary<string, object>
            {
                ["sub"] = actor,
                ["scope"] = invalid == "read-scope" ? "calendar:negotiations:read" : Scope,
                ["actionId"] = invalid == "multiple-action-ids" ? new[] { actionId, "another" } : actionId,
                ["agentRunId"] = agentRunId ?? ""
            }.Where(pair => (pair.Key != "actionId" || invalid != "no-action-id")
                && (pair.Key != "agentRunId" || agentRunId is not null))
             .ToDictionary(pair => pair.Key, pair => pair.Value));
        var approval = invalid switch
        {
            "missing" => null,
            "flag" => "true",
            _ => Sign(invalid == "wrong-key" ? DelegationKey : ApprovalKey,
                invalid == "wrong-issuer" ? "ai-assistant-service" : "hiring-action-approval",
                invalid == "wrong-type" ? "calendar-delegation+jwt" : "calendar-action-approval+jwt",
                new Dictionary<string, object>
                {
                    ["sub"] = invalid == "actor" ? "other" : actor,
                    ["actionId"] = invalid == "action" ? actionId + "-other" : actionId,
                    ["operation"] = invalid == "operation" ? "decline_counteroffer" : "cancel_negotiation",
                    ["negotiationId"] = invalid == "target" ? ObjectIdForOtherTarget(id) : id,
                    ["expectedOfferVersion"] = invalid == "string-version" ? version.ToString() : invalid == "version" ? version + 1 : version,
                    ["expectedStatus"] = invalid == "status" ? Negotiation.StatusCancelled : status
                }, expired: invalid == "expired", audience: invalid == "wrong-audience" ? "another-service" : "calendar-service")
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = await ConnectAsync(app, delegation, approval, timeout.Token);
        return await client.CallToolAsync(
            "cancel_negotiation", overrideArguments ?? Arguments(id, version, status), cancellationToken: timeout.Token);
    }

    internal static string ReadCode(CallToolResult result)
    {
        Assert.True(result.IsError);
        return result.StructuredContent!.Value.GetProperty("code").GetString()!;
    }

    private static string ObjectIdForOtherTarget(string id) =>
        (id[0] == '0' ? "1" : "0") + id[1..];

    private static Dictionary<string, object?> Arguments(string id, int version, string status) => new()
    {
        ["id"] = id, ["expectedOfferVersion"] = version, ["expectedStatus"] = status
    };

    internal static string Sign(
        string key, string issuer, string type, IDictionary<string, object> claims, bool expired = false,
        string audience = "calendar-service")
    {
        var now = DateTime.UtcNow;
        return new JwtSecurityTokenHandler().CreateEncodedJwt(new SecurityTokenDescriptor
        {
            Issuer = issuer, Audience = audience, TokenType = type, Claims = claims,
            NotBefore = now.AddMinutes(-2),
            Expires = now.AddMinutes(expired ? -1 : 2),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256)
        });
    }

    internal static Task<McpClient> ConnectAsync(
        WebApplication app, string? delegation, string? approval, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>();
        if (delegation is not null)
            headers.Add("Authorization", $"Bearer {delegation}");
        if (approval is not null)
            headers.Add("Calendar-Action-Approval", approval);
        return McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{app.Urls.Single()}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = headers
        }), cancellationToken: cancellationToken);
    }
}
