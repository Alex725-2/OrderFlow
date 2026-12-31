# OrderFlow

OrderFlow — демонстрация обработки заказов и платежей. Создайте заказ с вымышленным именем, выберите сценарий и проследите за его историей. Прежняя имитация оплаты в .NET выбрана по умолчанию. Ветка OrderFlow.Go добавляет независимый Go Payment Service, оркестрацию Saga и страницы Payments, Architecture, Diagnostics и .NET vs Go. Оплата и резервирование моделируются.

- [Рабочая витрина](https://orderflow.investment-tracker.ru/)
- [Мониторинг Redis](https://orderflow.investment-tracker.ru/redis)
- [Репозиторий](https://github.com/Alex725-2/OrderFlow) · [SQL-схема](https://github.com/Alex725-2/OrderFlow/blob/main/docs/schema.sql)

## Стек и структура

| Компонент | Назначение |
|---|---|
| `OrderFlow.Api` | ASP.NET Core Minimal API (.NET 8), заказы, идемпотентность, агрегаты, статистика Redis и внутренний gRPC-клиент Go |
| `OrderFlow.Worker` | .NET Worker, резервирование, оплата .NET, Saga для Go, компенсации, retention и инвалидация |
| `services/payments-go/` | Go, отдельная БД `orderflow_payments`, попытки, компенсации, Inbox/Outbox и gRPC |
| `OrderFlow.Contracts` | Контракты сообщений MassTransit |
| `OrderFlow.Infrastructure` | Домен, EF Core/Npgsql, PostgreSQL, MassTransit 8.3.6 и StackExchange.Redis 2.8.58 |
| `OrderFlow.Tests` | xUnit, TestServer и интеграционные тесты PostgreSQL, RabbitMQ и Redis |
| `frontend/` | React 19, TypeScript, Vite, Vitest и SVG-графики |
| Docker Compose, Nginx и Caddy | Изолированная сеть приложения; HTTPS обслуживает существующий Caddy |

API и Worker зависят от Infrastructure, Infrastructure — от Contracts. PostgreSQL 16 хранит заказы, историю и Outbox/Inbox. RabbitMQ 4.1 доставляет сообщения. Redis 7.4 хранит восстанавливаемые данные чтения.

## Архитектура

```mermaid
flowchart LR
    UI[React: заказы, Payments, Architecture, Diagnostics и Redis] --> Caddy --> Nginx --> API[ASP.NET Core API]
    API -->|Cache Aside| Redis[(Redis: данные, поколения, блокировки)]
    API -->|промах или обход кэша| DB[(PostgreSQL: заказы, история, Inbox/Outbox)]
    API -->|создание и исходящее событие| DB
    DB -->|доставка после коммита| MQ[RabbitMQ]
    MQ --> Worker[.NET Worker: резервирование, .NET Payment и Saga]
    MQ -->|Команды платежа и отмены| Go[Go Payment Service]
    Go -->|Платёжные результаты| MQ
    Go --> PaymentsDB[(PostgreSQL: orderflow_payments, Inbox/Outbox)]
    API -->|Внутренний gRPC / Protobuf| Go
    Worker -->|переходы, история, Outbox| DB
    Retention[Retention Worker] -->|удаление и массовое событие| DB
    MQ -->|orderflow-cache-invalidation| Invalidator[Worker: инвалидация]
    Invalidator -->|смена поколений| Redis
    API -->|PING и INFO| Redis
```

[Устройство кэша](docs/redis.md) · [HTTP API](docs/api.md) · [Тестирование](docs/testing.md) · [Развёртывание и откат](docs/deployment.md) · [Результаты проверок](docs/verification.md)

- [Payments и сценарии оплаты](docs/orderflow-go/payments-ui.md)
- [Архитектура и владение данными](docs/orderflow-go/architecture.md)
- [Диагностика](docs/orderflow-go/diagnostics.md) и [Redis](docs/redis.md)
- [Микробенчмарк .NET и Go](docs/orderflow-go/benchmarks.md)
- [Результаты тестирования](docs/orderflow-go/release-testing.md) и [сквозная проверка в браузере](docs/orderflow-go/browser-smoke.md)

На публичной странице Redis доступны метрики и текущий режим. Переключение режимов можно включить на отдельном стенде Development.

## Локальный запуск

Понадобятся .NET SDK 8.0.428, Node.js 22+ и npm. Для полноценной демонстрации используйте отдельные локальные PostgreSQL и RabbitMQ. Redis необязателен и по умолчанию выключен.

```powershell
dotnet build
dotnet test
cd frontend
npm.cmd ci
npm.cmd test
npm.cmd run build
```

Для запуска API и Worker задайте в обоих терминалах собственные локальные значения `ConnectionStrings__Database`, `RabbitMq__Host`, `RabbitMq__Username`, `RabbitMq__Password` и при необходимости `RabbitMq__VirtualHost`. Из корня репозитория выполните миграции и запустите процессы в отдельных терминалах:

```powershell
dotnet tool restore
dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Infrastructure
dotnet run --project src/OrderFlow.Api --no-launch-profile -- --urls http://localhost:5180
dotnet run --project src/OrderFlow.Worker
```

В терминале frontend выполните `npm.cmd run dev`. Откройте `http://127.0.0.1:5173/` или `http://127.0.0.1:5173/redis`. Vite проксирует API на порт 5180. Для проверки с отдельным Redis задайте в API и Worker `Redis__Enabled=true` и `Redis__ConnectionString` с адресом тестового Redis.

Для обычного запуска через Compose подготовьте локальный `.env` по шаблону и выполните `docker compose up -d --build`. Откройте `http://127.0.0.1:5080/redis`. Для включения Redis используйте профиль и порядок проверок из [инструкции развёртывания](docs/deployment.md).

### Go Payment Service

Используйте [дополнение к Docker Compose](docs/orderflow-go/containers.md). Оно подключает Go и одноразовый мигратор к существующим PostgreSQL и RabbitMQ. Подготовьте отдельную базу и роли по инструкции, настройте три строки подключения и запустите сервисы с `compose.yaml` и `compose.payments.yaml`. Для новых заказов Go включается явно через `PAYMENTS_GO_ENABLED=true`. Браузер работает через существующий ASP.NET API.

Для выпуска используйте [процедуру Fornex](docs/orderflow-go/fornex-release.md). Допуск зависит от проверок на точном SHA и изолированного Linux-прогона. Локальные показатели .NET vs Go измеряют обработку JSON-конверта. Размер образов, запуск, CPU и память сервисов измеряются отдельно по методике.

Финальную проверку изолированного стека выполняет [Payments Go container checks](.github/workflows/payments-go-checks.yml). Открывайте отчёт прогона для SHA своей сборки. Предварительные стендовые показатели и команды воспроизведения описаны в [методике .NET vs Go](docs/orderflow-go/benchmarks.md).

Лицензия MIT.
