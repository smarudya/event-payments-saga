# Idempotency contract — `POST /payments`

Clients **must** be able to retry a payment request after a timeout without risking a second charge.
This document is the contract; the OpenAPI document (`/swagger`) describes the same responses.

## Client rules

1. Generate one `Idempotency-Key` per **payment attempt** (a UUID v4 is ideal), 1–255 characters.
2. Persist the key with the order *before* sending, so a crashed client retries with the same key.
3. On network error, timeout, `409` or `5xx`: retry **with the same key and the same body**, with backoff.
4. Never reuse a key for a different payment.

## Server behaviour

```mermaid
sequenceDiagram
    participant C as Client
    participant A as Payments API
    participant S as IdempotencyStore
    participant G as Saga + acquirer
    C->>A: POST /payments (Idempotency-Key K, body B)
    A->>A: validate body (400 does NOT consume K)
    A->>S: TryBegin(K, sha256(normalized B))
    alt new key
        S-->>A: Started
        A->>G: authorize / capture / compensate
        G-->>A: Payment (Captured or Failed)
        A->>S: Complete(K, status + body + Location)
        A-->>C: 201 + body
    else same key, same body, completed
        S-->>A: Replay
        A-->>C: stored status + identical body + Idempotent-Replayed: true
    else same key, still running
        A-->>C: 409 problem details (retry later)
    else same key, different body
        A-->>C: 422 problem details (use a new key)
    end
```

| Situation | Status | Body | Side effects |
|---|---|---|---|
| Missing / over-long key | `400` | problem details | none |
| Invalid body | `400` | validation problem details | none; key not consumed |
| First request | `201` | payment (including `Failed` outcomes) | one payment, its events and audit rows |
| Retry, same body | stored status (`201`) | byte-identical | none; header `Idempotent-Replayed: true` |
| Retry while first in flight | `409` | problem details | none |
| Same key, different body | `422` | problem details | none |

### Request fingerprint

The body is normalised (currency upper-cased, merchant reference trimmed) and serialised with the API's JSON options
before hashing (SHA-256). `"aed"` and `"AED"` are therefore the same request; a different amount is not.

### Why failed payments are replayed too

A declined payment is a final business outcome. Replaying it guarantees a client retry never becomes a second
authorization attempt against the card.

## Production gaps (honest)

| Lab | Production |
|---|---|
| process-memory `ConcurrentDictionary` | table with unique `(merchant_id, idempotency_key)` written in the same transaction as the payment |
| keys never expire | retention window (e.g. 24 h) with a sweeper; document it in the API contract |
| key global across callers | scoped per authenticated merchant, so keys cannot collide or be probed across merchants |
| saga exception releases the key | resume the existing payment instead, to avoid a second record after a partial run |
