using System.Diagnostics;
using System.Text;
using System.Text.Json;
using calendar_service.Contracts;
using calendar_service.Model;
using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace calendar_service.MessageQueue;

public interface INegotiationEventProducer
{
    Task PublishAsync(NegotiationOutboxEntry entry, CancellationToken cancellationToken);
}

public sealed class NegotiationEventProducer(IOptions<KafkaProducerConfig> options) : INegotiationEventProducer, IDisposable
{
    public const string Topic = "negotiation-events";
    private static readonly ActivitySource ActivitySource = new("Kafka.Producer");

    private readonly IProducer<string, string> _producer = new ProducerBuilder<string, string>(new ProducerConfig
    {
        BootstrapServers = options.Value.BootstrapServers,
        ClientId = (options.Value.ClientId ?? "calendar-service") + "-negotiation-outbox",
        Acks = Acks.All,
        EnableIdempotence = true,
        AllowAutoCreateTopics = false,
        MessageTimeoutMs = 10_000
    }).Build();

    public async Task PublishAsync(NegotiationOutboxEntry entry, CancellationToken cancellationToken)
    {
        var message = new Message<string, string>
        {
            Key = entry.Key,
            Value = JsonSerializer.Serialize(entry.Envelope, NegotiationEventV1.JsonOptions)
        };
        if (entry.TraceParent is { } traceParent)
            message.Headers = new Headers { { "traceparent", Encoding.UTF8.GetBytes(traceParent) } };

        using var activity = ActivitySource.StartActivity($"{Topic} publish", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.destination.name", Topic);
        activity?.SetTag("messaging.kafka.message.key", entry.Key);

        cancellationToken.ThrowIfCancellationRequested();
        var delivery = await _producer.ProduceAsync(Topic, message, cancellationToken);
        if (delivery.Status != PersistenceStatus.Persisted)
            throw new KafkaException(new Error(ErrorCode.Local_Fail,
                $"Kafka did not confirm negotiation event {entry.Envelope.EventId}; status={delivery.Status}."));
    }

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
    }
}
