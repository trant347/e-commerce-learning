using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using MongoDB.Driver;
using notification_service.Contracts;
using notification_service.Services;

namespace notification_service;

public sealed class NegotiationNotificationWorker(
    ConsumerConfig legacyConfig, IServiceScopeFactory scopes, ILogger<NegotiationNotificationWorker> logger) : BackgroundService
{
    public const string Topic = "negotiation-events";
    public const string GroupId = "notification-service-negotiation-events-v1";
    public const string DeadLetterTopic = "negotiation-events.notification.dlq";
    private static readonly ActivitySource ActivitySource = new("Kafka.Consumer");
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var deadLetters = new ProducerBuilder<byte[], byte[]>(new ProducerConfig
        {
            BootstrapServers = legacyConfig.BootstrapServers,
            AllowAutoCreateTopics = false,
            Acks = Acks.All,
            EnableIdempotence = true,
            MessageTimeoutMs = 10_000
        }).Build();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ConsumeAsync(deadLetters, stoppingToken);
                }
                catch (KafkaException ex)
                {
                    logger.LogWarning(ex, "Negotiation notification consumer lost its Kafka position; rejoining from committed offsets");
                    await Task.Delay(RetryDelay, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ConsumeAsync(IProducer<byte[], byte[]> deadLetters, CancellationToken stoppingToken)
    {
        using var consumer = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
        {
            BootstrapServers = legacyConfig.BootstrapServers,
            GroupId = GroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            AllowAutoCreateTopics = false,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false
        }).Build();
        consumer.Subscribe(Topic);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var result = consumer.Consume(stoppingToken);
                using var activity = StartActivity(result);
                try
                {
                    await ProcessAsync(result, deadLetters, stoppingToken);
                    consumer.Commit(result);
                }
                catch (Exception ex) when (ex is KafkaException or MongoException)
                {
                    logger.LogWarning(ex, "Negotiation notification at {Position} was not confirmed; retrying", result.TopicPartitionOffset);
                    // If the partition was revoked, Seek fails and the outer loop rejoins without committing past it.
                    consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(RetryDelay, stoppingToken);
                }
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    private async Task ProcessAsync(
        ConsumeResult<byte[], byte[]> result, IProducer<byte[], byte[]> deadLetters, CancellationToken cancellationToken)
    {
        NegotiationEventV1 message;
        try
        {
            message = NegotiationEventV1.Decode(result.Message.Key, result.Message.Value);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid negotiation notification event at {Position}; sending to {DeadLetterTopic}",
                result.TopicPartitionOffset, DeadLetterTopic);
            await DeadLetterAsync(result, ex.Message, deadLetters, cancellationToken);
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<NegotiationNotificationProcessor>();
        await processor.ProcessAsync(message, cancellationToken);
    }

    private static async Task DeadLetterAsync(ConsumeResult<byte[], byte[]> result, string reason,
        IProducer<byte[], byte[]> deadLetters, CancellationToken cancellationToken)
    {
        var headers = new Headers();
        if (result.Message.Headers is { } original)
        {
            foreach (var header in original.Where(header => !header.Key.StartsWith("notification-dlq-", StringComparison.Ordinal)))
                headers.Add(header.Key, header.GetValueBytes());
        }
        headers.Add("notification-dlq-topic", Encoding.UTF8.GetBytes(result.Topic));
        headers.Add("notification-dlq-partition", Encoding.UTF8.GetBytes(result.Partition.Value.ToString(CultureInfo.InvariantCulture)));
        headers.Add("notification-dlq-offset", Encoding.UTF8.GetBytes(result.Offset.Value.ToString(CultureInfo.InvariantCulture)));
        headers.Add("notification-dlq-reason", Encoding.UTF8.GetBytes(reason));
        var delivery = await deadLetters.ProduceAsync(DeadLetterTopic, new Message<byte[], byte[]>
        {
            Key = result.Message.Key,
            Value = result.Message.Value,
            Headers = headers
        }, cancellationToken);
        if (delivery.Status != PersistenceStatus.Persisted)
            throw new KafkaException(new Error(ErrorCode.Local_Fail, "Kafka did not confirm the negotiation notification dead letter."));
    }

    private static Activity? StartActivity(ConsumeResult<byte[], byte[]> result)
    {
        var headers = result.Message.Headers;
        ActivityContext.TryParse(HeaderText(headers, "traceparent"), HeaderText(headers, "tracestate"),
            isRemote: true, out var parent);
        var activity = ActivitySource.StartActivity($"{result.Topic} process", ActivityKind.Consumer, parent);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.destination.name", result.Topic);
        activity?.SetTag("messaging.operation", "process");
        return activity;
    }

    private static string? HeaderText(Headers? headers, string key) =>
        headers?.TryGetLastBytes(key, out var value) == true && value is not null ? Encoding.UTF8.GetString(value) : null;
}
