using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Payments.Api.Domain;
using Payments.Api.Endpoints;
using Payments.Api.Gateway;
using Payments.Api.Infrastructure;

namespace Payments.Tests;

public sealed class PaymentSagaTests(PaymentsApiFactory factory) : IClassFixture<PaymentsApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<PaymentResponse> Create(decimal amount, string captureMode = "Automatic")
    {
        var response = await _client.PostPaymentAsync(
            Guid.NewGuid().ToString(),
            new { amount, currency = "AUD", merchantReference = "order-2002", captureMode });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.ReadAsync<PaymentResponse>();
    }

    private async Task<List<AuditEntry>> Audit(Guid paymentId) =>
        (await _client.GetFromJsonAsync<List<AuditEntry>>($"/audit?paymentId={paymentId}", PaymentsApiFactory.Json))!;

    private async Task<List<string>> OutboxTypes(Guid paymentId) =>
        (await _client.GetFromJsonAsync<List<OutboxMessage>>($"/outbox?paymentId={paymentId}", PaymentsApiFactory.Json))!
            .Select(m => m.Type).ToList();

    [Fact]
    public async Task Happy_path_moves_initiated_to_authorized_to_captured()
    {
        var payment = await Create(250.00m);

        Assert.Equal(PaymentStatus.Captured, payment.Status);
        Assert.NotNull(payment.AuthorizationReference);
        Assert.NotNull(payment.CaptureReference);

        var audit = await Audit(payment.Id);
        Assert.Equal(
            [PaymentStatus.Initiated, PaymentStatus.Authorized, PaymentStatus.Captured],
            audit.Select(a => a.ToStatus));
        Assert.Equal(
            [PaymentEventTypes.Initiated, PaymentEventTypes.Authorized, PaymentEventTypes.Captured],
            await OutboxTypes(payment.Id));

        var fetched = await _client.GetFromJsonAsync<PaymentResponse>($"/payments/{payment.Id}", PaymentsApiFactory.Json);
        Assert.Equal(payment, fetched);
    }

    [Fact]
    public async Task Authorization_decline_fails_without_capture()
    {
        var payment = await Create(SimulatedPaymentGateway.DeclineAuthorizationAmount);

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal("card_declined", payment.FailureReason);
        Assert.Null(payment.CaptureReference);
        Assert.False(payment.Compensated);
        Assert.Equal(
            [PaymentEventTypes.Initiated, PaymentEventTypes.AuthorizationDeclined],
            await OutboxTypes(payment.Id));
    }

    [Fact]
    public async Task Capture_failure_runs_compensating_void()
    {
        var payment = await Create(SimulatedPaymentGateway.CaptureFailureAmount);

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.True(payment.Compensated);
        Assert.False(payment.RequiresReconciliation);
        Assert.Equal("capture_failed: acquirer_timeout", payment.FailureReason);
        Assert.Equal(
            [
                PaymentEventTypes.Initiated, PaymentEventTypes.Authorized,
                PaymentEventTypes.CaptureFailed, PaymentEventTypes.AuthorizationVoided
            ],
            await OutboxTypes(payment.Id));
    }

    [Fact]
    public async Task Failed_compensation_leaves_payment_authorized_and_flagged_for_reconciliation()
    {
        var payment = await Create(SimulatedPaymentGateway.CaptureAndVoidFailureAmount);

        Assert.Equal(PaymentStatus.Authorized, payment.Status);
        Assert.True(payment.RequiresReconciliation);
        Assert.Contains(PaymentEventTypes.CompensationFailed, await OutboxTypes(payment.Id));
    }

    [Fact]
    public async Task Manual_capture_then_cancel_voids_authorization_and_blocks_further_moves()
    {
        var payment = await Create(80.00m, "Manual");
        Assert.Equal(PaymentStatus.Authorized, payment.Status);

        var cancel = await _client.PostAsJsonAsync($"/payments/{payment.Id}/cancel", new { reason = "customer_request" });
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        var cancelled = await cancel.ReadAsync<PaymentResponse>();
        Assert.Equal(PaymentStatus.Failed, cancelled.Status);
        Assert.True(cancelled.Compensated);
        Assert.Equal("cancelled: customer_request", cancelled.FailureReason);

        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/payments/{payment.Id}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/payments/{payment.Id}/capture", null)).StatusCode);
    }

    [Fact]
    public async Task Manual_capture_then_capture_completes_and_cannot_be_cancelled()
    {
        var payment = await Create(80.00m, "Manual");

        var capture = await _client.PostAsync($"/payments/{payment.Id}/capture", null);
        Assert.Equal(PaymentStatus.Captured, (await capture.ReadAsync<PaymentResponse>()).Status);

        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/payments/{payment.Id}/cancel", null)).StatusCode);
    }

    [Theory]
    [InlineData(0, "EUR", "order-1")]
    [InlineData(10.123, "EUR", "order-1")]
    [InlineData(10, "XYZ", "order-1")]
    [InlineData(10, "EUR", "")]
    public async Task Invalid_requests_are_rejected(decimal amount, string currency, string merchantReference)
    {
        var response = await _client.PostPaymentAsync(
            Guid.NewGuid().ToString(), new { amount, currency, merchantReference });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_payment_returns_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/payments/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"/payments/{Guid.NewGuid()}/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Outbox_dispatcher_marks_committed_events_dispatched()
    {
        var payment = await Create(42.00m);
        var dispatcher = factory.Services.GetRequiredService<OutboxDispatcher>();

        await dispatcher.DispatchPendingAsync(CancellationToken.None);

        var pending = await _client.GetFromJsonAsync<List<OutboxMessage>>(
            $"/outbox?paymentId={payment.Id}&pendingOnly=true", PaymentsApiFactory.Json);
        Assert.Empty(pending!);
    }
}
