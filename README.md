# event-payments-saga

[![ci](https://github.com/smarudya/event-payments-saga/actions/workflows/ci.yml/badge.svg)](https://github.com/smarudya/event-payments-saga/actions/workflows/ci.yml)

A .NET 8 payments API built to show how card-style payment flows stay correct when clients retry, acquirers time out, and downstream systems need a reliable event feed.

**This is a lab, not a production system.** Storage is in memory, the acquirer is a deterministic simulator, and there is no authentication. The patterns are the point: idempotent writes, an explicit state machine, a transactional outbox, compensating actions, and an append-only audit trail. The [limits](#what-this-lab-does-not-do) section lists what you would still need to build before anything here touched real money.

## What it does

| Concern | How it is handled |
| --- | --- |
| Duplicate submissions | `Idempotency-Key` header required on `POST /payments`. The first response is stored and replayed byte-for-byte. |
| Payment lifecycle | `Initiated → Authorized → Captured`, or `Failed`. Transitions are guarded in the aggregate; illegal moves return `409`. |
| Reliable events | Every transition writes an outbox row in the same unit of work as the state change. A background dispatcher publishes them at-least-once. |
| Partial failure | If capture fails after authorization, the saga voids the authorization (compensating action). If the void also fails, the payment stays `Authorized` and is flagged `requiresReconciliation`. |
| Traceability | `GET /audit` returns an ordered, append-only log of every transition with from/to status and reason. |
| Concurrent edits | Optimistic concurrency on the aggregate `version`; a lost race returns `409` and does not overwrite. |

## State machine

```mermaid
stateDiagram-v2
    [*] --> Initiated
    Initiated --> Authorized: authorize ok
    Initiated --> Failed: authorization declined
    Authorized --> Captured: capture ok
    Authorized --> Failed: capture failed → void (compensation)
    Authorized --> Failed: POST /cancel → void (compensation)
    Authorized --> Authorized: void failed → requiresReconciliation
    Captured --> [*]
    Failed --> [*]
```

`Captured` and `Failed` are terminal. Reversing a captured payment is a refund, which is a separate flow and out of scope here.

## API

| Method | Path | Purpose |
| --- | --- | --- |
| `POST` | `/payments` | Create and run a payment. Requires `Idempotency-Key`. Returns `201` with the payment, including failed ones. |
| `GET` | `/payments/{id}` | Current state. |
| `POST` | `/payments/{id}/capture` | Capture a `Manual` payment that is `Authorized`. |
| `POST` | `/payments/{id}/cancel` | Compensating cancel: void an `Authorized` payment. Body `{ "reason": "..." }` is optional. |
| `GET` | `/audit?paymentId=&limit=` | Ordered audit trail (default 100, max 500). |
| `GET` | `/outbox?paymentId=&pendingOnly=` | Inspect outbox rows and dispatch state. Exposed for the lab only. |
| `GET` | `/health` | Liveness. |

Errors use RFC 7807 problem details. Every response carries `X-Correlation-ID` (inbound value if safe, otherwise generated) and baseline security headers.

**OpenAPI:** Swagger UI at `/swagger`, document at `/swagger/v1/swagger.json` (disabled when `ASPNETCORE_ENVIRONMENT=Production`). It documents the `Idempotency-Key` header and the `201/400/409/422` outcomes; a test asserts this so the contract cannot drift silently.

Architecture (C4-lite, trust boundaries): [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Full idempotency contract with sequence diagram: [docs/IDEMPOTENCY.md](docs/IDEMPOTENCY.md).

### Example

```bash
curl -i -X POST http://localhost:5135/payments \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: 6f1c2a0e-order-1001" \
  -d '{ "amount": 125.50, "currency": "AED", "merchantReference": "order-1001" }'
```

Send the same request again and you get the same body, the same `Location`, and an `Idempotent-Replayed: true` header. No second payment is created and no extra events are emitted.

### Idempotency rules

- Missing or oversized key (over 255 chars): `400`.
- Same key, same normalized body: replay of the stored status and body. This includes failed payments, so a client retry never turns a decline into a second charge attempt.
- Same key, different body: `422`.
- Same key while the first request is still running: `409`. Retry later.
- Validation errors (`400`) do not consume the key.
- The body is hashed after normalization (currency upper-cased, reference trimmed), so `"aed"` and `"AED"` count as the same request.

### Simulated acquirer

Like PSP sandboxes, magic amounts force specific outcomes:

| Amount | Outcome |
| --- | --- |
| `4001.00` | Authorization declined (`card_declined`) → `Failed` |
| `4002.00` | Capture times out → authorization voided → `Failed`, `compensated: true` |
| `4003.00` | Capture times out and void is rejected → stays `Authorized`, `requiresReconciliation: true` |
| anything else | Approved and captured |

Supported currencies: `AED`, `EUR`, `AUD`, `USD`, `GBP`. Amounts allow at most 2 decimal places.

## Design notes

**Commit after every step.** The saga persists after `Initiated`, after the gateway authorization result, and after capture or void. Each commit writes state, outbox rows and audit rows together, so the event feed and audit trail never claim something the state does not reflect, and the reverse is also true.

**Saga steps ignore client cancellation.** Once a payment has started, a dropped HTTP connection must not leave it between states. The client gets its answer by retrying with the same key.

**Outbox is at-least-once.** If the process dies between publishing and marking a row dispatched, the row is published again. Consumers must deduplicate on the message `id` (the event id).

**Compensation can fail too.** A void that the acquirer rejects is not hidden. The payment stays `Authorized`, a `payment.compensation_failed` event is emitted, and the record is flagged for operations to reconcile. Pretending the void succeeded would be worse than an open item.

## Why this matters for regulated payments

These are the concerns that supervisors and bank partners in the UAE, EU and Australia ask about. This repo shows the engineering patterns behind them. It is not a compliance claim and has not been assessed against any regime.

- **UAE (CBUAE Retail Payment Services and Card Schemes Regulation; DFSA in the DIFC):** safeguarding of transaction records, no duplicate charges, clear transaction status for customers.
- **EU (PSD2, DORA):** reliable transaction status and incident traceability; DORA's operational-resilience focus favours explicit failure handling and reconstructable event history.
- **Australia (APRA CPS 230, AUSTRAC record-keeping):** operational risk controls around critical operations, and records that let you reconstruct what happened to each transaction.

The common thread: every payment has one outcome, every state change is recorded with a reason, and failures end in a known state rather than a guess.

## What this lab does not do

Being explicit about the gap to production:

- **Persistence.** In-memory only. Production would use a relational database: payment, outbox and audit rows in one transaction, idempotency keys with a unique `(merchant_id, key)` constraint, and a retention window (for example 24 hours) with expiry. Here keys are global and never expire.
- **Multi-instance safety.** Locks and the idempotency store are per-process.
- **Gateway dual-write.** A crash after the acquirer approves but before the commit loses that result. Real systems close this with PSP webhooks, status polling and daily settlement reconciliation.
- **Retries after a crash.** If the saga throws, the idempotency key is released so the client can retry, which could create a second payment record after a partial run. A durable store would instead resume the existing payment.
- **Broker.** The publisher logs events. Swap `IEventPublisher` for Kafka, Azure Service Bus or SNS/SQS.
- **Security.** No authentication, merchant scoping, rate limiting, PCI scope reduction or encryption at rest. No card data is handled at all.
- **Money handling.** No currency-specific minor-unit rules (for example JPY or 3-decimal currencies), FX, fees, refunds, partial captures or chargebacks.
- **Observability.** Structured logs with correlation id only; no tracing, metrics or alerting on the reconciliation flag.

## Run it

Requires the .NET 8 SDK.

```bash
dotnet test
dotnet run --project src/Payments.Api
```

## Layout

```
src/Payments.Api/
  Domain/Payment.cs                     aggregate, state machine, events
  Application/PaymentSaga.cs            authorize/capture orchestration and compensation
  Infrastructure/PaymentStore.cs        unit of work: state + outbox + audit
  Infrastructure/IdempotencyStore.cs    key reservation and response replay
  Infrastructure/OutboxDispatcher.cs    background relay, at-least-once
  Gateway/SimulatedPaymentGateway.cs    deterministic acquirer
  Endpoints/                            minimal API, validation, problem details
tests/Payments.Tests/                   API-level and domain tests (xUnit)
```

## Portfolio map

This repo is one of ten **portfolio labs for senior cloud / platform roles** (.NET 8, Azure, platform engineering).
Each lab is deliberately scoped and lists its limits; none claims to be a production system.

| Pack | Repo | Focus |
|---|---|---|
| Cloud engineering | [azure-orders-microservice](https://github.com/smarudya/azure-orders-microservice) | Orders API, transactional outbox, Service Bus, problem details |
| Cloud engineering | [dotnet-aci-k8s-lab](https://github.com/smarudya/dotnet-aci-k8s-lab) | Hardened container, Kubernetes probes, HPA, PDB, network policy |
| Cloud engineering | [iac-azure-bicep-terraform](https://github.com/smarudya/iac-azure-bicep-terraform) | Bicep + Terraform, naming and cost-tag conventions, mock-provider tests |
| Cloud engineering | [cloud-observability-demo](https://github.com/smarudya/cloud-observability-demo) | OpenTelemetry, KQL, SLIs/SLOs, burn-rate alerts, incident runbook |
| Cloud engineering | [ai-assist-api-azure](https://github.com/smarudya/ai-assist-api-azure) | Azure OpenAI assist API, per-client rate limits, request size limits |
| Institutional | [entra-oidc-secure-api](https://github.com/smarudya/entra-oidc-secure-api) | Entra ID / OIDC resource server, exact-scope policies, JWKS |
| Institutional | [multi-tenant-saas-dotnet](https://github.com/smarudya/multi-tenant-saas-dotnet) | Tenant isolation, per-tenant quotas and rate limits |
| Institutional | [event-payments-saga](https://github.com/smarudya/event-payments-saga) | Idempotent payments, saga + compensation, outbox, audit |
| Institutional | [gdpr-data-residency-lab](https://github.com/smarudya/gdpr-data-residency-lab) | Fail-closed data residency, PII log redaction |
| Institutional | [platform-golden-path](https://github.com/smarudya/platform-golden-path) | Service template, shared HTTP baseline (ADR-0002), CODEOWNERS |

Every ASP.NET Core API in the portfolio follows the same HTTP baseline: `X-Correlation-ID`, security headers,
RFC 7807 problem details and `/health` + `/ready` probes
([ADR-0002](https://github.com/smarudya/platform-golden-path/blob/main/docs/adr/0002-service-baseline.md)).
