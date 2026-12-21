using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Model;
using calendar_service.Services;
using calendar_service.Services.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MongoDB.Bson;

namespace calendar_service.Mcp;

// Registered only by the isolated MCP fixture until AH-16 can supply trusted approval and delegation.
public sealed class CancelNegotiationTool : McpServerTool
{
    public override IReadOnlyList<object> Metadata => [];

    public override Tool ProtocolTool { get; } = new()
    {
        Name = ApprovedCancellation.Operation,
        Description = "Cancels a requester negotiation with trusted approval for the exact expected state.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>(
            """
            {
                "type": "object",
                "properties": {
                    "id": { "type": "string", "pattern": "^[0-9a-f]{24}$" },
                    "expectedOfferVersion": { "type": "integer", "minimum": 1, "maximum": 2147483647 },
                    "expectedStatus": { "type": "string", "description": "Copy the exact status from the latest read." }
                },
                "required": ["id", "expectedOfferVersion", "expectedStatus"],
                "additionalProperties": false
            }
            """)
    };

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        if (request.Params?.Arguments is not { Count: 3 } args
            || ReadString(args, "id") is not { Length: 24 } id
            || !ObjectId.TryParse(id, out var objectId) || objectId.ToString() != id
            || !args.TryGetValue("expectedOfferVersion", out var versionValue)
            || versionValue.ValueKind != JsonValueKind.Number
            || !versionValue.TryGetInt32(out var version) || version < 1
            || ReadString(args, "expectedStatus") is not { } status
            || status is not
                (Negotiation.StatusDraft or Negotiation.StatusAwaitingRequesterApproval
                or Negotiation.StatusOffered or Negotiation.StatusCountered or Negotiation.StatusAgreed
                or Negotiation.StatusBookingCreated or Negotiation.StatusDeclined
                or Negotiation.StatusExpired or Negotiation.StatusCancelled))
        {
            return CalendarMcpTools.Error("INVALID_CALENDAR_ARGUMENTS",
                "Provide only a canonical negotiation ID, a positive integer offer version, and an exact negotiation status.");
        }

        var services = request.Services
            ?? throw new InvalidOperationException("The calendar MCP tool requires request services.");
        var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        var validator = services.GetRequiredService<CalendarDelegationValidator>();
        if (http is null || validator.ValidateCancellation(http.Request, id, version, status) is not { } approval)
            return CalendarMcpTools.Error("UNAUTHORIZED", "Valid cancellation delegation and matching approval are required.");

        try
        {
            var result = await services.GetRequiredService<INegotiationService>()
                .CancelApprovedAsync(approval, cancellationToken);
            return CalendarMcpTools.Reply(result);
        }
        catch (NegotiationDomainException ex) when (ex.Error == NegotiationError.StaleWrite)
        {
            return CalendarMcpTools.Reply(new
            {
                code = "NEGOTIATION_VERSION_CONFLICT",
                message = ex.Message,
                currentVersion = ex.CurrentVersion,
                currentStatus = ex.CurrentStatus,
                negotiationId = id
            }, isError: true);
        }
        catch (NegotiationDomainException ex) when (ex.Error is NegotiationError.NotFound
            or NegotiationError.ApprovalExpired or NegotiationError.ActionIdReused
            or NegotiationError.InvalidTransition or NegotiationError.OfferExpired)
        {
            return ex.Error switch
            {
                NegotiationError.NotFound => CalendarMcpTools.Error("NEGOTIATION_NOT_FOUND",
                    "No requester negotiation was found with that ID."),
                NegotiationError.ApprovalExpired => CalendarMcpTools.Error("UNAUTHORIZED", ex.Message),
                NegotiationError.ActionIdReused => CalendarMcpTools.Error("ACTION_ID_REUSED", ex.Message),
                NegotiationError.InvalidTransition => CalendarMcpTools.Error("INVALID_NEGOTIATION_TRANSITION", ex.Message),
                _ => CalendarMcpTools.Error("OFFER_EXPIRED", ex.Message)
            };
        }
    }

    private static string? ReadString(IDictionary<string, JsonElement> args, string name) =>
        args.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
