using System.Text.Json;
using System.Text.Json.Serialization;
using Payments.Api.Domain;

namespace Payments.Api.Infrastructure;

public sealed record OutboxMessage(
    Guid Id,
    string Type,
    Guid AggregateId,
    string Payload,
    DateTimeOffset OccurredAt,
    DateTimeOffset? DispatchedAt = null,
    int Attempts = 0,
    string? LastError = null);

public sealed record AuditEntry(
    long Sequence,
    Guid EventId,
    Guid PaymentId,
    string EventType,
    PaymentStatus? FromStatus,
    PaymentStatus ToStatus,
    string? Detail,
    DateTimeOffset OccurredAt);

public sealed class PaymentNotFoundException(Guid paymentId)
    : Exception($"Payment {paymentId} was not found.")
{
    public Guid PaymentId { get; } = paymentId;
}

public sealed class ConcurrencyException(Guid paymentId, int expectedVersion, int actualVersion)
    : Exception($"Payment {paymentId} was modified concurrently (expected v{expectedVersion}, found v{actualVersion}).");

public interface IPaymentStore
{
    Payment? Find(Guid paymentId);

    /// <summary>
    /// Persists the payment state together with its pending events as outbox and audit rows,
    /// as one unit of work guarded by optimistic concurrency on <see cref="Payment.Version"/>.
    /// </summary>
    void Commit(Payment payment);

    IReadOnlyList<AuditEntry> GetAudit(Guid? paymentId, int limit);
    IReadOnlyList<OutboxMessage> GetOutbox(Guid? aggregateId, bool pendingOnly);
    IReadOnlyList<OutboxMessage> GetPendingOutbox(int batchSize);
    void MarkDispatched(Guid messageId, DateTimeOffset dispatchedAt);
    void MarkDispatchFailed(Guid messageId, string error);
}

/// <summary>
/// Lab stand-in for a relational database. A single lock emulates the transaction that would
/// write the payment row, outbox rows and audit rows together.
/// </summary>
public sealed class InMemoryPaymentStore : IPaymentStore
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Payment> _payments = [];
    private readonly List<OutboxMessage> _outbox = [];
    private readonly List<AuditEntry> _audit = [];
    private long _auditSequence;

    public Payment? Find(Guid paymentId)
    {
        lock (_gate)
        {
            return _payments.TryGetValue(paymentId, out var payment) ? payment.Clone() : null;
        }
    }

    public void Commit(Payment payment)
    {
        lock (_gate)
        {
            var storedVersion = _payments.TryGetValue(payment.Id, out var existing) ? existing.Version : 0;
            if (storedVersion != payment.Version)
            {
                throw new ConcurrencyException(payment.Id, payment.Version, storedVersion);
            }

            payment.Version++;
            _payments[payment.Id] = payment.Clone();

            foreach (var e in payment.PendingEvents)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    e.EventId,
                    e.Type,
                    e.PaymentId,
                    payment.MerchantReference,
                    payment.Amount,
                    payment.Currency,
                    Status = e.ToStatus,
                    e.Detail,
                    e.OccurredAt
                }, PayloadJson);

                _outbox.Add(new OutboxMessage(e.EventId, e.Type, e.PaymentId, payload, e.OccurredAt));
                _audit.Add(new AuditEntry(
                    ++_auditSequence, e.EventId, e.PaymentId, e.Type, e.FromStatus, e.ToStatus, e.Detail, e.OccurredAt));
            }

            payment.ClearPendingEvents();
        }
    }

    public IReadOnlyList<AuditEntry> GetAudit(Guid? paymentId, int limit)
    {
        lock (_gate)
        {
            return _audit
                .Where(a => paymentId is null || a.PaymentId == paymentId)
                .OrderBy(a => a.Sequence)
                .Take(limit)
                .ToList();
        }
    }

    public IReadOnlyList<OutboxMessage> GetOutbox(Guid? aggregateId, bool pendingOnly)
    {
        lock (_gate)
        {
            return _outbox
                .Where(m => aggregateId is null || m.AggregateId == aggregateId)
                .Where(m => !pendingOnly || m.DispatchedAt is null)
                .ToList();
        }
    }

    public IReadOnlyList<OutboxMessage> GetPendingOutbox(int batchSize)
    {
        lock (_gate)
        {
            return _outbox.Where(m => m.DispatchedAt is null).Take(batchSize).ToList();
        }
    }

    public void MarkDispatched(Guid messageId, DateTimeOffset dispatchedAt) =>
        Update(messageId, m => m with { DispatchedAt = dispatchedAt, Attempts = m.Attempts + 1, LastError = null });

    public void MarkDispatchFailed(Guid messageId, string error) =>
        Update(messageId, m => m with { Attempts = m.Attempts + 1, LastError = error });

    private void Update(Guid messageId, Func<OutboxMessage, OutboxMessage> change)
    {
        lock (_gate)
        {
            var index = _outbox.FindIndex(m => m.Id == messageId);
            if (index >= 0)
            {
                _outbox[index] = change(_outbox[index]);
            }
        }
    }
}
