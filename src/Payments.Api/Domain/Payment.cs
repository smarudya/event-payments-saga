namespace Payments.Api.Domain;

public enum PaymentStatus
{
    Initiated,
    Authorized,
    Captured,
    Failed
}

public enum CaptureMode
{
    Automatic,
    Manual
}

public static class PaymentEventTypes
{
    public const string Initiated = "payment.initiated";
    public const string Authorized = "payment.authorized";
    public const string AuthorizationDeclined = "payment.authorization_declined";
    public const string Captured = "payment.captured";
    public const string CaptureFailed = "payment.capture_failed";
    public const string AuthorizationVoided = "payment.authorization_voided";
    public const string CompensationFailed = "payment.compensation_failed";
}

public sealed record PaymentEvent(
    Guid EventId,
    string Type,
    Guid PaymentId,
    PaymentStatus? FromStatus,
    PaymentStatus ToStatus,
    string? Detail,
    DateTimeOffset OccurredAt);

public sealed class InvalidPaymentTransitionException(Guid paymentId, PaymentStatus current, string action)
    : InvalidOperationException($"Payment {paymentId} cannot '{action}' while in status {current}.")
{
    public Guid PaymentId { get; } = paymentId;
    public PaymentStatus Current { get; } = current;
}

/// <summary>
/// Payment aggregate. Every state change goes through a guarded method that raises a
/// <see cref="PaymentEvent"/>; the store persists the state, outbox and audit rows atomically.
/// Initiated -> Authorized -> Captured, with Failed reachable from Initiated (decline)
/// or Authorized (compensating void).
/// </summary>
public sealed class Payment
{
    private List<PaymentEvent> _pendingEvents = [];

    private Payment()
    {
    }

    public Guid Id { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = "";
    public string MerchantReference { get; private set; } = "";
    public CaptureMode CaptureMode { get; private set; }
    public PaymentStatus Status { get; private set; }
    public string? AuthorizationReference { get; private set; }
    public string? CaptureReference { get; private set; }
    public string? FailureReason { get; private set; }
    public bool Compensated { get; private set; }
    public bool RequiresReconciliation { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public int Version { get; internal set; }

    public IReadOnlyList<PaymentEvent> PendingEvents => _pendingEvents;

    public static Payment Initiate(
        decimal amount, string currency, string merchantReference, CaptureMode captureMode, DateTimeOffset now)
    {
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            Amount = amount,
            Currency = currency,
            MerchantReference = merchantReference,
            CaptureMode = captureMode,
            Status = PaymentStatus.Initiated,
            CreatedAt = now,
            UpdatedAt = now
        };
        payment.Raise(PaymentEventTypes.Initiated, null, PaymentStatus.Initiated, null, now);
        return payment;
    }

    public void EnsureStatus(PaymentStatus expected, string action)
    {
        if (Status != expected)
        {
            throw new InvalidPaymentTransitionException(Id, Status, action);
        }
    }

    public void Authorize(string authorizationReference, DateTimeOffset now)
    {
        EnsureStatus(PaymentStatus.Initiated, "authorize");
        AuthorizationReference = authorizationReference;
        TransitionTo(PaymentStatus.Authorized, PaymentEventTypes.Authorized, authorizationReference, now);
    }

    public void DeclineAuthorization(string reason, DateTimeOffset now)
    {
        EnsureStatus(PaymentStatus.Initiated, "decline");
        FailureReason = reason;
        TransitionTo(PaymentStatus.Failed, PaymentEventTypes.AuthorizationDeclined, reason, now);
    }

    public void Capture(string captureReference, DateTimeOffset now)
    {
        EnsureStatus(PaymentStatus.Authorized, "capture");
        CaptureReference = captureReference;
        RequiresReconciliation = false;
        TransitionTo(PaymentStatus.Captured, PaymentEventTypes.Captured, captureReference, now);
    }

    public void RecordCaptureFailure(string reason, DateTimeOffset now)
    {
        EnsureStatus(PaymentStatus.Authorized, "record capture failure");
        Raise(PaymentEventTypes.CaptureFailed, Status, Status, reason, now);
    }

    public void VoidAuthorization(string reason, DateTimeOffset now)
    {
        EnsureStatus(PaymentStatus.Authorized, "void");
        FailureReason = reason;
        Compensated = true;
        RequiresReconciliation = false;
        TransitionTo(PaymentStatus.Failed, PaymentEventTypes.AuthorizationVoided, reason, now);
    }

    public void RecordCompensationFailure(string reason, DateTimeOffset now)
    {
        EnsureStatus(PaymentStatus.Authorized, "record compensation failure");
        RequiresReconciliation = true;
        Raise(PaymentEventTypes.CompensationFailed, Status, Status, reason, now);
    }

    internal void ClearPendingEvents() => _pendingEvents = [];

    internal Payment Clone()
    {
        var copy = (Payment)MemberwiseClone();
        copy._pendingEvents = [];
        return copy;
    }

    private void TransitionTo(PaymentStatus next, string eventType, string? detail, DateTimeOffset now)
    {
        var previous = Status;
        Status = next;
        Raise(eventType, previous, next, detail, now);
    }

    private void Raise(string type, PaymentStatus? from, PaymentStatus to, string? detail, DateTimeOffset now)
    {
        UpdatedAt = now;
        _pendingEvents.Add(new PaymentEvent(Guid.NewGuid(), type, Id, from, to, detail, now));
    }
}
