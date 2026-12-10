using System.Net;
using System.Net.Http.Json;
using Payments.Api.Endpoints;
using Payments.Api.Infrastructure;

namespace Payments.Tests;

public sealed class IdempotencyTests(PaymentsApiFactory factory) : IClassFixture<PaymentsApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static object Body(decimal amount = 125.50m) =>
        new { amount, currency = "AED", merchantReference = "order-1001" };

    [Fact]
    public async Task Duplicate_key_with_same_body_replays_identical_result_without_second_payment()
    {
        var key = Guid.NewGuid().ToString();

        var first = await _client.PostPaymentAsync(key, Body());
        var second = await _client.PostPaymentAsync(key, Body());

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.False(first.Headers.Contains(PaymentEndpoints.IdempotentReplayedHeader));
        Assert.Equal("true", second.Headers.GetValues(PaymentEndpoints.IdempotentReplayedHeader).Single());

        var payment = await first.ReadAsync<PaymentResponse>();
        var outbox = await _client.GetFromJsonAsync<List<OutboxMessage>>(
            $"/outbox?paymentId={payment.Id}", PaymentsApiFactory.Json);
        Assert.Equal(3, outbox!.Count);
    }

    [Fact]
    public async Task Concurrent_duplicates_create_exactly_one_payment()
    {
        var key = Guid.NewGuid().ToString();

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => _client.PostPaymentAsync(key, Body())));

        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }));
        var ids = new HashSet<Guid>();
        foreach (var response in responses.Where(r => r.StatusCode == HttpStatusCode.Created))
        {
            ids.Add((await response.ReadAsync<PaymentResponse>()).Id);
        }

        Assert.Single(ids);
    }

    [Fact]
    public async Task Same_key_with_different_body_is_rejected()
    {
        var key = Guid.NewGuid().ToString();

        await _client.PostPaymentAsync(key, Body(10m));
        var reused = await _client.PostPaymentAsync(key, Body(99m));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
    }

    [Fact]
    public async Task Missing_key_is_rejected()
    {
        var response = await _client.PostPaymentAsync(null, Body());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Failed_payment_is_replayed_too_not_retried()
    {
        var key = Guid.NewGuid().ToString();
        var body = new { amount = 4001.00m, currency = "EUR", merchantReference = "order-decline" };

        var first = await _client.PostPaymentAsync(key, body);
        var second = await _client.PostPaymentAsync(key, body);

        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
    }
}
