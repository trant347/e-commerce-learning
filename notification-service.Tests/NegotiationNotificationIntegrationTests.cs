using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using notification_service.DAO;
using notification_service.Model;
using notification_service.Services;
using Xunit;
using CalendarEvent = notification_service.Contracts.NegotiationEventV1;

namespace notification_service.Tests;

public sealed class IsolatedNegotiationNotificationFactAttribute : FactAttribute
{
    public IsolatedNegotiationNotificationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOTIFICATION_NEGOTIATION_TEST_MONGO"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOTIFICATION_NEGOTIATION_TEST_KAFKA")))
            Skip = "Set the isolated notification test MongoDB and Kafka endpoints with negotiation-events and notification-events provisioned.";
    }
}

public sealed class NegotiationNotificationIntegrationTests
{
    private const string TraceParent = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb-01";

    [IsolatedNegotiationNotificationFact]
    public async Task CalendarFixturesReachTheInboxAndSseWithDurableOffsetsAndDeadLetters()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        var bootstrap = Environment.GetEnvironmentVariable("NOTIFICATION_NEGOTIATION_TEST_KAFKA")!;
        var mongo = new MongoClient(Environment.GetEnvironmentVariable("NOTIFICATION_NEGOTIATION_TEST_MONGO"));
        var unique = Guid.NewGuid().ToString("N");
        var requester = $"requester-{unique}";
        var provider = $"provider-{unique}";
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap, Acks = Acks.All }).Build();
        using var offsetReader = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = NegotiationNotificationWorker.GroupId, EnableAutoCommit = false
        }).Build();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        var deadLetterTopicExists = admin.GetMetadata(NegotiationNotificationWorker.DeadLetterTopic, TimeSpan.FromSeconds(5))
            .Topics.Any(t => !t.Error.IsError);
        var durableStore = new NegotiationNotificationStore(mongo);
        var fault = new RecipientFailureStore(durableStore, provider);
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["KafkaConsumerConfig:Topic:0"] = "notification-events";
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers().AddApplicationPart(typeof(NotificationController).Assembly);
        builder.Services.AddSingleton<IMongoClient>(mongo);
        builder.Services.AddScoped<IMongoDbService, MongoDbService>();
        builder.Services.AddScoped<INotificationService, NotificationService>();
        builder.Services.AddSingleton<INegotiationNotificationStore>(fault);
        builder.Services.AddSingleton<INotificationStreamer, ObservedStreamer>();
        builder.Services.AddScoped<NegotiationNotificationProcessor>();
        var workerLog = new WorkerLog();
        builder.Services.AddSingleton<ILogger<NegotiationNotificationWorker>>(workerLog);
        builder.Services.AddSingleton(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = $"legacy-notifications-{unique}", AutoOffsetReset = AutoOffsetReset.Earliest
        });
        builder.Services.AddHostedService<NegotiationNotificationWorker>();
        builder.Services.AddHostedService<NotificationConsumerWorker>();
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync(token);
        var endpoint = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(endpoint) };
        var streamReady = (ObservedStreamer)app.Services.GetRequiredService<INotificationStreamer>();
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var liveRequest = http.GetAsync($"/api/notification/{provider.ToUpperInvariant()}/stream",
                HttpCompletionOption.ResponseHeadersRead, subscription.Token);
            await streamReady.Subscribed.Task.WaitAsync(token);
            await CreateAsync(CalendarEvent.Offered);
            using var response = await liveRequest;
            response.EnsureSuccessStatusCode();
            using var frames = new StreamReader(await response.Content.ReadAsStreamAsync(token));
            var offered = await ReadFrameAsync(frames, token);
            Assert.Equal(CalendarEvent.Offered, offered.Type);
            Assert.Equal(offered.Id, Assert.Single(await InboxAsync(provider)).Id);

            var agreed = await CreateAsync(CalendarEvent.Agreed);
            await fault.Failed.Task.WaitAsync(token);
            var duplicate = await SendAsync(agreed);
            var agreedId = agreed["eventId"]!.GetValue<string>();
            var later = agreed.DeepClone();
            var laterId = Guid.NewGuid().ToString();
            later["eventType"] = CalendarEvent.Cancelled;
            later["eventId"] = laterId;
            var laterDelivery = await SendAsync(later);
            Assert.Equal(duplicate.TopicPartition, laterDelivery.TopicPartition);
            Assert.Contains(await InboxAsync(requester), item => item.Id!.Contains(agreedId));
            Assert.DoesNotContain(await InboxAsync(provider), item => item.Id!.Contains(agreedId));
            Assert.DoesNotContain(await InboxAsync(requester), item => item.Id!.Contains(laterId));
            var blockedOffset = CurrentOffset(duplicate.TopicPartition);
            Assert.True(blockedOffset == Offset.Unset || blockedOffset < duplicate.Offset);

            fault.Release();
            var agreedFrame = await ReadFrameAsync(frames, token);
            var laterFrame = await ReadFrameAsync(frames, token);
            Assert.Contains(agreedId, agreedFrame.Id);
            Assert.Contains(laterId, laterFrame.Id);
            await WaitForAsync(() => Task.FromResult(CurrentOffset(duplicate.TopicPartition) > laterDelivery.Offset), token);
            Assert.Single((await InboxAsync(requester)).Where(item => item.Id!.Contains(agreedId)));
            Assert.Single((await InboxAsync(provider)).Where(item => item.Id!.Contains(agreedId)));

            await CreateAsync(CalendarEvent.Countered);
            await CreateAsync(CalendarEvent.Declined);
            await CreateAsync(CalendarEvent.Expired, wasSent: true);
            await CreateAsync(CalendarEvent.Cancelled, wasSent: true);
            await CreateAsync(CalendarEvent.Expired, wasSent: false);
            await CreateAsync(CalendarEvent.Cancelled, wasSent: false);
            await WaitForAsync(async () => (await InboxAsync(requester)).Length == 8
                && (await InboxAsync(provider)).Length == 5, token);
            Assert.Equal(new[] { CalendarEvent.Countered, CalendarEvent.Declined, CalendarEvent.Agreed,
                CalendarEvent.Cancelled, CalendarEvent.Cancelled, CalendarEvent.Cancelled, CalendarEvent.Expired, CalendarEvent.Expired }.Order(),
                (await InboxAsync(requester)).Select(n => n.Type).Order());
            Assert.Equal(new[] { CalendarEvent.Offered, CalendarEvent.Agreed, CalendarEvent.Cancelled,
                CalendarEvent.Cancelled, CalendarEvent.Expired }.Order(), (await InboxAsync(provider)).Select(n => n.Type).Order());

            var malformed = await SendBodyAsync(agreed["negotiationId"]!.GetValue<string>(), "{", TraceParent);
            var unsupportedBody = agreed.DeepClone();
            unsupportedBody["schemaVersion"] = 2;
            var unsupported = await SendAsync(unsupportedBody);
            if (!deadLetterTopicExists)
            {
                await workerLog.PublishFailed.Task.WaitAsync(token);
                Assert.Equal(malformed.Offset, CurrentOffset(malformed.TopicPartition));
                await admin.CreateTopicsAsync([new TopicSpecification
                {
                    Name = NegotiationNotificationWorker.DeadLetterTopic, NumPartitions = 3, ReplicationFactor = 1
                }]);
            }

            using var deadLetters = new ConsumerBuilder<string, string>(new ConsumerConfig
            {
                BootstrapServers = bootstrap, GroupId = $"dlq-test-{unique}", AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false
            }).Build();
            deadLetters.Subscribe(NegotiationNotificationWorker.DeadLetterTopic);
            foreach (var (source, reason) in new[] { (malformed, "JSON"), (unsupported, "Unsupported") })
            {
                ConsumeResult<string, string> dead;
                do { dead = deadLetters.Consume(token); }
                while (dead.Message.Key != source.Message.Key
                    || Header(dead, "notification-dlq-offset") != source.Offset.Value.ToString(CultureInfo.InvariantCulture));
                Assert.Equal(source.Message.Value, dead.Message.Value);
                Assert.Equal(TraceParent, Header(dead, "traceparent"));
                Assert.Equal(NegotiationNotificationWorker.Topic, Header(dead, "notification-dlq-topic"));
                Assert.Contains(reason, Header(dead, "notification-dlq-reason"), StringComparison.OrdinalIgnoreCase);
            }
            await WaitForAsync(() => Task.FromResult(CurrentOffset(unsupported.TopicPartition) > unsupported.Offset), token);

            var legacy = JsonSerializer.Serialize(new
            {
                recipientUsername = provider.ToUpperInvariant(), message = "Existing notification",
                type = "LEGACY_TEST", timestamp = DateTime.UtcNow
            });
            await producer.ProduceAsync("notification-events", new Message<string, string> { Key = provider, Value = legacy }, token);
            await WaitForAsync(async () => (await InboxAsync(provider)).Any(item => item.Message == "Existing notification"), token);
            Assert.Equal(6, (await InboxAsync(provider)).Length);
        }
        finally
        {
            subscription.Cancel();
            await app.StopAsync();
            await mongo.GetDatabase("NotificationDB").GetCollection<NotificationEventModel>("Notifications")
                .DeleteManyAsync(n => n.RecipientEmail == requester || n.RecipientEmail == provider);
        }

        async Task<JsonNode> CreateAsync(string eventType, bool? wasSent = null)
        {
            var body = eventType == CalendarEvent.Offered
                ? JsonNode.Parse(Fixture("offered.v1.manual.json"))!
                : JsonNode.Parse(Fixture("transitions.v1.json"))!.AsArray().Single(n => n!["eventType"]!.GetValue<string>() == eventType)!;
            body["eventId"] = Guid.NewGuid().ToString();
            body["negotiationId"] = ObjectId.GenerateNewId().ToString();
            body["requesterUsername"] = requester;
            body["taskMasterUsername"] = provider.ToUpperInvariant();
            if (wasSent.HasValue)
                body["payload"]!["wasSent"] = wasSent.Value;
            await SendAsync(body);
            return body;
        }

        async Task<NotificationEventModel[]> InboxAsync(string username) =>
            await http.GetFromJsonAsync<NotificationEventModel[]>($"/api/notification/{username}", token) ?? [];
        Task<DeliveryResult<string, string>> SendAsync(JsonNode value) =>
            SendBodyAsync(value["negotiationId"]!.GetValue<string>(), value.ToJsonString(), TraceParent);
        Task<DeliveryResult<string, string>> SendBodyAsync(string key, string json, string trace) =>
            producer.ProduceAsync(NegotiationNotificationWorker.Topic, new Message<string, string>
            {
                Key = key, Value = json, Headers = new Headers { { "traceparent", Encoding.UTF8.GetBytes(trace) } }
            }, token);
        Offset CurrentOffset(TopicPartition partition) =>
            Assert.Single(offsetReader.Committed([partition], TimeSpan.FromSeconds(5))).Offset;
    }

    [IsolatedNegotiationNotificationFact]
    public async Task ConcurrentDeliveryInsertsExactlyOneDurableNotificationPerNormalizedRecipient()
    {
        var mongo = new MongoClient(Environment.GetEnvironmentVariable("NOTIFICATION_NEGOTIATION_TEST_MONGO"));
        var recipient = $"provider-{Guid.NewGuid():N}";
        var messages = mongo.GetDatabase("NotificationDB").GetCollection<NotificationEventModel>("Notifications");
        var store = new NegotiationNotificationStore(mongo);
        var stream = new Mock<INotificationService>();
        stream.Setup(s => s.SendNotificationAsync(It.IsAny<NotificationEventModel>())).Returns(Task.CompletedTask);
        var processor = new NegotiationNotificationProcessor(store, stream.Object);
        var body = Fixture("offered.v1.manual.json");
        var envelope = CalendarEvent.Decode("507f1f77bcf86cd799439011"u8.ToArray(), Encoding.UTF8.GetBytes(body));
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => processor.ProcessAsync(envelope with
            {
                TaskMasterUsername = i % 2 == 0 ? recipient : $" {recipient.ToUpperInvariant()} "
            }, CancellationToken.None)));
            Assert.Single(await messages.Find(n => n.RecipientEmail == recipient).ToListAsync());
            stream.Verify(s => s.SendNotificationAsync(It.IsAny<NotificationEventModel>()), Times.Once);
        }
        finally
        {
            await messages.DeleteManyAsync(n => n.RecipientEmail == recipient);
        }
    }

    private static string Header(ConsumeResult<string, string> message, string key) =>
        Encoding.UTF8.GetString(message.Message.Headers.GetLastBytes(key));

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "NegotiationEventFixtures", name));

    private static async Task WaitForAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition())
            await Task.Delay(TimeSpan.FromMilliseconds(100), token);
    }

    private static async Task<NotificationStreamedEvent> ReadFrameAsync(StreamReader stream, CancellationToken token)
    {
        while (await stream.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                return JsonSerializer.Deserialize<NotificationStreamedEvent>(line[6..], new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        throw new EndOfStreamException("The notification stream ended before delivering an event.");
    }

    private sealed class RecipientFailureStore(INegotiationNotificationStore durableStore, string affected) : INegotiationNotificationStore
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _released.TrySetResult();

        public Task<bool> TryInsertAsync(NotificationEventModel notification, CancellationToken cancellationToken)
        {
            if (!_released.Task.IsCompleted && notification.RecipientEmail == affected && notification.Type == CalendarEvent.Agreed)
            {
                Failed.TrySetResult();
                throw new MongoException("Injected transient failure before saving the second recipient.");
            }
            return durableStore.TryInsertAsync(notification, cancellationToken);
        }
    }

    private sealed class ObservedStreamer : INotificationStreamer
    {
        private readonly NotificationStreamer _streamer = new(NullLogger<NotificationStreamer>.Instance);
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StreamToClientAsync(string userId, PipeWriter writer, CancellationToken cancellationToken)
        {
            var stream = _streamer.StreamToClientAsync(userId, writer, cancellationToken);
            Subscribed.TrySetResult();
            return stream;
        }

        public Task SendNotificationAsync(string userId, NotificationStreamedEvent message) =>
            _streamer.SendNotificationAsync(userId, message);
    }

    private sealed class WorkerLog : ILogger<NegotiationNotificationWorker>
    {
        public TaskCompletionSource PublishFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is ProduceException<byte[], byte[]>)
                PublishFailed.TrySetResult();
        }
    }
}
