using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moq;
using notification_service.Contracts;
using notification_service.DAO;
using notification_service.Model;
using notification_service.Services;
using Xunit;

namespace notification_service.Tests;

public sealed class NegotiationNotificationContractTests
{
    [Fact]
    public async Task MapsCalendarFixturesToIntendedRecipientsAndSuppressesUnsentTaskMasterNotifications()
    {
        var transitionFixtures = JsonNode.Parse(Fixture("transitions.v1.json"))!.AsArray();
        var examples = new (JsonNode Body, string[] Recipients)[]
        {
            (JsonNode.Parse(Fixture("offered.v1.manual.json"))!, ["provider"]),
            (JsonNode.Parse(Fixture("offered.v1.approved.json"))!, ["provider"]),
            (transitionFixtures[0]!, ["requester"]),
            (transitionFixtures[1]!, ["provider"]),
            (transitionFixtures[2]!, ["requester", "provider"]),
            (transitionFixtures[3]!, ["requester"]),
            (transitionFixtures[4]!, ["requester", "provider"]),
            (transitionFixtures[5]!, ["requester"])
        };
        foreach (var (body, recipients) in examples)
        {
            var message = Decode(body);
            var sent = await SendAsync(message);
            Assert.Equal(recipients.Order(), sent.Select(item => item.RecipientEmail).Order());
            Assert.All(sent, item =>
            {
                Assert.Equal(message.EventType, item.Type);
                Assert.Equal(message.OccurredAt, item.Timestamp);
                Assert.Equal("Pending", item.NotificationStatus);
                Assert.Contains(message.EventId.ToString("D"), item.Id);
            });
        }

        var expired = Decode(transitionFixtures[4]!);
        var unsent = expired with { Payload = expired.Payload with { WasSent = false } };
        Assert.Equal("requester", Assert.Single(await SendAsync(unsent)).RecipientEmail);

        var sameRecipient = expired with { RequesterUsername = " Provider ", TaskMasterUsername = "PROVIDER" };
        Assert.Equal("provider", Assert.Single(await SendAsync(sameRecipient)).RecipientEmail);
    }

    [Theory]
    [InlineData("schemaVersion", "2", "Unsupported")]
    [InlineData("eventType", "\"NOT_A_NEGOTIATION\"", "type")]
    [InlineData("eventId", "\"not-a-uuid\"", "eventId")]
    [InlineData("occurredAt", "\"2026-12-10T12:30:45+01:00\"", "UTC")]
    [InlineData("negotiationVersion", "0", "negotiationVersion")]
    [InlineData("requesterUsername", "\"  \"", "requesterUsername")]
    [InlineData("taskMasterId", "null", "taskMasterId")]
    [InlineData("actionId", "\"invalid action\"", "actionId")]
    [InlineData("payload", "{}", "offerId")]
    [InlineData("payload", "{\"offerId\":\"id\",\"expiresAtUtc\":\"2026-12-11T11:00:00Z\",\"wasSent\":true}", "wasSent")]
    [InlineData("extra", "true", "unknown or duplicate")]
    public void RejectsMalformedOrUnsupportedEnvelope(string field, string json, string reason)
    {
        var body = JsonNode.Parse(Fixture("offered.v1.manual.json"))!;
        body[field] = JsonNode.Parse(json);
        var error = Assert.Throws<JsonException>(() => Decode(body));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void RejectsMissingSendEvidenceWrongKeyDuplicatePropertyAndInvalidUtf8()
    {
        var transitions = JsonNode.Parse(Fixture("transitions.v1.json"))!.AsArray();
        var expired = transitions[4]!;
        expired["payload"]!.AsObject().Remove("wasSent");
        Assert.Contains("requires wasSent", Assert.Throws<JsonException>(() => Decode(expired)).Message);
        var fixture = Fixture("offered.v1.manual.json");
        var key = Encoding.UTF8.GetBytes(JsonNode.Parse(fixture)!["negotiationId"]!.GetValue<string>());
        Assert.Contains("Kafka key", Assert.Throws<JsonException>(
            () => NegotiationEventV1.Decode("wrong-key"u8.ToArray(), Encoding.UTF8.GetBytes(fixture))).Message);
        var duplicate = fixture.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"schemaVersion\": 1,");
        Assert.Contains("duplicate", Assert.Throws<JsonException>(
            () => NegotiationEventV1.Decode(key, Encoding.UTF8.GetBytes(duplicate))).Message);
        Assert.Contains("UTF-8", Assert.Throws<JsonException>(() => NegotiationEventV1.Decode(key, [0xFF])).Message);
    }

    private static async Task<List<NotificationEventModel>> SendAsync(NegotiationEventV1 message)
    {
        var sent = new List<NotificationEventModel>();
        var store = new Mock<INegotiationNotificationStore>();
        store.Setup(s => s.TryInsertAsync(It.IsAny<NotificationEventModel>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var stream = new Mock<INotificationService>();
        stream.Setup(s => s.SendNotificationAsync(It.IsAny<NotificationEventModel>()))
            .Callback<NotificationEventModel>(sent.Add).Returns(Task.CompletedTask);
        await new NegotiationNotificationProcessor(store.Object, stream.Object).ProcessAsync(message, CancellationToken.None);
        return sent;
    }

    private static NegotiationEventV1 Decode(JsonNode body) =>
        NegotiationEventV1.Decode(Encoding.UTF8.GetBytes(body["negotiationId"]!.GetValue<string>()),
            Encoding.UTF8.GetBytes(body.ToJsonString()));

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "NegotiationEventFixtures", name));
}
