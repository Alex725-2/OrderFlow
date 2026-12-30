# Подготовка выпуска OrderFlow.Go на Fornex

Рабочий каталог — `/opt/orderflow`, публичный вход — существующий Caddy, целевой upstream — `127.0.0.1:5080`. Предыдущий [аудит Fornex](audit.md) зафиксировал 4 vCPU, 9 945 МиБ RAM, 7 170 МиБ доступной RAM и 9,4 ГБ свободного места на момент проверки. Состояние снимка относится к 29.12.2026. Команды ниже предназначены для согласованного окна выпуска. Развёртывание использует существующие тома PostgreSQL и RabbitMQ, профиль Redis сохраняется по [основному runbook](../deployment.md).

## Допуск и бюджет ресурсов

Текущий Go-пилот имеет суммарный бюджет 20 000 принятых заказов на платёжный маршрут в базе заказов. Откаты при создании могут расходовать позиции последовательности. При исчерпании бюджета API прекращает приём Go-заказов. До включения согласуйте длительность пилота, допустимый объём и окно наблюдения. Штатный .NET-маршрут использует отдельный бюджет запросов.

Запускайте API с `ASPNETCORE_ENVIRONMENT=Production`. Маршрут ручной отмены регистрируется только в Development с явно включённой локальной отменой. На стенде воспроизведите отсутствие этого маршрута с production-конфигурацией до выпуска. API ограничивает тело запроса 4 КиБ, приём Go-заказов 10 запросами в минуту и прежний маршрут 20 запросами в минуту на экземпляр. Это общие бюджеты каждого экземпляра API, которые может расходовать любой посетитель. Повтор с тем же ключом и параметрами возвращает существующий заказ. Для Go действуют также предел активных Saga, предел 2 000 сохранённых Saga и суммарный бюджет базы. Перед включением пилота сверяйте частоту ответов 429 и состояние очередей.

1. Выберите точный SHA после приёмки. Проверьте успешные результаты [`Build and verify`](../../.github/workflows/ci.yml) и [контейнерного workflow](../../.github/workflows/payments-go-checks.yml) на этом SHA. На изолированном стенде воспроизведите обновление с текущей версии, чистый запуск с PostgreSQL 16, гонки, повторы доставки, отмену и компенсацию, SIGTERM, восстановление из резервной копии и предыдущий билд с сохранённой аддитивной схемой. Запишите результаты вместе с SHA. Первую проверку workflow на feature-ветке выполните через pull request после согласованной публикации ветки либо воспроизведите шаги на отдельном Linux-стенде.
2. Перед окном выпуска в режиме чтения проверьте `df -h /opt/orderflow /var/lib/docker`, `free -m`, `docker system df`, однократный `docker stats --no-stream` для контейнеров OrderFlow, `SHOW max_connections` и число подключений PostgreSQL. В аудите лимит PostgreSQL составляет 40 подключений. Go использует [пул до 6 соединений](../../services/payments-go/internal/store/store.go), мигратор открывает отдельное подключение. Учитывайте пики других приложений из действующего мониторинга.
3. Новый контейнер ограничен 128 МиБ RAM и 0,3 CPU. На время обновления мигратор может потребовать ещё 128 МиБ RAM и 0,3 CPU. Бюджет ротации журналов составляет до 30 МиБ на контейнер с учётом `max-size=10m` и `max-file=3`. До окна посчитайте по факту размер архивов и слоёв образов, размеры дампов, место для одновременного хранения старой и новой версии и запас роста Inbox/Outbox. Измерьте размеры и рост БД на тестовом прогоне. Временный архив и распакованные слои занимают место одновременно. Проверьте нагрузку Redis, RabbitMQ и PostgreSQL после пилота и сверяйте её со снимком перед выпуском.
4. Сверьте действующий `COMPOSE_PROJECT_NAME`, набор файлов Compose, профиль Redis и адрес Caddy. Сохраняйте имя проекта и имена томов. Проверяйте итоговый Compose с `config --quiet` из закрытой сессии. Порты 8081, 9091, PostgreSQL, RabbitMQ, Redis и внутренний HTTP Worker остаются в сетях Compose. Существующее правило Caddy обслуживает новые страницы SPA. До включения Go проверьте проксирование на публичном имени и отсутствие прямого доступа к внутренним портам.

## Пакет образов

Соберите пакет в изолированном Linux-окружении на проверенном SHA. Для проверки синтаксиса Compose при сборке достаточно локального `.env` с синтетическими заполнителями обязательных переменных. Реальные DSN и пароли нужны в окружении запуска. Этот пример создаёт отдельные теги и небольшой Compose-файл с именами образов.

```bash
set -euo pipefail
test -z "$(git status --porcelain --untracked-files=normal)"
sha=$(git rev-parse --verify HEAD)
bundle="artifacts/release-$sha"
mkdir -p "$bundle"
cat > "$bundle/images.yaml" <<YAML
services:
  migrate: {image: orderflow-api:$sha}
  api: {image: orderflow-api:$sha}
  worker: {image: orderflow-worker:$sha}
  web: {image: orderflow-web:$sha}
  payments-go-migrate: {image: orderflow-payments-go:$sha}
  payments-go: {image: orderflow-payments-go:$sha}
YAML
images=("orderflow-api:$sha" "orderflow-worker:$sha" "orderflow-web:$sha" "orderflow-payments-go:$sha")
docker compose -f compose.yaml -f compose.payments.yaml -f "$bundle/images.yaml" \
  build api worker web payments-go
docker image inspect --format '{{index .RepoTags 0}} {{.Id}} {{.Os}}/{{.Architecture}} {{.Size}}' \
  "${images[@]}" > "$bundle/image-manifest.txt"
docker image save "${images[@]}" | gzip > "$bundle/images.tar.gz"
(
  cd "$bundle"
  sha256sum images.yaml image-manifest.txt images.tar.gz > SHA256SUMS
  du -h images.tar.gz
)
```

Доставьте конфигурацию из согласованного SHA и этот пакет утверждённым способом. Сверьте `sha256sum -c SHA256SUMS` и платформу образов с VPS. После `docker image load -i images.tar.gz` проверьте локальные ID по манифесту. В дальнейшем используйте `--no-build --pull never` для запуска контейнеров из пакета. GitHub Actions выполняет проверки. Публикация образов и запуск релиза происходят отдельным согласованным действием.

## Резервная копия и привязка текущей версии

В закрытом каталоге с `umask 077` сохраните текущий SHA, `.env`, действующие Compose overrides, конфигурацию Caddy и снимок конфигурации RabbitMQ. Зафиксируйте права PostgreSQL и имена томов. Пример использует действующую конфигурацию Compose из `/opt/orderflow`. Если эксплуатация задаёт проект или overrides параметрами, передайте те же параметры каждой команде.

```bash
cd /opt/orderflow
umask 077
backup_dir=$(mktemp -d /opt/orderflow-backups/orderflow-go.XXXXXXXX)
git rev-parse HEAD > "$backup_dir/previous-sha"
cp -p .env "$backup_dir/orderflow.env"
cp -p deploy/rabbitmq.conf "$backup_dir/rabbitmq.conf"
for service in api worker web; do
  container=$(docker compose ps -q "$service")
  image_id=$(docker inspect --format '{{.Image}}' "$container")
  docker image tag "$image_id" "orderflow-$service:rollback-$(cut -c1-12 "$backup_dir/previous-sha")"
  printf '%s %s\n' "$service" "$image_id" >> "$backup_dir/previous-images"
done
backup_db() {
  docker compose exec -T postgres pg_dump -U orderflow -d "$1" -Fc > "$backup_dir/$1.dump"
  docker compose exec -T postgres pg_restore -l < "$backup_dir/$1.dump" > "$backup_dir/$1.toc"
}
backup_db orderflow
if [[ $(docker compose exec -T postgres psql -X -U orderflow -d postgres -Atc \
  "SELECT 1 FROM pg_database WHERE datname = 'orderflow_payments'") == 1 ]]; then
  backup_db orderflow_payments
fi
docker compose exec -T postgres psql -X -U orderflow -d postgres -v ON_ERROR_STOP=1 \
  > "$backup_dir/roles.txt" <<'SQL'
SELECT rolname, rolsuper, rolcreaterole, rolcreatedb, rolinherit, rolcanlogin
FROM pg_roles
WHERE rolname IN ('orderflow', 'orderflow_payments_owner', 'orderflow_payments_migrator', 'orderflow_payments_app');
SELECT pg_get_userbyid(roleid) AS granted_role, pg_get_userbyid(member) AS granted_to
FROM pg_auth_members
WHERE pg_get_userbyid(member) IN ('orderflow', 'orderflow_payments_migrator', 'orderflow_payments_app');
SQL
docker compose exec -T rabbitmq rabbitmqctl list_bindings -p / source_name destination_name destination_kind \
  > "$backup_dir/rabbit-bindings.txt"
docker compose exec -T rabbitmq rabbitmqctl list_policies -p / > "$backup_dir/rabbit-policies.txt"
(
  cd "$backup_dir"
  sha256sum ./*.dump > SHA256SUMS
  sha256sum -c SHA256SUMS
)
```

Создайте `/opt/orderflow-backups` заранее с правами оператора и без доступа других пользователей. Сохраните сведения об учётных данных PostgreSQL в штатном хранилище отдельно от дампов. Дампы двух БД отражают разные моменты времени. Для согласованного восстановления после приёма Go-заказов нужен отдельный план с остановкой создания заказов, проверкой обеих Saga-очередей, Inbox/Outbox и независимым испытанием восстановления. Бэкап RabbitMQ фиксирует настройки и привязки. Сообщения RabbitMQ продолжают храниться на существующем томе.

Проверьте восстановление на отдельном Linux-стенде с PostgreSQL 16. Укажите в `restore_test_env` путь к закрытому env-файлу со стендовыми паролями вне checkout. Укажите в `backup_dir` путь к проверенным дампам. Следующие команды создают новый именованный том в отдельном проекте. Замените суффикс проекта на уникальный для каждого испытания.

```bash
restore_compose() {
  docker compose -p orderflow-restore-dryrun --env-file "$restore_test_env" -f compose.yaml "$@"
}
restore_compose up --wait postgres
restore_compose exec -T postgres pg_restore --exit-on-error -U orderflow -d orderflow \
  < "$backup_dir/orderflow.dump"
if [[ -f "$backup_dir/orderflow_payments.dump" ]]; then
  # Создаём роли и БД. Схема payments и её ACL поступят из дампа.
  sed '/^\\connect orderflow_payments/,$d' services/payments-go/migrations/bootstrap.psql \
    | restore_compose exec -T postgres psql -X -U orderflow -d postgres -v ON_ERROR_STOP=1
  restore_compose exec -T postgres pg_restore --exit-on-error -U orderflow -d orderflow_payments \
    < "$backup_dir/orderflow_payments.dump"
fi
```

Сверьте каталог объектов, количество заказов и Saga, незавершённые Outbox и версию миграций с исходным снимком. Для пробной обработки используйте синтетические команды в отдельном RabbitMQ. При работе с дампами соблюдайте те же правила доступа, что и для production. Перенос резервной копии на внешний ресурс согласовывается отдельно.

## Однократная подготовка PostgreSQL и RabbitMQ

На существующем PostgreSQL администратор проверяет наличие `orderflow_payments` и трёх ролей по [bootstrap](../../services/payments-go/migrations/bootstrap.psql). При их отсутствии выполните bootstrap из БД `postgres` штатной административной ролью.

```bash
docker compose exec -T postgres psql -X -U orderflow -d postgres -v ON_ERROR_STOP=1 \
  < services/payments-go/migrations/bootstrap.psql
docker compose exec postgres psql -X -U orderflow -d postgres
```

В `psql` выполните `\password orderflow_payments_migrator` и `\password orderflow_payments_app`. Для частично созданного окружения сначала проверьте свойства существующих объектов и выполните недостающие шаги. В режиме приложения выдаётся только `CONNECT` к платёжной БД, `USAGE` в схеме и DML, определённый миграцией. `orderflow_payments_owner` имеет `NOLOGIN`. Мигратор получает членство в роли владельца и использует `SET LOCAL ROLE`. Сверьте запрет доступа к таблицам заказа и DDL под учётной записью приложения на копии production. У PostgreSQL есть наследуемый через `PUBLIC` доступ подключения к другим базам. Ограничьте две новые LOGIN-роли правилами `pg_hba.conf` перед существующими общими правилами. Подставьте реальный CIDR сети `backend`. Для `hostssl` заранее подтвердите TLS. [Миграция платежей](../../services/payments-go/migrations/001_payments.sql)

```text
host  orderflow_payments  orderflow_payments_app,orderflow_payments_migrator  BACKEND_CIDR  scram-sha-256
host  all                 orderflow_payments_app,orderflow_payments_migrator  all           reject
local all                 orderflow_payments_app,orderflow_payments_migrator                reject
```

Проверьте кандидат через `pg_hba_file_rules` (`error IS NOT NULL` должен вернуть пустой результат), затем примените reload через `SELECT pg_reload_conf()` в согласованном окне. Проверьте положительное подключение к платёжной БД из `backend`, отказ к базе заказа для обеих новых ролей и прежнюю готовность API. При ошибке восстановите сохранённую конфигурацию HBA и повторите reload. Актуальный путь возвращает `SHOW hba_file`. Сохраняйте существующие записи и правила остальных приложений.

Сохраните vhost, в котором .NET объявляет существующие очереди. В примере это `/`. Создайте отдельного пользователя Go с паролем из хранилища и без административных тегов. Для RabbitMQ проверьте локальную справку `rabbitmqctl help add_user` и используйте интерактивный ввод пароля. Затем в том же vhost выдайте права только на сущности из [контракта](../../src/OrderFlow.Contracts/Payments.cs) и [топологии Go](../../services/payments-go/internal/broker/broker.go).

```bash
vhost=/
docker compose exec rabbitmq rabbitmqctl add_user orderflow_payments
docker compose exec -T rabbitmq rabbitmqctl set_permissions -p "$vhost" orderflow_payments \
  '^orderflow-(go-payment-(commands|quarantine)|payments-(request|cancel|quarantine|attempt-failed|succeeded|failed|compensation-resolved))-v1$' \
  '^orderflow-(go-payment-(commands|quarantine)|payments-(quarantine|attempt-failed|succeeded|failed|compensation-resolved))-v1$' \
  '^orderflow-(go-payment-commands|payments-(request|cancel|quarantine))-v1$'
```

Проверьте этот профиль доступа со штатными объявлениями очередей, DLX, обязательной публикацией и обменом команд в изолированном RabbitMQ. До включения Go сверьте подписки очереди `orderflow-payment-results-v1` на четыре результата. Существующие учётные данные .NET, vhost, обменники и очереди сохраняются. Установите три DSN в закрытом `.env` по [инструкции Compose](containers.md) и сохраните `PAYMENTS_GO_ENABLED=false`. Прежние параметры `REDIS_*`, опции подключения .NET и профили должны соответствовать текущему запуску.

## Порядок обновления

1. Обновите рабочий каталог только до одобренного SHA, сохранив текущие overrides. Определите функцию `release_compose` в той же сессии из `/opt/orderflow`. Подставьте имя действующего проекта и полный путь к `images.yaml` из пакета. В примере задействован профиль `redis`. При наличии эксплуатационных overrides передайте их через `-f` после `compose.yaml` и перед дополнениями. Проверьте список сервисов и `release_compose config --quiet`.

   ```bash
   release_compose() {
     docker compose -p "$current_project" --profile redis -f compose.yaml \
       -f compose.payments.yaml -f "$release_images_file" "$@"
   }
   release_compose config --services
   release_compose config --quiet
   ```
2. При выключенном `PAYMENTS_GO_ENABLED` выполните сборку пакета или загрузку проверенных образов. Примените одноразовые аддитивные миграции.

   ```bash
   release_compose run --rm --no-deps --pull never migrate
   release_compose run --rm --no-deps --pull never payments-go-migrate
   release_compose up --no-deps --no-build --pull never --wait worker
   release_compose up --no-deps --no-build --pull never --wait payments-go
   release_compose up --no-deps --no-build --pull never --wait api web
   bash deploy/orderflow-go-smoke.sh http://127.0.0.1:5080 off --require-redis
   ```

3. Проверьте readiness Worker и Go, привязки, состояние миграций, доступность Redis, отсутствие роста ошибок и расположение портов. Дождитесь устойчивых показателей после перезапуска. Установите `PAYMENTS_GO_ENABLED=true` и обновите только API. Повторите read-only smoke через loopback и публичный HTTPS. После разрешения на создание синтетических заказов выполните smoke с `--demo` один раз.

   ```bash
   release_compose up --no-deps --no-build --pull never --wait api
   bash deploy/orderflow-go-smoke.sh http://127.0.0.1:5080 on --require-redis
   bash deploy/orderflow-go-smoke.sh https://orderflow.investment-tracker.ru on --require-redis --demo
   ```

Скрипту нужны Bash, `curl` и `jq`. Флаг `--require-redis` применим, если Redis включён в существующей конфигурации. Без `--demo` скрипт выполняет чтение. В режиме `--demo` он создаёт один синтетический .NET-заказ и, при включённом opt-in, один Go-заказ с временным отказом. Публичный сценарий компенсации проверяется по истории подготовленного заказа либо выполняется на изолированном стенде через контролируемый дедлайн и тестовую отмену. В production действия отмены, инфраструктурные сбои и нагрузочные испытания исключены из smoke.

## Откат и приёмка

- Для остановки приёма Go-заказов переключите `PAYMENTS_GO_ENABLED=false` и пересоздайте API текущего релиза. Сохраните Worker, Go-сервис, обе базы, RabbitMQ и текущие схемы, пока существующие Saga и сообщения не завершатся. При ошибке Go сначала восстановите доступность текущих компонентов с совместимыми образами и конфигурацией. Автоматический перевод существующей Saga на прежний .NET-маршрут не предусмотрен.
- Проверьте число активных Saga командой `SELECT count(*) FROM "PaymentSagas" WHERE "State" IN ('PendingInventory', 'AwaitingPayment', 'Compensating');` в БД `orderflow`. В `orderflow_payments` проверьте `SELECT count(*) FROM payments.outbox WHERE sent_at IS NULL;`. Через `rabbitmqctl list_queues -p / name messages_ready messages_unacknowledged` проверьте входную и выходную очереди Go. Сверьте состояния Inbox/Outbox, отсутствие необработанных ошибок и поведение после TTL. Проверьте результаты повторно после окна наблюдения. При наличии незавершённых Saga остаётся только отключение новых Go-заказов и восстановление работоспособности текущей связки.
- К предыдущим образам API, Worker и web возвращайтесь после завершения Saga и подтверждения совместимости со схемой на стенде. Учитывайте, что прежняя очистка заказов не знает о новой Saga и может удалить связанные истории по возрасту или лимиту. Зафиксируйте историю принятого пилота перед версионным откатом. Используйте сохранённый Compose с rollback-тегами и прежнюю конфигурацию прокси. Схемы и тома сохраняйте. Обратное применение миграций и восстановление из дампов требуют отдельного решения о допустимых потерях и испытания восстановления.

  После контрольной проверки завершения Saga используйте `release_compose stop payments-go`. Восстановите согласованный предыдущий Compose и действовавшие overrides. В следующем примере `rollback_compose_file` указывает на предыдущий основной Compose, а `current_project` сохраняет имя работающего проекта. Перед запуском добавьте прежние overrides и выберите фактически действовавший профиль.

  ```bash
  previous=$(cut -c1-12 "$backup_dir/previous-sha")
  cat > "$backup_dir/rollback-images.yaml" <<YAML
  services:
    api: {image: orderflow-api:rollback-$previous}
    worker: {image: orderflow-worker:rollback-$previous}
    web: {image: orderflow-web:rollback-$previous}
  YAML
  rollback_compose() {
    docker compose -p "$current_project" --profile redis -f "$rollback_compose_file" \
      -f "$backup_dir/rollback-images.yaml" "$@"
  }
  rollback_compose config --quiet
  rollback_compose up --no-deps --no-build --pull never --wait worker
  rollback_compose up --no-deps --no-build --pull never --wait api web
  curl -fsS --max-time 8 http://127.0.0.1:5080/health/ready
  ```

- Приёмка включает прежний маршрут по умолчанию, Go успех, временную ошибку с повтором, окончательный отказ, исчерпание попыток, историю взаимодействия и CorrelationId, переходы Architecture/Diagnostics и проверку мобильного интерфейса. Отдельно подтвердите стендовые сценарии с повторами, отменой, поздним успехом и компенсацией. Сопоставьте состояние доступности API, Worker, Go, PostgreSQL, RabbitMQ и Redis с фактическим стендом, а результаты сравнительных замеров — с их методикой.
- После согласованного выпуска выполните повторный read-only smoke, запишите SHA, IDs образов, длительность простоя и показатели ресурсов. Сверьте соседние сайты с их исходными health-проверками при наличии доступа. Завершение выпуска, перенос рабочей копии и учебные материалы имеют отдельную контрольную точку после production-приёмки.
