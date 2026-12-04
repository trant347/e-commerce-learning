using calendar_service.Auth;
using calendar_service.Services.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MongoDB.Bson;
using System.ComponentModel;
using System.Text.Json;

namespace calendar_service.Mcp
{
    [McpServerToolType]
    public sealed class CalendarMcpTools(
            IHttpContextAccessor http,
            CalendarDelegationValidator validator,
            IBookingService bookings)
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        [McpServerTool(Name = "get_booking")]
        [Description("Returns a single booking visible to the caller.")]
        public async Task<CallToolResult> GetBooking(
            CancellationToken cancellationToken,
            [Description("Required: the booking's 24-character hexadecimal ID.")] string? id = null)
        {
            var request = http.HttpContext?.Request;
            var actor = request is null ? null : validator.Validate(request, CalendarDelegationValidator.BookingsReadScope);
            if (actor is null)
                return Error("UNAUTHORIZED", "Valid booking-read delegation is required.");

            if (id is not { Length: 24 } || !ObjectId.TryParse(id, out var bookingId))
                return Error("INVALID_BOOKING_ID", "Provide a 24-character hexadecimal booking ID.");

            var canonicalId = bookingId.ToString();
            var result = await bookings.GetVisibleBookingAsync(canonicalId, actor, cancellationToken);
            if (result is null)
                return Error("BOOKING_NOT_FOUND", "No visible booking was found with that ID.");

            return Reply(new BookingToolResult(
                canonicalId, result.TaskMasterId, result.TaskMasterUsername, result.RequesterUsername,
                result.SlotStart, result.SlotEnd, result.DurationHours,
                result.Status, result.EscrowStatus, result.OfferedRatePerHour));
        }

        private static CallToolResult Error(string code, string message) =>
            Reply(new { code, message }, isError: true);

        private static CallToolResult Reply<T>(T value, bool isError = false)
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
