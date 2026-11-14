# Testing

## Fast local checks (no Docker)

```powershell
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build --filter 'Category!=Integration'
Set-Location frontend
npm.cmd ci
npm.cmd test
npm.cmd run build
```

`dotnet test` without the filter also discovers the infrastructure tests and reports them skipped until enabled. Unit tests cover validation, immutable catalog pricing calculations, status transitions, repeat-safe business steps, and all simulator failure paths.

## Real integration suite

Requires dedicated PostgreSQL 16 and RabbitMQ instances with no other consumers. The suite never substitutes SQLite, EF InMemory, or in-memory messaging. Use an empty test database and isolated broker; tests leave synthetic records behind and create the standard `orderflow-*` queues. Do not run against a shared development worker or public demo.

```powershell
$env:TEST_DATABASE='Host=localhost;Database=orderflow_test;Username=orderflow;Password=YOUR_TEST_PASSWORD'
$env:TEST_RABBIT_HOST='localhost'
$env:TEST_RABBIT_USER='YOUR_TEST_USER'
$env:TEST_RABBIT_PASSWORD='YOUR_TEST_BROKER_PASSWORD'
$env:ConnectionStrings__Database=$env:TEST_DATABASE
dotnet tool restore
dotnet ef database update --project src/OrderFlow.Infrastructure
$env:ORDERFLOW_INTEGRATION='1'
dotnet test -c Release --filter 'Category=Integration' --logger trx
```

The API uses `WebApplicationFactory`; the worker uses the same messaging registration as production, real consumers and the PostgreSQL consumer outbox. Scenarios poll to a terminal state with a 90-second timeout, assert exact payment attempt counts, and publish a duplicate business message to check history does not repeat. Additional cases check HTTP key replay/conflicts, server validation, rollback of both order and outgoing event, and delivery of a committed outbox message after the publisher starts. Tests run sequentially to avoid queue contention.

GitHub Actions supplies disposable PostgreSQL/RabbitMQ service containers and enables these tests. The Compose build check does not by itself prove a running system; perform the deployment runbook smoke tests before publishing a public demo.

## Manual UI checks

- Empty, loading, unavailable API and rate-limited states.
- Product/quantity total and all four scenario controls.
- Open details while an order changes; confirm live persisted timeline.
- Filtering/pagination, long synthetic names, and narrow viewport layouts.
- Keyboard focus, Escape close, and dialog focus containment.
- Worker/broker outage recovery using the deployment runbook.

No local browser automation or live infrastructure is assumed available.
