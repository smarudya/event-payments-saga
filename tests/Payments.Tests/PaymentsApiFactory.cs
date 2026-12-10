using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Payments.Api.Endpoints;

namespace Payments.Tests;

public sealed class PaymentsApiFactory : WebApplicationFactory<Program>
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Outbox:Enabled", "false");
    }
}

public static class HttpClientExtensions
{
    public static Task<HttpResponseMessage> PostPaymentAsync(
        this HttpClient client, string? idempotencyKey, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(body, options: PaymentsApiFactory.Json)
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add(PaymentEndpoints.IdempotencyKeyHeader, idempotencyKey);
        }

        return client.SendAsync(request);
    }

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(PaymentsApiFactory.Json))!;
}
