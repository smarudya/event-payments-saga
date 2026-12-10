using System.Net;
using System.Text.Json;
using Xunit;

namespace Payments.Tests;

public sealed class HttpContractTests(PaymentsApiFactory factory) : IClassFixture<PaymentsApiFactory>
{
    [Fact]
    public async Task OpenApi_document_describes_idempotency_header_and_problem_responses()
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync("/swagger/v1/swagger.json");

        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var create = doc.RootElement.GetProperty("paths").GetProperty("/payments").GetProperty("post");
        Assert.Contains(create.GetProperty("parameters").EnumerateArray(),
            p => p.GetProperty("name").GetString() == "Idempotency-Key" && p.GetProperty("in").GetString() == "header");
        var responses = create.GetProperty("responses");
        foreach (var status in new[] { "201", "400", "409", "422" })
        {
            Assert.True(responses.TryGetProperty(status, out _), $"missing {status} response");
        }
    }

    [Fact]
    public async Task Missing_idempotency_key_returns_problem_details_with_correlation_id()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "pay-corr-1");

        var response = await client.PostPaymentAsync(null,
            new { amount = 10m, currency = "EUR", merchantReference = "m-1" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("pay-corr-1", response.Headers.GetValues("X-Correlation-ID").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task Unknown_payment_returns_404_problem_details()
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync($"/payments/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Payment not found", await response.Content.ReadAsStringAsync());
    }
}
