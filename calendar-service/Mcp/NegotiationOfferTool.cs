using System.Globalization;
using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Model;
using calendar_service.Services;
using calendar_service.Services.Contracts;
using calendar_service.Services.Implementation;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MongoDB.Bson;

namespace calendar_service.Mcp;

// Registered only by the isolated MCP fixture until AH-16 supplies trusted action authorization.
public sealed class NegotiationOfferTool : McpServerTool
{
    private const decimal MaxRatePerHour = 9_999_999_999_999_999.99m;

    public NegotiationOfferTool(string operation)
    {
        var description = operation switch
        {
            AuthorizedOfferAction.Start => "Send the initial offer of an existing requester draft with explicit approval.",
            AuthorizedOfferAction.Revise => "Send a requester counteroffer with new terms.",
            AuthorizedOfferAction.Accept => "Accept the TaskMaster's current counteroffer with explicit approval.",
            AuthorizedOfferAction.Decline => "Decline the TaskMaster's current counteroffer.",
            _ => throw new ArgumentException("Unknown offer tool.", nameof(operation))
        };

        var properties = new Dictionary<string, object>
        {
            ["id"] = new { type = "string", pattern = "^[0-9a-f]{24}$" },
            ["expectedOfferVersion"] = new { type = "integer", minimum = 1, maximum = int.MaxValue },
            ["expectedStatus"] = new { type = "string", description = "Copy the exact status from the latest read." }
        };
        if (operation == AuthorizedOfferAction.Revise)
        {
            properties["slotStartUtc"] = new { type = "string", description = "Timezone-qualified slot on a UTC hour." };
            properties["durationHours"] = new { type = "integer", minimum = 1, maximum = Booking.MaxDurationHours };
            properties["ratePerHour"] = new { type = "number", minimum = 0.01m, maximum = MaxRatePerHour, multipleOf = 0.01m };
            properties["currency"] = new { type = "string", @enum = NegotiationService.SupportedCurrencies };
        }
        if (operation is AuthorizedOfferAction.Start or AuthorizedOfferAction.Revise)
            properties["expiresAtUtc"] = new { type = "string", description = "Timezone-qualified offer expiration." };
        var required = properties.Keys.ToArray();
        if (operation == AuthorizedOfferAction.Revise)
            properties["message"] = new { type = new[] { "string", "null" } };

        ProtocolTool = new Tool
        {
            Name = operation,
            Description = description,
            InputSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object", properties, required, additionalProperties = false
            })
        };
    }

    public override IReadOnlyList<object> Metadata => [];
    public override Tool ProtocolTool { get; }

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var operation = ProtocolTool.Name;
        ProposeOfferRequest? offer = null;
        DateTime sendExpiry = default;
        if (request.Params?.Arguments is not { } args
            || ReadString(args, "id") is not { Length: 24 } id
            || !ObjectId.TryParse(id, out var objectId) || objectId.ToString() != id
            || !TryReadInteger(args, "expectedOfferVersion", 1, int.MaxValue, out var version)
            || ReadString(args, "expectedStatus") is not { } status
            || status is not
                (Negotiation.StatusDraft or Negotiation.StatusAwaitingRequesterApproval
                or Negotiation.StatusOffered or Negotiation.StatusCountered or Negotiation.StatusAgreed
                or Negotiation.StatusBookingCreated or Negotiation.StatusDeclined
                or Negotiation.StatusExpired or Negotiation.StatusCancelled)
            || (operation switch
            {
                AuthorizedOfferAction.Start => args.Count != 4 || !TryReadExpiry(args, out sendExpiry),
                AuthorizedOfferAction.Revise => !TryReadOffer(args, out offer),
                _ => args.Count != 3
            }))
        {
            return CalendarMcpTools.Error("INVALID_CALENDAR_ARGUMENTS",
                "Provide the negotiation ID, expected version and status, and only the required offer fields.");
        }

        var services = request.Services
            ?? throw new InvalidOperationException("The calendar MCP tool requires request services.");
        var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        var validator = services.GetRequiredService<CalendarDelegationValidator>();
        if (http is null || validator.ValidateOfferAction(http.Request, operation, id, version, status, offer,
                operation == AuthorizedOfferAction.Start ? sendExpiry : null) is not { } auth)
            return CalendarMcpTools.Error("UNAUTHORIZED", "Valid requester delegation and matching action authorization are required.");

        try
        {
            var result = await services.GetRequiredService<INegotiationService>()
                .ApplyAuthorizedOfferActionAsync(auth, cancellationToken);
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
        catch (NegotiationDomainException ex)
        {
            var code = ex.Error switch
            {
                NegotiationError.NotFound => "NEGOTIATION_NOT_FOUND",
                NegotiationError.ApprovalExpired or NegotiationError.UnauthorizedParticipant => "UNAUTHORIZED",
                NegotiationError.ActionIdReused => "ACTION_ID_REUSED",
                NegotiationError.InvalidTransition => "INVALID_NEGOTIATION_TRANSITION",
                NegotiationError.OfferExpired => "OFFER_EXPIRED",
                NegotiationError.SlotUnavailable => "SLOT_UNAVAILABLE",
                NegotiationError.OfferLimitReached => "OFFER_LIMIT_REACHED",
                NegotiationError.ValidationFailed => "INVALID_CALENDAR_ARGUMENTS",
                _ => null
            };
            if (code is null)
                throw;
            return CalendarMcpTools.Error(code, ex.Message);
        }
    }

    private static bool TryReadOffer(IDictionary<string, JsonElement> args, out ProposeOfferRequest? offer)
    {
        offer = null;
        var hasMessage = args.TryGetValue("message", out var messageValue);
        if (args.Count != (hasMessage ? 9 : 8)
            || !CalendarMcpTools.TryParseUtc(ReadString(args, "slotStartUtc"), out var slot)
            || slot.Ticks % TimeSpan.TicksPerHour != 0
            || !TryReadInteger(args, "durationHours", 1, Booking.MaxDurationHours, out var duration)
            || !args.TryGetValue("ratePerHour", out var rateValue) || rateValue.ValueKind != JsonValueKind.Number
            || !rateValue.TryGetDecimal(out var rate) || rate < 0.01m || rate > MaxRatePerHour
            || !HasExactCentPrecision(rateValue.GetRawText())
            || ReadString(args, "currency") is not { } currency || !NegotiationService.SupportedCurrencies.Contains(currency)
            || !TryReadExpiry(args, out var expiry) || expiry > slot
            || slot > DateTime.MaxValue.AddHours(-duration)
            || (hasMessage && messageValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)))
            return false;

        var message = ReadString(args, "message")?.Trim();
        if (message?.Length > NegotiationService.MaxMessageLength)
            return false;

        offer = new ProposeOfferRequest(slot, duration, rate, currency, expiry,
            string.IsNullOrEmpty(message) ? null : message);
        return true;
    }

    private static bool TryReadExpiry(IDictionary<string, JsonElement> args, out DateTime expiry) =>
        CalendarMcpTools.TryParseUtc(ReadString(args, "expiresAtUtc"), out expiry)
        && expiry.Ticks % TimeSpan.TicksPerMillisecond == 0;

    private static string? ReadString(IDictionary<string, JsonElement> args, string name) =>
        args.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadInteger(
        IDictionary<string, JsonElement> args, string name, int min, int max, out int integer)
    {
        integer = default;
        return args.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out integer) && integer >= min && integer <= max;
    }

    private static bool HasExactCentPrecision(ReadOnlySpan<char> number)
    {
        var exponentIndex = number.IndexOfAny('e', 'E');
        var exponent = 0;
        if (exponentIndex >= 0)
        {
            if (!int.TryParse(number[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent))
                return false;
            number = number[..exponentIndex];
        }

        // TryGetDecimal can round excess digits into an apparently valid cent value.
        var point = number.IndexOf('.');
        var fractionLength = point < 0 ? 0 : number.Length - point - 1;
        var trailingZeros = 0;
        for (var i = number.Length - 1; i >= 0 && number[i] is '0' or '.'; i--)
            if (number[i] == '0') trailingZeros++;
        return (long)fractionLength - exponent - trailingZeros <= 2;
    }
}
