using Payments.Api.Domain;

namespace Payments.Api.Gateway;

public sealed record GatewayResult(bool Succeeded, string? Reference, string? Error)
{
    public static GatewayResult Ok(string reference) => new(true, reference, null);
    public static GatewayResult Fail(string error) => new(false, null, error);
}

public interface IPaymentGateway
{
    Task<GatewayResult> AuthorizeAsync(Payment payment);
    Task<GatewayResult> CaptureAsync(Payment payment);
    Task<GatewayResult> VoidAsync(Payment payment);
}

/// <summary>
/// Deterministic acquirer simulator. Like PSP sandboxes, specific "magic" amounts force failures.
/// </summary>
public sealed class SimulatedPaymentGateway : IPaymentGateway
{
    public const decimal DeclineAuthorizationAmount = 4001.00m;
    public const decimal CaptureFailureAmount = 4002.00m;
    public const decimal CaptureAndVoidFailureAmount = 4003.00m;

    public Task<GatewayResult> AuthorizeAsync(Payment payment) =>
        Task.FromResult(payment.Amount == DeclineAuthorizationAmount
            ? GatewayResult.Fail("card_declined")
            : GatewayResult.Ok(NewReference("auth")));

    public Task<GatewayResult> CaptureAsync(Payment payment) =>
        Task.FromResult(payment.Amount is CaptureFailureAmount or CaptureAndVoidFailureAmount
            ? GatewayResult.Fail("acquirer_timeout")
            : GatewayResult.Ok(NewReference("cap")));

    public Task<GatewayResult> VoidAsync(Payment payment) =>
        Task.FromResult(payment.Amount == CaptureAndVoidFailureAmount
            ? GatewayResult.Fail("void_rejected")
            : GatewayResult.Ok(NewReference("void")));

    private static string NewReference(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 13)];
}
