# HTTP API

JSON использует camelCase, перечисления передаются строками. Цены в USD берутся из каталога. Swagger доступен в Development по адресу `/swagger`.

| Метод | Маршрут | Результат |
|---|---|---|
| GET | `/api/products` | Каталог с полями id, name, category, price, symbol |
| GET | `/api/dashboard` | total, processing, completed, failed, revenue по завершённым заказам |
| GET | `/api/orders?page=1&pageSize=20&status=Completed` | items, total, page, pageSize. Новые первыми, размер страницы 1–50, статус необязателен |
| GET | `/api/orders/{uuid}` | Карточка и упорядоченная история либо 404 |
| POST | `/api/orders` | 201 с Location, 200 для совпадающего повтора, 409 при повторе с изменённым телом |
| GET | `/api/redis/stats` | Состояние Redis, метрики, TTL и параметры блокировки |
| GET | `/api/redis/mode` | Текущий демонстрационный режим процесса API |
| PUT | `/api/redis/mode` | Изменение демонстрационного режима процесса API |
| GET | `/health/live` | Проверка процесса |
| GET | `/health/ready` | 200 при доступном PostgreSQL, иначе 503 |

## Создание заказа

```http
POST /api/orders
Content-Type: application/json
Idempotency-Key: 40c61dac-6ff9-443b-863c-d76ee55cd8b7

{"customerName":"Проверка заказа","productId":"headphones","quantity":2,"scenario":"TransientFailure"}
```

Имя должно содержать 2–60 символов после обрезки пробелов, количество — 1–10. Допустимые сценарии: `Normal`, `TransientFailure`, `TerminalFailure`, `RetryExhausted`. Недействительный запрос возвращает 400. Лимит тела — 4 КБ. `paymentAttempts` меняется при коммите успешной оплаты или окончательной ошибки. Для списка история не загружается.

Текущие лимиты на процесс API: 600 чтений и 20 созданий в минуту. При превышении возвращается 429. Запросы health вне этих лимитов.

## Статистика Redis

`GET /api/redis/stats` возвращает 200 и `Cache-Control: no-store`. `enabled` отражает настройку `Redis:Enabled`, `mode` — текущий демонстрационный режим, `available` — результат реального PING (`null`, когда Redis выключен в конфигурации). `circuitBreaker` принимает `disabled`, `closed` или `open`. `startedAt` и `generatedAt` — отметки ISO 8601.

- `metricsScope=api-process`. Группы `metrics.total`, `dashboard`, `ordersList`, `orderDetails` содержат `hits`, `misses`, `hitRatio`, `bypasses`, `errors`, `writes`, `writeErrors`, `postgreSqlLoads`, `staleWriteRejected`, `lockAcquired`, `lockContention`, `lockWaitTimeout`, `lockWriteRejected`, `averageRedisReadMs`, `averagePostgreSqlLoadMs`.
- `hitRatio` — доля от 0 до 1. Доля и средние равны `null` без измерений. `postgreSqlLoads` считает вызовы загрузчиков, включая случаи, когда загрузчик делает несколько SQL-запросов.
- `cacheInvalidations=null`, `cacheInvalidationsScope=worker-process-unavailable`. API не агрегирует данные Worker.
- `ttl` содержит `dashboardTtlSeconds`, `ordersListTtlSeconds`, `orderDetailsTtlSeconds`, `ttlJitterPercent`. `lock` содержит `ttlMs`, `waitMs`, `pollMs`.
- `server` содержит `version`, `uptimeSeconds`, `usedMemoryBytes`, `maxMemoryBytes`, `keyCount`, `evictedKeys`, `expiredKeys`, либо `null` при недоступном INFO. `keyCount` относится к настроенной базе Redis, остальные показатели — к серверу.

Ответ не содержит строк подключения, секретов и содержимого ключей.

## Переключение режима Redis

`GET /api/redis/mode` возвращает объект вида `{"mode":"enabled"}`. В изолированной среде Development с `Redis__EnableDemoModeChanges=true` для изменения отправьте такой же объект в `PUT /api/redis/mode` с `Content-Type: application/json`. Production предоставляет чтение статистики и режима. Допустимые значения с учётом регистра — `enabled`, `disabled`, `simulatedFailure`.

Успешное изменение возвращает 200 и установленный режим. Недопустимое или отсутствующее значение возвращает 400. Попытка установить `enabled` при отключённом в конфигурации Redis возвращает 409. Настройка действует на всех посетителей процесса API и сбрасывается до значения из конфигурации при перезапуске. Запросы к режиму входят в общий лимит API в 600 запросов в минуту.

## Go Payment Service

| Метод и путь | Назначение |
| --- | --- |
| `GET /api/payments/capabilities` | `goEnabled` сообщает, принимает ли API новые Go-заказы |
| `POST /api/payments/demo-orders` | Создание Go-заказа с тем же телом и заголовком `Idempotency-Key`, что и у `POST /api/orders`. Ответ содержит `orderId`, `paymentId` и состояние Saga |
| `GET /api/payments/demo-orders/{orderId}/payment` | Состояние Saga и, при наличии, платёж и его фактическая история |
| `GET /api/diagnostics` | Кэшированный снимок доступности сервисов и счётчиков |

В ответах списка и карточки заказа `paymentRoute` принимает `DotNet` или `Go`. Данные доступны по HTTP через ASP.NET API. Запрос чтения Go возвращает `available` при успешном получении платежа, `pending` пока запись формируется, `not_started` при отказе до запуска платежа. При сбое Go возвращаются HTTP 503 и сохранённая Saga. Лимит создания составляет 20 запросов за минуту для .NET и 10 для Go на процесс API. Публичная отмена отсутствует. Внутренние команды доступны на изолированном стенде с явной конфигурацией Development.
