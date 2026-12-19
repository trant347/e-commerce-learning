using System.Text.Json.Serialization;

namespace calendar_service.Contracts;

public sealed class CreateNegotiationRequest
{
    public required string TaskMasterId { get; init; }
    public required DateTime SlotStartUtc { get; init; }
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public required int DurationHours { get; init; }
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public required decimal RatePerHour { get; init; }
    public required string Currency { get; init; }
    public required DateTime ExpiresAtUtc { get; init; }
    public string? Message { get; init; }
}
