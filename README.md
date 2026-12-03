# OrderFlow

OrderFlow — интерактивная демонстрация обработки заказов. Создайте заказ с вымышленным именем, выберите сценарий оплаты и проследите за зафиксированной историей. Сценарии включают успех, временную ошибку с восстановлением на третьей попытке, отказ оплаты без повторов и исчерпание четырёх попыток. Оплата и резервирование моделируются.

- [Рабочая витрина](https://orderflow.investment-tracker.ru/)
- [Мониторинг Redis](https://orderflow.investment-tracker.ru/redis)
- [Репозиторий](https://github.com/Alex725-2/OrderFlow) · [SQL-схема](https://github.com/Alex725-2/OrderFlow/blob/main/docs/schema.sql)

## Стек и структура

| Компонент | Назначение |
|---|---|
| `OrderFlow.Api` | ASP.NET Core Minimal API (.NET 8), заказы, идемпотентность, агрегаты, статистика Redis |
| `OrderFlow.Worker` | .NET Worker, резервирование, имитация оплаты, обработка ошибок, retention и инвалидация |
| `OrderFlow.Contracts` | Контракты сообщений MassTransit |
| `OrderFlow.Infrastructure` | Домен, EF Core/Npgsql, PostgreSQL, MassTransit 8.3.6 и StackExchange.Redis 2.8.58 |
| `OrderFlow.Tests` | xUnit, TestServer и интеграционные тесты PostgreSQL, RabbitMQ и Redis |
| `frontend/` | React 19, TypeScript, Vite, Vitest и SVG-графики |
| Docker Compose, Nginx и Caddy | Изолированная сеть приложения; HTTPS обслуживает существующий Caddy |

API и Worker зависят от Infrastructure, Infrastructure — от Contracts. PostgreSQL 16 хранит заказы, историю и Outbox/Inbox. RabbitMQ 4.1 доставляет сообщения. Redis 7.4 хранит восстанавливаемые данные чтения.

## Архитектура

```mermaid
flowchart LR
    UI[React: заказы и /redis] --> Caddy --> Nginx --> API[ASP.NET Core API]
    API -->|Cache Aside| Redis[(Redis: данные, поколения, блокировки)]
    API -->|промах или обход кэша| DB[(PostgreSQL: заказы, история, Inbox/Outbox)]
    API -->|создание и исходящее событие| DB
    DB -->|доставка после коммита| MQ[RabbitMQ]
    MQ --> Worker[Worker: резервирование, оплата, отказы]
    Worker -->|переходы, история, Outbox| DB
    Retention[Retention Worker] -->|удаление и массовое событие| DB
    MQ -->|orderflow-cache-invalidation| Invalidator[Worker: инвалидация]
    Invalidator -->|смена поколений| Redis
    API -->|PING и INFO| Redis
```

[Устройство кэша](docs/redis.md) · [HTTP API](docs/api.md) · [Тестирование](docs/testing.md) · [Развёртывание и откат](docs/deployment.md) · [Результаты проверок](docs/verification.md)

На странице мониторинга можно включить штатное кэширование Redis, направить чтения в PostgreSQL без обращения к кэшу или имитировать сбой Redis, чтобы увидеть Fallback и Circuit Breaker. Выбранный режим действует на всех посетителей текущего процесса API. Порядок эксперимента в двух вкладках описан в [документации Redis](docs/redis.md#демонстрация-в-двух-вкладках).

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
dotnet ef database update --project src/OrderFlow.Infrastructure
dotnet run --project src/OrderFlow.Api --no-launch-profile -- --urls http://localhost:5180
dotnet run --project src/OrderFlow.Worker
```

В терминале frontend выполните `npm.cmd run dev`. Откройте `http://127.0.0.1:5173/` или `http://127.0.0.1:5173/redis`. Vite проксирует API на порт 5180. Для проверки с отдельным Redis задайте в API и Worker `Redis__Enabled=true` и `Redis__ConnectionString` с адресом тестового Redis.

Для обычного запуска через Compose подготовьте локальный `.env` по шаблону и выполните `docker compose up -d --build`. Откройте `http://127.0.0.1:5080/redis`. Для включения Redis используйте профиль и порядок проверок из [инструкции развёртывания](docs/deployment.md).

Лицензия MIT.
