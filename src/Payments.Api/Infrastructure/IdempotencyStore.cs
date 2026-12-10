using System.Collections.Concurrent;

namespace Payments.Api.Infrastructure;

public enum IdempotencyOutcome
{
    Started,
    Replay,
    InProgress,
    KeyReusedWithDifferentRequest
}

public sealed record StoredResponse(int StatusCode, string Body, string? Location);

public sealed record IdempotencyEntry(string RequestHash, DateTimeOffset CreatedAt, StoredResponse? Response);

/// <summary>
/// Reserves an Idempotency-Key atomically, then records the final response so retries
/// receive byte-identical results. In production this is a table with a unique
/// (merchant_id, key) constraint and a retention window.
/// </summary>
public sealed class IdempotencyStore
{
    private readonly ConcurrentDictionary<string, IdempotencyEntry> _entries = new(StringComparer.Ordinal);

    public (IdempotencyOutcome Outcome, StoredResponse? Response) TryBegin(
        string key, string requestHash, DateTimeOffset now)
    {
        var candidate = new IdempotencyEntry(requestHash, now, null);
        var entry = _entries.GetOrAdd(key, candidate);

        if (ReferenceEquals(entry, candidate))
        {
            return (IdempotencyOutcome.Started, null);
        }

        if (!string.Equals(entry.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return (IdempotencyOutcome.KeyReusedWithDifferentRequest, null);
        }

        return entry.Response is null
            ? (IdempotencyOutcome.InProgress, null)
            : (IdempotencyOutcome.Replay, entry.Response);
    }

    public void Complete(string key, StoredResponse response) =>
        _entries.AddOrUpdate(
            key,
            _ => throw new InvalidOperationException($"Idempotency key '{key}' was not reserved."),
            (_, existing) => existing with { Response = response });

    public void Release(string key) => _entries.TryRemove(key, out _);
}
