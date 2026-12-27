using calendar_service.Auth;
using calendar_service.Contracts;
using calendar_service.Model;
using calendar_service.Services;
using calendar_service.Services.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MongoDB.Bson;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace calendar_service.Mcp
{
    [McpServerToolType]
    public sealed class CalendarMcpTools(
            IHttpContextAccessor http,
            CalendarDelegationValidator validator,
            IBookingService bookings,
            INegotiationService negotiations)
    {
        private const int BookingListLimit = 20;
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private static readonly string[] TimestampFormats =
            ["yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

        [McpServerTool(Name = "get_booking")]
        [Description("Returns a single booking visible to the caller.")]
        public async Task<CallToolResult> GetBooking(
            CancellationToken cancellationToken,
            [Description("Required: the booking's 24-character hexadecimal ID.")] string? id = null)
        {
            var actor = GetActor(CalendarDelegationValidator.BookingsReadScope);
            if (actor is null)
                return Error("UNAUTHORIZED", "Valid booking-read delegation is required.");

            if (id is not { Length: 24 } || !ObjectId.TryParse(id, out var bookingId))
                return Error("INVALID_BOOKING_ID", "Provide a 24-character hexadecimal booking ID.");

            var canonicalId = bookingId.ToString();
            var result = await bookings.GetVisibleBookingAsync(canonicalId, actor, cancellationToken);
            if (result is null)
                return Error("BOOKING_NOT_FOUND", "No visible booking was found with that ID.");

            return Reply(BookingToolResult.From(result));
        }

        [McpServerTool(Name = "list_my_bookings")]
        [Description("Lists the caller's 20 most recent outgoing bookings, newest first.")]
        public async Task<CallToolResult> ListMyBookings(
            CancellationToken cancellationToken,
            [Description("Optional status: PENDING, ACCEPTED, IN_PROGRESS, IMPLEMENTED, COMPLETED, DECLINED, or CANCELLED.")]
            string? status = null)
        {
            var actor = GetActor(CalendarDelegationValidator.BookingsReadScope);
            if (actor is null)
                return Error("UNAUTHORIZED", "Valid booking-read delegation is required.");

            var normalizedStatus = status?.Trim().ToUpperInvariant();
            if (normalizedStatus is not (null or Booking.StatusPending or Booking.StatusAccepted or Booking.StatusInProgress
                or Booking.StatusImplemented or Booking.StatusCompleted or Booking.StatusDeclined or Booking.StatusCancelled))
                return Error("INVALID_BOOKING_STATUS", "Provide a supported booking status or omit it.");

            var results = await bookings.ListRecentOutgoingForRequesterAsync(
                actor.Actor, normalizedStatus, BookingListLimit + 1, cancellationToken);
            return Reply(new
            {
                bookings = results.Take(BookingListLimit).Select(BookingToolResult.From).ToArray(),
                hasMore = results.Count > BookingListLimit
            });
        }

        [McpServerTool(Name = "get_taskmaster_availability")]
        [Description("Returns occupied intervals for a TaskMaster in the requested range. An empty result only means no occupying bookings were found.")]
        public async Task<CallToolResult> GetTaskMasterAvailability(
            CancellationToken cancellationToken,
            [Description("Required: the TaskMaster's 24-character hexadecimal ID.")] string? taskMasterId = null,
            [Description("Required: inclusive ISO 8601 range start with a timezone offset or Z.")] string? start = null,
            [Description("Required: exclusive ISO 8601 range end with a timezone offset or Z, no more than 31 days after start.")]
            string? end = null)
        {
            if (GetActor(CalendarDelegationValidator.AvailabilityReadScope) is null)
                return Error("UNAUTHORIZED", "Valid availability-read delegation is required.");

            if (taskMasterId is not { Length: 24 } || !ObjectId.TryParse(taskMasterId, out var id))
                return Error("INVALID_TASKMASTER_ID", "Provide a 24-character hexadecimal TaskMaster ID.");

            if (!TryParseUtc(start, out var rangeStart) || !TryParseUtc(end, out var rangeEnd)
                || rangeStart < DateTime.MinValue.AddHours(Booking.MaxDurationHours)
                || rangeEnd <= rangeStart || rangeEnd - rangeStart > TimeSpan.FromDays(31))
                return Error("INVALID_AVAILABILITY_RANGE", "Provide a timezone-qualified, increasing range of at most 31 days.");

            var occupied = await bookings.GetOccupiedBookingsAsync(id.ToString(), rangeStart, rangeEnd, cancellationToken);
            return Reply(new
            {
                taskMasterId = id.ToString(),
                start = rangeStart,
                end = rangeEnd,
                occupied = occupied.OrderBy(booking => booking.SlotStart).Select(booking => new
                {
                    start = booking.SlotStart < rangeStart ? rangeStart : booking.SlotStart,
                    end = booking.SlotEnd > rangeEnd ? rangeEnd : booking.SlotEnd
                }).ToArray()
            });
        }

        [McpServerTool(Name = "get_negotiation")]
        [Description("Returns a single negotiation where the signed-in caller is the requester.")]
        public async Task<CallToolResult> GetNegotiation(
            CancellationToken cancellationToken,
            [Description("Required: the negotiation's 24-character hexadecimal ID.")] string? id = null)
        {
            var actor = GetActor(CalendarDelegationValidator.NegotiationsReadScope);
            if (actor is null)
                return Error("UNAUTHORIZED", "Valid negotiation-read delegation is required.");

            if (id is not { Length: 24 } || !ObjectId.TryParse(id, out var negotiationId))
                return Error("INVALID_NEGOTIATION_ID", "Provide a 24-character hexadecimal negotiation ID.");

            Negotiation? result;
            try
            {
                result = await negotiations.GetAsync(negotiationId.ToString(), actor.Actor, cancellationToken);
            }
            catch (NegotiationDomainException ex) when (ex.Error is NegotiationError.NotFound or NegotiationError.UnauthorizedParticipant)
            {
                result = null;
            }

            // The domain lookup also allows the TaskMaster; this tool is requester-only.
            return result is not null && string.Equals(result.RequesterUsername, actor.Actor, StringComparison.Ordinal)
                ? Reply(NegotiationResponse.From(result))
                : Error("NEGOTIATION_NOT_FOUND", "No requester negotiation was found with that ID.");
        }

        [McpServerTool(Name = "list_my_negotiations")]
        [Description("Lists negotiations where the signed-in caller is the requester, newest first.")]
        public async Task<CallToolResult> ListMyNegotiations(CancellationToken cancellationToken)
        {
            var actor = GetActor(CalendarDelegationValidator.NegotiationsReadScope);
            if (actor is null)
                return Error("UNAUTHORIZED", "Valid negotiation-read delegation is required.");

            var results = await negotiations.ListForRequesterAsync(actor.Actor, cancellationToken);
            return Reply(new { negotiations = results.Select(NegotiationResponse.From).ToArray() });
        }

        private CalendarDelegatedActor? GetActor(string scope) =>
            http.HttpContext is { } context ? validator.Validate(context.Request, scope) : null;

        internal static bool TryParseUtc(string? value, out DateTime utc)
        {
            utc = default;
            if (value is not { Length: >= 17 and <= 33 })
                return false;

            var timestamp = value.EndsWith('Z') ? value[..^1] + "+00:00" : value;
            if (!DateTimeOffset.TryParseExact(timestamp, TimestampFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
                return false;

            utc = parsed.UtcDateTime;
            return true;
        }

        internal static CallToolResult Error(string code, string message) =>
            Reply(new { code, message }, isError: true);

        internal static CallToolResult Reply<T>(T value, bool isError = false)
        {
            var payload = JsonSerializer.SerializeToElement(value, JsonOptions);
            return new CallToolResult
            {
                IsError = isError,
                StructuredContent = payload,
                Content = [new TextContentBlock { Text = payload.GetRawText() }]
            };
        }
    }
}
