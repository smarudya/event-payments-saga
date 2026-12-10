using Payments.Api.Domain;
using Payments.Api.Gateway;
using Payments.Api.Infrastructure;

namespace Payments.Api.Application;

/// <summary>
/// Orchestrates authorize -> capture against the gateway, committing after every step so the
/// audit trail and outbox reflect exactly what happened. A failed capture, or an explicit
/// cancel, runs the compensating action: void the authorization.
/// </summary>
/// <remarks>
/// Steps deliberately ignore the HTTP request's cancellation token: once money movement has
/// started, a client disconnect must not strand the payment between states.
/// </remarks>
public sealed class PaymentSaga(
    IPaymentStore store,
    IPaymentGateway gateway,
    TimeProvider clock,
    ILogger<PaymentSaga> logger)
{
    public async Task<Payment> StartAsync(
        decimal amount, string currency, string merchantReference, CaptureMode captureMode)
    {
        var payment = Payment.Initiate(amount, currency, merchantReference, captureMode, Now);
        store.Commit(payment);

        var authorization = await gateway.AuthorizeAsync(payment);
        if (!authorization.Succeeded)
        {
            payment.DeclineAuthorization(authorization.Error!, Now);
            store.Commit(payment);
            return payment;
        }

        payment.Authorize(authorization.Reference!, Now);
        store.Commit(payment);

        return captureMode == CaptureMode.Automatic
            ? await CaptureCoreAsync(payment)
            : payment;
    }

    public async Task<Payment> CaptureAsync(Guid paymentId)
    {
        var payment = Load(paymentId);
        payment.EnsureStatus(PaymentStatus.Authorized, "capture");
        return await CaptureCoreAsync(payment);
    }

    public async Task<Payment> CancelAsync(Guid paymentId, string? reason)
    {
        var payment = Load(paymentId);
        payment.EnsureStatus(PaymentStatus.Authorized, "cancel");
        return await CompensateAsync(payment, $"cancelled: {reason ?? "merchant_request"}");
    }

    private async Task<Payment> CaptureCoreAsync(Payment payment)
    {
        var capture = await gateway.CaptureAsync(payment);
        if (capture.Succeeded)
        {
            payment.Capture(capture.Reference!, Now);
            store.Commit(payment);
            return payment;
        }

        payment.RecordCaptureFailure(capture.Error!, Now);
        store.Commit(payment);
        return await CompensateAsync(payment, $"capture_failed: {capture.Error}");
    }

    private async Task<Payment> CompensateAsync(Payment payment, string reason)
    {
        var voidResult = await gateway.VoidAsync(payment);
        if (voidResult.Succeeded)
        {
            payment.VoidAuthorization(reason, Now);
        }
        else
        {
            payment.RecordCompensationFailure(voidResult.Error!, Now);
            logger.LogError(
                "Compensation failed for payment {PaymentId} ({Error}); flagged for reconciliation",
                payment.Id, voidResult.Error);
        }

        store.Commit(payment);
        return payment;
    }

    private Payment Load(Guid paymentId) =>
        store.Find(paymentId) ?? throw new PaymentNotFoundException(paymentId);

    private DateTimeOffset Now => clock.GetUtcNow();
}
