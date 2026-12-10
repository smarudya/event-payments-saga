using Microsoft.Extensions.Options;

namespace Payments.Api.Infrastructure;

public sealed class OutboxOptions
{
    public bool Enabled { get; set; } = true;
    public int PollIntervalMs { get; set; } = 500;
    public int BatchSize { get; set; } = 50;
}

public interface IEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken);
}

public sealed class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Published {EventType} {MessageId} for payment {PaymentId}: {Payload}",
            message.Type, message.Id, message.AggregateId, message.Payload);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Relays committed outbox rows to the publisher. Delivery is at-least-once: a crash between
/// publish and mark-dispatched re-sends the message, so consumers must dedupe on message id.
/// </summary>
public sealed class OutboxDispatcher(
    IPaymentStore store,
    IEventPublisher publisher,
    TimeProvider clock,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<int> DispatchPendingAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var dispatched = 0;
            foreach (var message in store.GetPendingOutbox(options.Value.BatchSize))
            {
                try
                {
                    await publisher.PublishAsync(message, cancellationToken);
                    store.MarkDispatched(message.Id, clock.GetUtcNow());
                    dispatched++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    store.MarkDispatchFailed(message.Id, ex.Message);
                    logger.LogWarning(ex, "Outbox publish failed for {MessageId}; will retry", message.Id);
                }
            }

            return dispatched;
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.PollIntervalMs), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await DispatchPendingAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }
}
