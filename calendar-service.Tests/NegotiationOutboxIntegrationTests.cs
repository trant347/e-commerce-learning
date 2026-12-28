using System.Diagnostics;
using System.Text;
using System.Text.Json;
using calendar_service.Contracts;
using calendar_service.MessageQueue;
using calendar_service.Model;
using calendar_service.Services.DAO;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace calendar_service.Tests;

public sealed class KafkaNegotiationFactAttribute : FactAttribute
{
    public KafkaNegotiationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CALENDAR_NEGOTIATION_TEST_MONGO"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CALENDAR_NEGOTIATION_TEST_KAFKA")))
            Skip = "Set the isolated Calendar test MongoDB and Kafka endpoints; Kafka must have negotiation-events provisioned.";
    }
}

public partial class NegotiationRepositoryMongoIntegrationTests
{
    private const string DispatchTime = nameof(Negotiation.NextDispatchAtUtc);
    private const string TraceParent = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb-01";
    private readonly CancellationToken _token = CancellationToken.None;
    private readonly ITestOutputHelper _output;

    public NegotiationRepositoryMongoIntegrationTests(ITestOutputHelper output) => _output = output;

    [MongoNegotiationFact]
    public async Task Outbox_PublishFailureBacksOffAndRetriesOldestBeforeSendingNewerWork()
    {
        var repository = Repository();
        var sent = await SendOfferAsync(repository);
        var first = Assert.Single(sent.PendingEvents!);
        var attempts = new List<NegotiationOutboxEntry>();
        var producer = new Mock<INegotiationEventProducer>();
        producer.Setup(p => p.PublishAsync(It.IsAny<NegotiationOutboxEntry>(), It.IsAny<CancellationToken>()))
            .Returns((NegotiationOutboxEntry entry, CancellationToken _) =>
            {
                attempts.Add(entry);
                return attempts.Count == 1
                    ? Task.FromException(new KafkaException(new Error(ErrorCode.Local_MsgTimedOut)))
                    : Task.CompletedTask;
            });
        using var worker = new NegotiationOutboxWorker(repository, producer.Object, NullLogger<NegotiationOutboxWorker>.Instance);

        await worker.RunOnceAsync(_token);
        var failed = (await repository.GetByIdAsync(sent.Id))!;
        Assert.Null(Assert.Single(failed.PendingEvents!).DispatchedAtUtc);
        Assert.NotNull(failed.NextDispatchAtUtc);
        Assert.Null(failed.DispatchLeaseToken);
        Assert.DoesNotContain(sent.Id, await repository.FindDueForDispatchAsync(failed.NextDispatchAtUtc.Value.AddMilliseconds(-1), 10, _token));

        var cancelled = await repository.TryUpdateStatusAsync(sent.Id, 1, Negotiation.StatusOffered, Negotiation.StatusCancelled);
        Assert.NotNull(cancelled);
        Assert.Equal(failed.NextDispatchAtUtc, cancelled.NextDispatchAtUtc);
        var second = cancelled.PendingEvents![1];

        await MoveDispatchTimeAsync(sent.Id, DateTime.UnixEpoch);
        await worker.RunOnceAsync(_token);
        var halfway = (await repository.GetByIdAsync(sent.Id))!;
        Assert.NotNull(halfway.PendingEvents![0].DispatchedAtUtc);
        Assert.Null(halfway.PendingEvents[1].DispatchedAtUtc);
        Assert.Equal(new[] { first, first }, attempts);
        await worker.RunOnceAsync(_token);

        var drained = (await repository.GetByIdAsync(sent.Id))!;
        Assert.Equal(new[] { first, first, second }, attempts);
        Assert.All(drained.PendingEvents!, e => Assert.NotNull(e.DispatchedAtUtc));
        Assert.Equal(cancelled.UpdatedAt, drained.UpdatedAt);
        Assert.Equal(cancelled.Status, drained.Status);
        Assert.Equal(cancelled.CurrentOfferVersion, drained.CurrentOfferVersion);
        Assert.Equal(cancelled.Offers, drained.Offers);
        Assert.False((await RawAsync(sent.Id)).Contains(DispatchTime));
    }

    [MongoNegotiationFact]
    public async Task Outbox_RenewalAndTakeoverFenceExpiredOwnersAndWrongEventIds()
    {
        var repository = Repository();
        var sent = await SendOfferAsync(repository);
        var original = await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), _token);
        Assert.NotNull(original);
        var expiry = (await repository.GetByIdAsync(sent.Id))!.NextDispatchAtUtc;
        var cancelled = await repository.TryUpdateStatusAsync(sent.Id, 1, Negotiation.StatusOffered, Negotiation.StatusCancelled);
        Assert.NotNull(cancelled);
        Assert.Equal(expiry, cancelled.NextDispatchAtUtc);
        Assert.True(await repository.RenewDispatchAsync(original, TimeSpan.FromMinutes(1), _token));
        Assert.True((await repository.GetByIdAsync(sent.Id))!.NextDispatchAtUtc > expiry);
        Assert.Null(await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), _token));
        Assert.False(await repository.MarkDispatchedAsync(original with { Entry = cancelled.PendingEvents![1] }, _token));

        await MoveDispatchTimeAsync(sent.Id, DateTime.UnixEpoch);
        Assert.False(await repository.RenewDispatchAsync(original, TimeSpan.FromMinutes(1), _token));
        Assert.False(await repository.MarkDispatchedAsync(original, _token));
        var successor = await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), _token);
        Assert.NotNull(successor);
        Assert.NotEqual(original.Token, successor.Token);
        Assert.Equal(original.Entry, successor.Entry);
        Assert.False(await repository.RetryDispatchAsync(original, TimeSpan.FromMinutes(1), _token));
        Assert.True(await repository.MarkDispatchedAsync(successor, _token));

        var next = await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), _token);
        Assert.NotNull(next);
        Assert.Equal(cancelled.PendingEvents[1], next.Entry);
        Assert.False(await repository.MarkDispatchedAsync(successor, _token));
        Assert.True(await repository.MarkDispatchedAsync(next, _token));
    }

    [MongoNegotiationFact]
    public async Task Outbox_WorkerRenewsLeaseWhileWaitingForKafkaConfirmation()
    {
        var repository = Repository();
        var sent = await SendOfferAsync(repository);
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new Mock<INegotiationEventProducer>();
        producer.Setup(p => p.PublishAsync(It.IsAny<NegotiationOutboxEntry>(), It.IsAny<CancellationToken>()))
            .Returns((NegotiationOutboxEntry _, CancellationToken token) =>
            {
                publishing.SetResult();
                return confirmed.Task.WaitAsync(token);
            });
        using var worker = new NegotiationOutboxWorker(repository, producer.Object, NullLogger<NegotiationOutboxWorker>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pass = worker.RunOnceAsync(deadline.Token);
        try
        {
            await publishing.Task.WaitAsync(deadline.Token);
            var claimed = (await repository.GetByIdAsync(sent.Id))!;
            var renewed = claimed;
            while (renewed.NextDispatchAtUtc == claimed.NextDispatchAtUtc)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
                renewed = (await repository.GetByIdAsync(sent.Id, deadline.Token))!;
            }

            Assert.True(renewed.NextDispatchAtUtc > claimed.NextDispatchAtUtc);
            Assert.Equal(claimed.DispatchLeaseToken, renewed.DispatchLeaseToken);
            Assert.Null(Assert.Single(renewed.PendingEvents!).DispatchedAtUtc);
        }
        finally
        {
            confirmed.TrySetResult();
            await pass;
        }

        Assert.NotNull(Assert.Single((await repository.GetByIdAsync(sent.Id))!.PendingEvents!).DispatchedAtUtc);
    }

    [MongoNegotiationFact]
    public async Task Outbox_LastAckRacingWithEnqueueLeavesNewWorkScheduled()
    {
        var repository = Repository();
        var sent = await SendOfferAsync(repository);
        var claim = await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), _token);
        Assert.NotNull(claim);

        var ack = repository.MarkDispatchedAsync(claim, _token);
        var enqueue = repository.TryUpdateStatusAsync(sent.Id, 1, Negotiation.StatusOffered, Negotiation.StatusCancelled);
        await Task.WhenAll(ack, enqueue);

        Assert.True(await ack);
        Assert.NotNull(await enqueue);
        Assert.Contains(sent.Id, await repository.FindDueForDispatchAsync(DateTime.UtcNow, 10, _token));
        var next = await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), _token);
        Assert.NotNull(next);
        Assert.Equal(NegotiationEventV1.Cancelled, next.Entry.Envelope.EventType);
    }

    [MongoNegotiationFact]
    public async Task Outbox_StartupRecoverySchedulesLegacyPendingButNotDeliveredHistory()
    {
        var repository = Repository();
        var legacy = await SendOfferAsync(repository);
        var delivered = await SendOfferAsync(repository);
        var claim = await repository.TryClaimDispatchAsync(delivered.Id, TimeSpan.FromSeconds(30), _token);
        Assert.NotNull(claim);
        Assert.True(await repository.MarkDispatchedAsync(claim, _token));
        await MoveDispatchTimeAsync(legacy.Id, null);
        var before = await RawAsync(legacy.Id);
        Assert.Empty(await repository.FindDueForDispatchAsync(DateTime.UtcNow, 10, _token));

        Assert.Equal(1, (await repository.RecoverUnscheduledEventsAsync(_token)).ModifiedCount);
        Assert.Equal(0, (await repository.RecoverUnscheduledEventsAsync(_token)).ModifiedCount);
        Assert.Equal(new[] { legacy.Id }, await repository.FindDueForDispatchAsync(DateTime.UtcNow, 10, _token));
        var recovered = await RawAsync(legacy.Id);
        Assert.True(recovered.Contains(DispatchTime));
        recovered.Remove(DispatchTime);
        Assert.Equal(before, recovered);
        Assert.False((await RawAsync(delivered.Id)).Contains(DispatchTime));
    }

    [MongoNegotiationFact]
    public async Task Outbox_DuePollUsesBoundedIndexScan()
    {
        const int limit = 10;
        var cutoff = DateTime.UtcNow;
        BsonDocument? wireFind = null;
        var settings = MongoClientSettings.FromConnectionString(Environment.GetEnvironmentVariable("CALENDAR_NEGOTIATION_TEST_MONGO")!);
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.CommandName == "find" && command.Command.Contains("hint"))
                wireFind = BsonSerializer.Deserialize<BsonDocument>(command.Command.ToBson());
        });
        var repository = Repository(new MongoClient(settings).GetDatabase(_databaseName));
        var inert = Enumerable.Range(0, 5_000).Select(_ => new BsonDocument("_id", ObjectId.GenerateNewId()));
        var future = Enumerable.Range(0, 1_000).Select(i => DispatchCandidate(cutoff.AddMinutes(i + 1)));
        var due = Enumerable.Range(1, 40).Select(i => DispatchCandidate(cutoff.AddSeconds(-i))).ToArray();
        await RawCollection.InsertManyAsync(inert.Concat(future).Concat(due));

        var ids = await repository.FindDueForDispatchAsync(cutoff, limit, _token);
        Assert.Equal(due.Reverse().Take(limit).Select(row => row["_id"].AsObjectId.ToString()), ids);
        Assert.NotNull(wireFind);
        var explainFind = new BsonDocument(new[] { "find", "filter", "sort", "projection", "hint", "limit" }
            .Select(wireFind.GetElement));
        var explain = await _database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "explain", explainFind },
            { "verbosity", "executionStats" }
        });
        var winningPlan = explain["queryPlanner"]["winningPlan"].ToJson();
        var stats = explain["executionStats"];
        _output.WriteLine($"{winningPlan}; returned={stats["nReturned"]}, keys={stats["totalKeysExamined"]}, documents={stats["totalDocsExamined"]}");
        Assert.DoesNotContain("COLLSCAN", winningPlan);
        Assert.Contains("negotiation_dispatch_due", winningPlan);
        Assert.Equal(limit, stats["nReturned"].AsInt32);
        Assert.InRange(stats["totalKeysExamined"].AsInt32, limit, limit + 1);
        Assert.InRange(stats["totalDocsExamined"].AsInt32, 0, limit);
    }

    [KafkaNegotiationFact]
    public async Task Outbox_KafkaReplaysSameWireEventAfterMissingAckThenPublishesNextOnSamePartition()
    {
        var bootstrap = Environment.GetEnvironmentVariable("CALENDAR_NEGOTIATION_TEST_KAFKA")!;
        using var producer = new NegotiationEventProducer(Options.Create(new KafkaProducerConfig { BootstrapServers = bootstrap }));
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = $"calendar-outbox-test-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        }).Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        consumer.Subscribe(NegotiationEventProducer.Topic);
        var repository = Repository();
        var sent = await SendOfferAsync(repository);
        var claim = await repository.TryClaimDispatchAsync(sent.Id, TimeSpan.FromSeconds(30), token);
        Assert.NotNull(claim);
        var cancelled = await repository.TryUpdateStatusAsync(sent.Id, 1, Negotiation.StatusOffered, Negotiation.StatusCancelled);
        Assert.NotNull(cancelled);
        await producer.PublishAsync(claim.Entry, token);
        Assert.All((await repository.GetByIdAsync(sent.Id))!.PendingEvents!, e => Assert.Null(e.DispatchedAtUtc));
        await MoveDispatchTimeAsync(sent.Id, DateTime.UnixEpoch);

        using var worker = new NegotiationOutboxWorker(repository, producer, NullLogger<NegotiationOutboxWorker>.Instance);
        await worker.RunOnceAsync(token);
        await worker.RunOnceAsync(token);
        var deliveries = new List<ConsumeResult<string, string>>();
        while (deliveries.Count < 3)
        {
            var message = consumer.Consume(token);
            if (message.Message.Key == sent.Id)
                deliveries.Add(message);
        }

        var expected = JsonSerializer.Serialize(claim.Entry.Envelope, NegotiationEventV1.JsonOptions);
        Assert.Equal(expected, deliveries[0].Message.Value);
        Assert.Equal(expected, deliveries[1].Message.Value);
        Assert.Equal(JsonSerializer.Serialize(cancelled.PendingEvents![1].Envelope, NegotiationEventV1.JsonOptions),
            deliveries[2].Message.Value);
        Assert.All(deliveries, delivery => Assert.Equal(deliveries[0].Partition, delivery.Partition));
        Assert.NotNull(claim.Entry.TraceParent);
        Assert.All(deliveries.Take(2), delivery => Assert.Equal(claim.Entry.TraceParent,
            Encoding.UTF8.GetString(delivery.Message.Headers.GetLastBytes("traceparent"))));
        Assert.True(deliveries[0].Offset < deliveries[1].Offset && deliveries[1].Offset < deliveries[2].Offset);
        Assert.All((await repository.GetByIdAsync(sent.Id))!.PendingEvents!, e => Assert.NotNull(e.DispatchedAtUtc));
    }

    private IMongoCollection<BsonDocument> RawCollection => _database.GetCollection<BsonDocument>("Negotiation");

    private static BsonDocument DispatchCandidate(DateTime due) => new()
    {
        { "_id", ObjectId.GenerateNewId() },
        { DispatchTime, due }
    };

    private Task MoveDispatchTimeAsync(string id, DateTime? time) =>
        RawCollection.UpdateOneAsync(new BsonDocument("_id", ObjectId.Parse(id)),
            time.HasValue ? Builders<BsonDocument>.Update.Set(DispatchTime, time.Value)
                : Builders<BsonDocument>.Update.Unset(DispatchTime));

    private static async Task<Negotiation> SendOfferAsync(NegotiationRepository repository)
    {
        var original = InitialNegotiation(status: Negotiation.StatusAwaitingRequesterApproval);
        await repository.CreateAsync(original);
        using var activity = new Activity("send negotiation offer").SetIdFormat(ActivityIdFormat.W3C).SetParentId(TraceParent).Start();
        var result = await repository.TryMarkSentAsync(original.Id, 1, original.Status, DateTime.UtcNow.AddDays(1));
        Assert.NotNull(result);
        return result;
    }
}
