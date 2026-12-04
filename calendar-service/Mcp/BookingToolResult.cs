namespace calendar_service.Mcp
{
    public sealed record BookingToolResult(
        string Id, string TaskMasterId, string TaskMasterUsername, string RequesterUsername,
        DateTime SlotStart, DateTime SlotEnd, int DurationHours,
        string Status, string? EscrowStatus, decimal? OfferedRatePerHour)
    {
        internal static BookingToolResult From(calendar_service.Model.Booking booking) => new(
            booking.Id!, booking.TaskMasterId, booking.TaskMasterUsername, booking.RequesterUsername,
            booking.SlotStart, booking.SlotEnd, booking.DurationHours, booking.Status,
            booking.EscrowStatus, booking.OfferedRatePerHour);
    }
}
