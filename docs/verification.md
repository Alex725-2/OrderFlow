# Проверка проекта

`dotnet build`, `dotnet test`, `npm.cmd run build` и `npm.cmd test` проверяют сборку, контракты и поведение с тестовыми заменами. Тесты, помеченные `Integration` и `RedisIntegration`, проходят отдельными запусками с реальными сервисами. Пропущенный тест не подтверждает работу инфраструктуры.

Порядок проверок и переменные окружения приведены в [инструкции тестирования](testing.md). Фактический CI выбранного коммита доступен на [странице GitHub Actions](https://github.com/Alex725-2/OrderFlow/actions). Для проверки работающего окружения используйте [инструкцию развёртывания](deployment.md), [витрину](https://orderflow.investment-tracker.ru/) и [страницу Redis](https://orderflow.investment-tracker.ru/redis).

Схема PostgreSQL не менялась для внедрения Redis. [SQL-схема](schema.sql) соответствует существующей миграции.
