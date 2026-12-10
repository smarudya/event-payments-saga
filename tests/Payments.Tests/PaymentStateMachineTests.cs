using Payments.Api.Domain;

namespace Payments.Tests;

public sealed class PaymentStateMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Payment NewPayment() => Payment.Initiate(10m, "EUR", "ref", CaptureMode.Automatic, Now);

    [Fact]
    public void Cannot_capture_before_authorization()
    {
        Assert.Throws<InvalidPaymentTransitionException>(() => NewPayment().Capture("cap", Now));
    }

    [Fact]
    public void Cannot_void_a_captured_payment()
    {
        var payment = NewPayment();
        payment.Authorize("auth", Now);
        payment.Capture("cap", Now);

        Assert.Throws<InvalidPaymentTransitionException>(() => payment.VoidAuthorization("late", Now));
    }

    [Fact]
    public void Failed_is_terminal()
    {
        var payment = NewPayment();
        payment.DeclineAuthorization("card_declined", Now);

        Assert.Throws<InvalidPaymentTransitionException>(() => payment.Authorize("auth", Now));
    }

    [Fact]
    public void Each_transition_raises_an_event_with_from_and_to()
    {
        var payment = NewPayment();
        payment.Authorize("auth", Now);
        payment.Capture("cap", Now);

        Assert.Collection(payment.PendingEvents,
            e => Assert.Equal((null, PaymentStatus.Initiated), (e.FromStatus, e.ToStatus)),
            e => Assert.Equal((PaymentStatus.Initiated, PaymentStatus.Authorized), (e.FromStatus, e.ToStatus)),
            e => Assert.Equal((PaymentStatus.Authorized, PaymentStatus.Captured), (e.FromStatus, e.ToStatus)));
    }
}
