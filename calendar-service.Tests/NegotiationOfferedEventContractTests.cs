using System.Text.Json;
using System.Text.Json.Nodes;
using calendar_service.Contracts;
using Xunit;

namespace calendar_service.Tests;

public sealed class NegotiationOfferedEventContractTests
{
    [Theory]
    [InlineData("manual", "c2b4b7f6-8163-470f-8953-a30eab7d1086", 12, 30, 45, 123,
        "507f1f77bcf86cd799439011", "464c4730-5cf0-45d1-9270-12b1a62953b1", null, null)]
    [InlineData("approved", "84830f1a-9df4-4552-95d9-dafd9d8a9542", 13, 5, 0, 0,
        "507f1f77bcf86cd799439012", "686d6d9d-8121-456b-8f14-a78dd246bfe0", "run-42", "action-17")]
    public void OfferedV1_RoundTripsSharedFixture(
        string fixture, string eventId, int hour, int minute, int second, int millisecond, string negotiationId,
        string offerId, string? agentRunId, string? actionId)
    {
        var expected = new NegotiationOfferedEventV1(eventId, NegotiationOfferedEventV1.Type,
            NegotiationOfferedEventV1.Version, new DateTime(2026, 12, 10, hour, minute, second, millisecond, DateTimeKind.Utc),
            negotiationId, "requester", "607f1f77bcf86cd799439012", "provider", 1,
            new NegotiationOfferedPayloadV1(offerId, new DateTime(2026, 12, 11, 11, 0, 0, DateTimeKind.Utc)),
            agentRunId, actionId);
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "NegotiationEventFixtures", $"offered.v1.{fixture}.json"));

        Assert.Equal(expected, JsonSerializer.Deserialize<NegotiationOfferedEventV1>(json, NegotiationOfferedEventV1.JsonOptions));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json),
            JsonSerializer.SerializeToNode(expected, NegotiationOfferedEventV1.JsonOptions)));
    }
}
