namespace calendar_service.Mcp
{
    public sealed record BookingToolResult(
        string Id, string TaskMasterId, string TaskMasterUsername, string RequesterUsername,
        DateTime SlotStart, DateTime SlotEnd, int DurationHours,
        string Status, string? EscrowStatus, decimal? OfferedRatePerHour);
}
