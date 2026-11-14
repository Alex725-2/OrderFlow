# HTTP API

Base path: `/api`. JSON uses camelCase fields and string enum values. Money is USD. Prices come from the catalog; clients cannot set prices. OpenAPI/Swagger is enabled only in Development, at `/swagger/v1/swagger.json` and `/swagger`.

| Method | Route | Result |
| --- | --- | --- |
| GET | `/api/products` | Product array: id, name, category, price, symbol |
| GET | `/api/dashboard` | total, processing, completed, failed, revenue (completed orders only) |
| GET | `/api/orders?page=1&pageSize=20&status=Completed` | `{items,total,page,pageSize}`; newest first; pageSize 1–50; optional status |
| GET | `/api/orders/{uuid}` | Order including committed event timeline, or 404 |
| POST | `/api/orders` | 201 + Location for new order; 200 for identical replay; 409 for changed-body key reuse |
| GET | `/health/live` | Process liveness |
| GET | `/health/ready` | 200 if PostgreSQL reachable, otherwise 503 (does not promise broker/worker availability) |

## Create an order

```http
POST /api/orders
Content-Type: application/json
Idempotency-Key: 40c61dac-6ff9-443b-863c-d76ee55cd8b7

{
  "customerName": "Demo customer",
  "productId": "headphones",
  "quantity": 2,
  "scenario": "TransientFailure"
}
```

Validation: synthetic name 2–60 trimmed characters, no control characters; known product; quantity 1–10; scenario in `Normal`, `TransientFailure`, `TerminalFailure`, `RetryExhausted`; non-empty UUID header. Invalid input returns 400 problem JSON. Malformed JSON/enum values also return 400. Maximum request body is 4 KB.

```json
{
  "id": "277d47b0-bd2a-42bd-bb59-3af7ef6f16f8",
  "requestId": "40c61dac-6ff9-443b-863c-d76ee55cd8b7",
  "customerName": "Demo customer",
  "productId": "headphones",
  "productName": "Studio headphones",
  "quantity": 2,
  "unitPrice": 129,
  "total": 258,
  "status": "Pending",
  "scenario": "TransientFailure",
  "createdAt": "2026-11-14T12:00:00+00:00",
  "updatedAt": "2026-11-14T12:00:00+00:00",
  "paymentAttempts": 0,
  "failureReason": null,
  "events": []
}
```

This is a shape example; actual creation includes the initial `OrderCreated` history record. List endpoints omit event loading (events is empty); fetch the detail route for history. `paymentAttempts` updates when payment succeeds or fault handling commits. A live payment retry is visible in worker logs before the summarized history arrives.

Public limits are process-wide: 600 reads/minute and 20 creates/minute, with no queue. A 429 means wait for the fixed window to reset. The shared create budget deliberately does not trust forwarded IP headers. Health routes are outside these application budgets. There is no write/delete/admin/replay endpoint and no production Swagger UI.
