using System.Diagnostics;
using calendar_service.Services.DAO;
using Confluent.Kafka;
using MongoDB.Driver;

namespace calendar_service.MessageQueue;

public sealed class NegotiationOutboxWorker(
    NegotiationRepository repository,
    INegotiationEventProducer producer,
    ILogger<NegotiationOutboxWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(10);
    private const int BatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        var recovered = false;
        try
        {
            do
            {
                try
                {
                    if (!recovered)
                    {
                        var result = await repository.RecoverUnscheduledEventsAsync(stoppingToken);
                        recovered = true;
                        if (result.ModifiedCount > 0)
                            logger.LogInformation("Scheduled {Count} negotiations with legacy pending events", result.ModifiedCount);
                    }

                    await RunOnceAsync(stoppingToken);
                }
                catch (MongoException ex)
                {
                    logger.LogError(ex, "Negotiation outbox pass failed; retrying on the next poll");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var dueIds = await repository.FindDueForDispatchAsync(DateTime.UtcNow, BatchSize, cancellationToken);
        foreach (var id in dueIds)
        {
            var claimStarted = Stopwatch.GetTimestamp();
            var claim = await repository.TryClaimDispatchAsync(id, LeaseDuration, cancellationToken);
            if (claim is not null)
                await DispatchAsync(claim, claimStarted, cancellationToken);
        }
    }

    private async Task DispatchAsync(
        NegotiationRepository.DispatchClaim claim, long claimStarted, CancellationToken stoppingToken)
    {
        var eventId = claim.Entry.Envelope.EventId;
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        if (!SetLeaseDeadline(lease, claimStarted))
        {
            logger.LogWarning("Negotiation event {EventId} claim returned too late to publish", eventId);
            return;
        }

        KafkaException? failure = null;
        var renewals = RenewLeaseAsync(claim, lease);
        try
        {
            await producer.PublishAsync(claim.Entry, lease.Token);
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Stopped waiting for negotiation event {EventId} publication after losing its lease", eventId);
            return;
        }
        catch (KafkaException ex)
        {
            failure = ex;
        }
        finally
        {
            await lease.CancelAsync();
            await renewals;
        }

        if (failure is not null)
        {
            var delay = TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Clamp(claim.Attempt - 1, 0, 6)));
            var rescheduled = await repository.RetryDispatchAsync(claim, delay, stoppingToken);
            logger.LogWarning(failure,
                "Negotiation event {EventId} publication failed; retry scheduled by this owner: {Rescheduled}",
                eventId, rescheduled);
        }
        else if (!await repository.MarkDispatchedAsync(claim, stoppingToken))
        {
            logger.LogWarning("Kafka confirmed negotiation event {EventId}, but its dispatch lease is no longer current", eventId);
        }
    }

    private async Task RenewLeaseAsync(NegotiationRepository.DispatchClaim claim, CancellationTokenSource lease)
    {
        using var timer = new PeriodicTimer(RenewInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(lease.Token))
            {
                var started = Stopwatch.GetTimestamp();
                if (!await repository.RenewDispatchAsync(claim, LeaseDuration, lease.Token) || !SetLeaseDeadline(lease, started))
                {
                    logger.LogWarning("Negotiation event {EventId} dispatch lease expired or changed", claim.Entry.Envelope.EventId);
                    await lease.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested)
        {
        }
        catch (MongoException ex)
        {
            logger.LogWarning(ex, "Could not renew negotiation event {EventId} dispatch lease", claim.Entry.Envelope.EventId);
            await lease.CancelAsync();
        }
    }

    private static bool SetLeaseDeadline(CancellationTokenSource lease, long writeStarted)
    {
        // Measure from before the lease write, so network time never extends the local deadline.
        var remaining = LeaseDuration - Stopwatch.GetElapsedTime(writeStarted);
        if (remaining <= TimeSpan.Zero || lease.IsCancellationRequested)
            return false;
        lease.CancelAfter(remaining);
        return true;
    }
}
