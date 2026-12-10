using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Payments.Api.Application;
using Payments.Api.Domain;
using Payments.Api.Infrastructure;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Payments.Api.Endpoints;

public sealed record CreatePaymentRequest(
    decimal Amount,
    string? Currency,
    string? MerchantReference,
    CaptureMode CaptureMode = CaptureMode.Automatic);

public sealed record CancelPaymentRequest(string? Reason);

public sealed record PaymentResponse(
    Guid Id,
    PaymentStatus Status,
    decimal Amount,
    string Currency,
    string MerchantReference,
    CaptureMode CaptureMode,
    string? AuthorizationReference,
    string? CaptureReference,
    string? FailureReason,
    bool Compensated,
    bool RequiresReconciliation,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PaymentResponse From(Payment p) => new(
        p.Id, p.Status, p.Amount, p.Currency, p.MerchantReference, p.CaptureMode,
        p.AuthorizationReference, p.CaptureReference, p.FailureReason,
        p.Compensated, p.RequiresReconciliation, p.Version, p.CreatedAt, p.UpdatedAt);
}

public static class PaymentEndpoints
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string IdempotentReplayedHeader = "Idempotent-Replayed";
    private const int MaxIdempotencyKeyLength = 255;

    private static readonly HashSet<string> SupportedCurrencies = ["AED", "EUR", "AUD", "USD", "GBP"];

    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var payments = app.MapGroup("/payments").WithTags("Payments");
        payments.MapPost("/", CreatePayment)
            .WithName("CreatePayment")
            .WithSummary("Create and run a payment (requires Idempotency-Key)")
            .Produces<PaymentResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        payments.MapGet("/{id:guid}", GetPayment)
            .WithName("GetPayment")
            .Produces<PaymentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        payments.MapPost("/{id:guid}/capture", async (Guid id, PaymentSaga saga) =>
                Results.Ok(PaymentResponse.From(await saga.CaptureAsync(id))))
            .WithName("CapturePayment")
            .Produces<PaymentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        payments.MapPost("/{id:guid}/cancel", async (Guid id, CancelPaymentRequest? body, PaymentSaga saga) =>
                Results.Ok(PaymentResponse.From(await saga.CancelAsync(id, body?.Reason))))
            .WithName("CancelPayment")
            .WithSummary("Compensating cancel: void an Authorized payment")
            .Produces<PaymentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        app.MapGet("/audit", (IPaymentStore store, Guid? paymentId, int? limit) =>
                Results.Ok(store.GetAudit(paymentId, Math.Clamp(limit ?? 100, 1, 500))))
            .WithTags("Operations")
            .WithName("GetAudit");

        app.MapGet("/outbox", (IPaymentStore store, Guid? paymentId, bool? pendingOnly) =>
                Results.Ok(store.GetOutbox(paymentId, pendingOnly ?? false)))
            .WithTags("Operations")
            .WithName("GetOutbox");

        return app;
    }

    private static async Task<IResult> CreatePayment(
        HttpContext http,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
        CreatePaymentRequest request,
        PaymentSaga saga,
        IdempotencyStore idempotency,
        TimeProvider clock,
        IOptions<HttpJsonOptions> json)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Missing or invalid Idempotency-Key header",
                detail: $"Send a unique {IdempotencyKeyHeader} (1-{MaxIdempotencyKeyLength} chars) per payment attempt.");
        }

        var normalized = request with
        {
            Currency = request.Currency?.Trim().ToUpperInvariant(),
            MerchantReference = request.MerchantReference?.Trim()
        };

        var errors = Validate(normalized);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var serializer = json.Value.SerializerOptions;
        var requestHash = Hash(JsonSerializer.Serialize(normalized, serializer));
        var (outcome, stored) = idempotency.TryBegin(idempotencyKey, requestHash, clock.GetUtcNow());

        switch (outcome)
        {
            case IdempotencyOutcome.Replay:
                http.Response.Headers[IdempotentReplayedHeader] = "true";
                return Write(http, stored!);
            case IdempotencyOutcome.InProgress:
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Request with this Idempotency-Key is still in progress",
                    detail: "Retry after the original request completes.");
            case IdempotencyOutcome.KeyReusedWithDifferentRequest:
                return Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Idempotency-Key reused with a different request body",
                    detail: "Use a new key for a different payment.");
        }

        Payment payment;
        try
        {
            payment = await saga.StartAsync(
                normalized.Amount, normalized.Currency!, normalized.MerchantReference!, normalized.CaptureMode);
        }
        catch
        {
            idempotency.Release(idempotencyKey);
            throw;
        }

        var response = new StoredResponse(
            StatusCodes.Status201Created,
            JsonSerializer.Serialize(PaymentResponse.From(payment), serializer),
            $"/payments/{payment.Id}");
        idempotency.Complete(idempotencyKey, response);
        return Write(http, response);
    }

    private static IResult GetPayment(Guid id, IPaymentStore store) =>
        store.Find(id) is { } payment
            ? Results.Ok(PaymentResponse.From(payment))
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Payment not found");

    private static Dictionary<string, string[]> Validate(CreatePaymentRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.Amount <= 0)
        {
            errors["amount"] = ["Amount must be greater than zero."];
        }
        else if (decimal.Round(request.Amount, 2) != request.Amount)
        {
            errors["amount"] = ["Amount supports at most 2 decimal places."];
        }

        if (request.Currency is null || !SupportedCurrencies.Contains(request.Currency))
        {
            errors["currency"] = [$"Currency must be one of: {string.Join(", ", SupportedCurrencies)}."];
        }

        if (string.IsNullOrWhiteSpace(request.MerchantReference) || request.MerchantReference.Length > 64)
        {
            errors["merchantReference"] = ["Merchant reference is required (max 64 chars)."];
        }

        return errors;
    }

    private static IResult Write(HttpContext http, StoredResponse response)
    {
        if (response.Location is not null)
        {
            http.Response.Headers.Location = response.Location;
        }

        return Results.Content(response.Body, "application/json", Encoding.UTF8, response.StatusCode);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
