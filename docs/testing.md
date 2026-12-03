# Тестирование

## Быстрые проверки

```powershell
dotnet build
dotnet test --filter 'Category!=Integration&Category!=RedisIntegration'
cd frontend
npm.cmd ci
npm.cmd test
npm.cmd run build
```

Без фильтра xUnit обнаружит также интеграционные тесты. Они пропускаются, пока инфраструктура явно не включена. Быстрые проверки покрывают глобальное переключение режима, валидацию HTTP, метрики, смену режима во время запроса и сохранение контрактов чтения. Тесты интерфейса проверяют HTTP-клиент, локализацию, текущий режим, накопительные счётчики и остановку опроса.

## PostgreSQL и RabbitMQ

Подготовьте пустую отдельную БД PostgreSQL 16 и отдельный RabbitMQ 4.1 без других consumers. Тесты создают заказы, удаляют старые записи и используют стандартные имена очередей. Не подключайте к ним рабочий Worker.

Задайте `TEST_DATABASE`, `TEST_RABBIT_HOST`, `TEST_RABBIT_USER`, `TEST_RABBIT_PASSWORD` для тестовых экземпляров. Затем выполните:

```powershell
$env:ConnectionStrings__Database = $env:TEST_DATABASE
dotnet tool restore
dotnet ef database update --project src/OrderFlow.Infrastructure
$env:ORDERFLOW_INTEGRATION = '1'
dotnet test --filter 'Category=Integration'
```

Набор проверяет четыре сценария заказов, rollback/доставку Outbox, HTTP-идемпотентность, retention, отложенную доставку через quorum TTL/DLX. Для отслеживания инвалидаций в этих сценариях используется тестовая замена Redis Store.

## Настоящий Redis

На отдельном Redis 7.4 задайте `TEST_REDIS_CONNECTION` со строкой подключения. Для теста демонстрационных режимов задайте также `TEST_DATABASE` и примените миграции к тестовой БД, как описано выше. Затем выполните:

```powershell
$env:ORDERFLOW_REDIS_INTEGRATION = '1'
dotnet test --filter 'Category=RedisIntegration'
```

Тесты выполняют настоящие Lua-скрипты, проверяют конкурентную инициализацию на двух подключениях, вытеснение маркера через имитацию его потери, смену поколений, TTL, право владения блокировкой и INFO. Проверка демонстрационных режимов читает агрегат через HTTP с реальными Redis и PostgreSQL, сверяет изменения счётчиков и проверяет смену поколений инвалидацией во время имитации сбоя. Тестовый префикс случайный. Очистка ограничена созданными ключами. Испытание вытеснения под давлением памяти требует отдельного теста.

В GitHub Actions оба набора запускаются на одноразовых сервисах. Отдельно проверяется сборка Compose и healthcheck Redis с паролем. На общем VPS выполняйте наборы последовательно, ограничивая ресурсы и удаляя только временный тестовый стек.
