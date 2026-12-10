# Architecture — event-payments-saga

> Portfolio lab for senior cloud / platform roles. In-memory, simulated acquirer, no real money or card data.

## 1. Context

```mermaid
flowchart LR
    Merchant([merchant backend]) -->|POST /payments + Idempotency-Key| API[Payments API]
    API -->|authorize / capture / void| Acq[(Acquirer / PSP<br/>simulated)]
    API -->|outbox relay, at-least-once| Bus[(event broker<br/>logged in lab)]
    Bus --> Ledger[ledger, notifications, risk]
    Ops([operations]) -->|GET /audit, reconciliation flag| API
```

## 2. Components

```mermaid
flowchart TB
    subgraph API[Trust boundary: Payments service]
        MW[Correlation id, security headers,<br/>ProblemDetails, DomainExceptionHandler]
        EP[PaymentEndpoints<br/>validation, idempotency]
        Saga[PaymentSaga<br/>orchestration + compensation]
        Agg[Payment aggregate<br/>state machine, version]
        Store[(PaymentStore<br/>state + outbox + audit in one unit of work)]
        Idem[(IdempotencyStore)]
        Relay[OutboxDispatcher<br/>BackgroundService]
        MW --> EP --> Idem
        EP --> Saga --> Agg
        Saga --> Store
        Relay --> Store
    end
    Saga --> GW[IPaymentGateway]
    Relay --> Pub[IEventPublisher]
```

## 3. Trust boundaries

| Boundary | Concern | Lab control | Production control |
|---|---|---|---|
| Merchant → API | duplicate charges on retry | `Idempotency-Key` contract ([IDEMPOTENCY.md](IDEMPOTENCY.md)) | same, keys scoped per merchant, durable |
| Merchant → API | unauthenticated access | none (explicit gap) | mTLS or OAuth client credentials per merchant |
| API → acquirer | timeouts, partial failure | compensation (void), reconciliation flag | + PSP webhooks, settlement reconciliation |
| API → broker | lost / duplicate events | transactional outbox, at-least-once | consumers dedupe on event id |
| Audit | tampering, gaps | append-only in-memory log | WORM storage, retention per regulator |

## 4. Observability

- `X-Correlation-ID` on every response and in the log scope; `/health` liveness.
- `/audit` and `/outbox` give operations a reconstructable history (lab exposure; production puts these behind admin auth).

## 5. Lab vs production

See README "What this lab does not do" — persistence, multi-instance safety, gateway dual-write, broker, security, money handling.
