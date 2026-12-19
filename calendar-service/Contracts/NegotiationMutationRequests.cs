using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace calendar_service.Contracts;

public class NegotiationPrecondition
{
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    [Range(1, int.MaxValue)]
    public required int ExpectedOfferVersion { get; init; }

    [Required]
    public required string ExpectedStatus { get; init; }
}

public sealed class ReviseNegotiationRequest : NegotiationPrecondition
{
    public required DateTime SlotStartUtc { get; init; }
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public required int DurationHours { get; init; }
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public required decimal RatePerHour { get; init; }
    public required string Currency { get; init; }
    public required DateTime ExpiresAtUtc { get; init; }
    public string? Message { get; init; }
}
