# Local verification — 14 November 2026

## Russian localization update

The dashboard now uses `frontend/src/locales/ru.ts`, `lang="ru"`, Russian dates and USD amounts formatted with `ru-RU`. API catalog names, validation/problem messages and business history are localized, including historical English records at the response boundary. Technical enum values, event names, JSON fields and routes are unchanged; no database migration or deployment is needed for this change.

Localization checks: frontend tests **13 passed**, TypeScript/Vite production build **passed**; Release .NET build **zero warnings/errors**, xUnit **35 passed, 4 integration definitions skipped** because local PostgreSQL/RabbitMQ are unavailable. Browser visual verification was not performed. The remaining report below records the original implementation checks.

## Original implementation checks

Environment: Windows 10, .NET SDK 8.0.428 (selected by global.json), Node 26.13.0, npm 12.2.2. No local Docker, PostgreSQL or RabbitMQ was available. The VPS was not accessed.

| Check | Actual result |
| --- | --- |
| .NET restore | Passed for all five projects using official NuGet packages through a local Node TLS relay |
| Release solution build | Passed, zero warnings and zero errors |
| xUnit suite | 21 passed, 0 failed, 4 integration test definitions skipped (the scenario theory expands to four cases when enabled) |
| EF initial migration | Generated successfully, including domain tables and MassTransit inbox/outbox tables |
| EF model consistency | `migrations has-pending-model-changes` reports no changes |
| Idempotent migration SQL | Generated in `docs/schema.sql` |
| Frontend tests | 5 passed: server response handling, idempotency header, validation errors, rate limits, gateway errors, and cancellation behavior |
| Clean frontend install | `npm ci` passed using the official-registry local relay; direct npm client requests hit Windows idle timeouts |
| TypeScript + Vite production build | Passed; JavaScript about 255 KB / 78 KB gzip; CSS about 19 KB / 5 KB gzip |
| npm dependency audit | Zero vulnerabilities after updating Vitest to 4.1.12 |
| Compose / GitHub Actions YAML | Parsed successfully; only published port is `127.0.0.1:5080:8080` |
| Docker image build / Compose startup | Not run: Docker unavailable locally |
| PostgreSQL/RabbitMQ integration scenarios | Skipped: dedicated infrastructure unavailable locally |
| Interactive browser / responsive visual QA | Not run: no supported browser preview tooling available in this environment |
| GitHub Actions | Workflow supplied; remote execution not claimed |
| VPS / Caddy | Not accessed or modified |

The initial Windows restore failed because the restricted Schannel credential store could not establish TLS. The optional read-only Node relay fetched the same official NuGet flat-container packages; package caches were placed under ignored `.cache/`. npm also needed a workspace-local cache and the optional official-registry relay to recover from client idle timeouts. The committed frontend lockfile contains official `https://registry.npmjs.org/` URLs, never loopback relay addresses.

Source review additionally checked first-start durable queue bindings, shared production/test worker messaging configuration, server-owned prices, validation/rate limits, non-root app images, private infrastructure networking, required deployment secrets, retention, and bounded broker queues. YAML parsing is not a substitute for Docker Compose validation or live startup.

Before public deployment, run the integration workflow and the smoke checks in [deployment.md](deployment.md), then inspect the dashboard in desktop and mobile browsers. A passing build and unit suite alone do not verify broker delivery or deployment behavior.
