# OrderFlow

**A public, interactive demonstration of reliable event-driven order processing.**

Create a synthetic catalog order, choose a failure scenario, and follow its persisted journey through an ASP.NET Core API, PostgreSQL transactional outbox, RabbitMQ, and a separate .NET Worker. The React dashboard reads real API state; processing results are never generated in the browser.

## What to try

1. Create a **Happy path** order. Inventory is reserved and a synthetic payment completes.
2. Choose **Temporary outage**. Payment fails twice, then succeeds on attempt three.
3. Choose **Payment declined**. A terminal exception skips retry; fault handling fails the order and releases simulated inventory.
4. Choose **Gateway offline**. Four attempts exhaust the retry budget. The original message goes to the error queue and a fault consumer updates the order.
5. Open an order to inspect its correlation ID, committed business timeline, and final payment attempt count.

All prices are server-owned catalog snapshots in USD. No payment provider, customer account, or physical inventory is involved. Use invented customer names only. The public workspace is shared and ephemeral.

## Architecture

```mermaid
flowchart LR
    Browser[React + TypeScript] --> Caddy[Existing Caddy :443]
    Caddy --> Web[Nginx 127.0.0.1:5080]
    Web --> API[ASP.NET Core API]
    API -->|one SaveChanges transaction| DB[(PostgreSQL\nOrders + Events + Outbox)]
    DB --> Delivery[MassTransit outbox delivery]
    Delivery --> Rabbit[(RabbitMQ\ndurable queues)]
    Rabbit --> Inventory[Worker: inventory consumer]
    Inventory -->|consumer inbox/outbox transaction| DB
    Inventory -->|InventoryReserved via outbox| Rabbit
    Rabbit --> Payment[Worker: payment consumer]
    Payment -->|status + history| DB
    Payment -->|failure after retry policy| Fault[Fault event + error queue]
    Fault --> FaultConsumer[Worker: fault consumer]
    FaultConsumer --> DB
    Browser -->|poll every 3 seconds| Web
```

| Project | Responsibility |
| --- | --- |
| `src/OrderFlow.Api` | Validated catalog/order/dashboard endpoints, HTTP idempotency, rate limiting, OpenAPI in Development |
| `src/OrderFlow.Worker` | Inventory/payment consumers, bounded retry, fault consumers, demo retention |
| `src/OrderFlow.Contracts` | Small integration event contracts |
| `src/OrderFlow.Infrastructure` | Domain rules, shared EF model/migrations, PostgreSQL and MassTransit setup |
| `tests/OrderFlow.Tests` | xUnit domain tests and opt-in real infrastructure integration tests |
| `frontend` | Responsive React dashboard, scenario form, order drawer, architecture explanation |

### Reliability decisions

- **Bus outbox:** the API injects scoped `IPublishEndpoint`. `UseBusOutbox()` writes outgoing messages into the same EF context as the order. `SaveChangesAsync` commits both, or neither. A background delivery service publishes committed records with publisher confirmation.
- **Consumer inbox/outbox:** `UseEntityFrameworkOutbox<OrderDbContext>()` makes inventory changes and the next event atomic, and deduplicates message IDs for one hour. PostgreSQL transaction isolation protects concurrent changes. Persistent status guards also ignore completed business steps delivered with a new message ID.
- **Delivery semantics:** at least once, with idempotent simulated effects. This is not an end-to-end exactly-once claim. A real external payment operation would require its own provider idempotency key and compensation design.
- **First-start routing:** producers declare durable destination bindings too, so publishing before the first worker start does not discard unbound events.
- **Retry:** three retries at 2, 4 and 6 seconds after the initial attempt. `PaymentDeclinedException` is excluded. Retry consumes worker capacity by design; longer outages would justify delayed redelivery.
- **Faults:** MassTransit retains failed originals in `orderflow-payment_error` or `orderflow-inventory_error` and publishes `Fault<T>`. Separate fault consumers persist a safe, public failure explanation. Internal stack traces stay in logs/broker messages.
- **Timeline:** committed business events only. Failed consumer transactions roll back. Recovery records summarize observed retries at commit time; structured worker logs show individual live attempts. The UI does not pretend those rolled-back attempts are durable events.
- **HTTP retries:** send a UUID `Idempotency-Key`. Repeating the same body returns the existing order; changing the body returns 409. The frontend reuses its key after an uncertain response. Keys expire with demo order retention.
- **Bounded demo:** retention removes orders/history older than 24 hours and trims to the newest 2,000 every ten minutes. Broker queue messages expire after 24 hours and queues hold at most 10,000 messages. These are intentional demo limits, not indefinite durability guarantees.

MassTransit is pinned to the 8.x line. See the upstream [transactional outbox](https://masstransit.io/documentation/configuration/middleware/outbox) and [retry/fault](https://masstransit.io/documentation/concepts/exceptions) documentation for the underlying patterns.

## Local development on Windows

Requirements: .NET SDK **8.0.428**, Node 22+ (Node 26 works), npm, and access to PostgreSQL 16 and RabbitMQ. Docker is **not required for build/unit tests**. Without running infrastructure the UI shows a connection error rather than fabricated orders.

```powershell
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
Set-Location frontend
npm.cmd ci
npm.cmd test
npm.cmd run build
```

For a working local demo, use local services or a dedicated development infrastructure host. Do not connect development or tests to production. Set the following in **both API and Worker terminals** using your own values:

```powershell
$env:ConnectionStrings__Database='Host=localhost;Database=orderflow;Username=orderflow;Password=YOUR_LOCAL_PASSWORD'
$env:RabbitMq__Host='localhost'
$env:RabbitMq__Username='YOUR_LOCAL_USER'
$env:RabbitMq__Password='YOUR_LOCAL_BROKER_PASSWORD'
```

Apply migrations, then start the processes in separate terminals:

```powershell
dotnet tool restore
dotnet ef database update --project src/OrderFlow.Infrastructure
# API terminal, with the connection variables above
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet run --project src/OrderFlow.Api -- --urls http://localhost:5180
# Worker terminal, with the same connection variables
dotnet run --project src/OrderFlow.Worker
# Frontend terminal
Set-Location frontend
npm.cmd run dev
```

Open Vite's printed URL, normally `http://127.0.0.1:5173`. Vite proxies `/api` to port 5180; no CORS exception is required. Development Swagger is at `http://localhost:5180/swagger`. Open `OrderFlow.sln` in Visual Studio 2022 for debugging.

If a managed Windows environment blocks writes to normal package caches, point npm's `--cache` and the NuGet `NUGET_PACKAGES` / `NUGET_HTTP_CACHE_PATH` variables into a workspace directory. The optional `scripts/*-relay.mjs` helpers work around local TLS/registry client failures using Node to fetch official registries; ordinary development, Docker and CI do not need them. Do not commit localhost registry URLs into lockfiles.

## Deployment

Target: an isolated Compose project on Ubuntu 24.04, alongside existing applications. **No VPS access or deployment has been performed by this project setup.**

- Only `127.0.0.1:5080` is published. No database, AMQP, or management ports are exposed.
- Existing Caddy keeps ports 80/443. Investment Tracker ports 5000/5001 are untouched.
- PostgreSQL and RabbitMQ use named persistent volumes on a private backend network.
- A one-shot migration service must finish before API and Worker start.
- Application containers run as non-root. Log rotation and per-service CPU/memory caps suit a small shared VPS; allow roughly 1.6–2 GB plus image-build headroom. Measure actual usage alongside existing services.

See [deployment runbook](docs/deployment.md), [API reference](docs/api.md), and [test instructions](docs/testing.md). The existing Caddy site example is in [deploy/Caddyfile.example](deploy/Caddyfile.example).

## Automated checks

GitHub Actions restores/builds the solution, runs unit tests, applies EF migrations to a dedicated PostgreSQL service, runs real RabbitMQ integration scenarios, builds/tests the frontend, and builds all Compose images. Disposable CI-only credentials are confined to service containers.

Actual local verification and limitations are recorded in [docs/verification.md](docs/verification.md). Infrastructure tests intentionally report **skipped** unless opted in; a skipped integration suite is not evidence of a passing live system.

## Scope

This is an educational modular system, with one database and one independent worker process. It deliberately avoids authentication, real financial operations, a full distributed saga, and an administrative message replay API. Business statuses are `Pending → InventoryReserved → Completed`, or `Failed` after fault handling. Automatic browser polling reflects eventual consistency, so brief intermediate states are expected. Readiness checks PostgreSQL; an order may remain queued while the broker or worker recovers.

MIT licensed. Built as a readable portfolio project rather than a production commerce platform.
