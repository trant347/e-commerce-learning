using System.Text.Json;
using System.Text.Json.Nodes;
using calendar_service.Contracts;
using Xunit;

namespace calendar_service.Tests;

public sealed class NegotiationEventContractTests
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
        var expected = new NegotiationEventV1(eventId, NegotiationEventV1.Offered,
            NegotiationEventV1.Version, new DateTime(2026, 12, 10, hour, minute, second, millisecond, DateTimeKind.Utc),
            negotiationId, "requester", "607f1f77bcf86cd799439012", "provider", 1,
            new NegotiationOfferSnapshotV1(offerId, new DateTime(2026, 12, 11, 11, 0, 0, DateTimeKind.Utc)),
            agentRunId, actionId);
        var json = ReadFixture($"offered.v1.{fixture}.json");

        Assert.Equal(expected, JsonSerializer.Deserialize<NegotiationEventV1>(json, NegotiationEventV1.JsonOptions));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json),
            JsonSerializer.SerializeToNode(expected, NegotiationEventV1.JsonOptions)));
    }

    [Fact]
    public void TransitionsV1_RoundTripSharedFixturesWithOfferSnapshotAndSendEvidence()
    {
        var json = ReadFixture("transitions.v1.json");
        var events = Assert.IsType<NegotiationEventV1[]>(
            JsonSerializer.Deserialize<NegotiationEventV1[]>(json, NegotiationEventV1.JsonOptions));

        Assert.Equal(new[] { NegotiationEventV1.Countered, NegotiationEventV1.Offered, NegotiationEventV1.Agreed,
            NegotiationEventV1.Declined, NegotiationEventV1.Expired, NegotiationEventV1.Cancelled },
            events.Select(e => e.EventType));
        Assert.Equal(new bool?[] { true, true, true, true, true, false }, events.Select(e => e.Payload.WasSent));
        Assert.Equal(events[1].Payload, events[2].Payload);
        Assert.Equal(3, events[2].NegotiationVersion);
        Assert.NotEqual(events[1].EventId, events[2].EventId);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json),
            JsonSerializer.SerializeToNode(events, NegotiationEventV1.JsonOptions)));
    }

    private static string ReadFixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "NegotiationEventFixtures", name));
}
