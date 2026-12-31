# Контейнеры OrderFlow.Go

[Дополнение Compose](../../compose.payments.yaml) добавляет платёжный сервис и одноразовый мигратор. Они используют существующие контейнеры PostgreSQL 16 и RabbitMQ на внутренней сети `backend`. Оба запускаются из одного образа. Имя PostgreSQL указывается в DSN, а платёжные данные и права хранятся отдельно в `orderflow_payments`. .NET API обращается к Go по gRPC на `payments-go:9091` и проверяет состояние через HTTP на `payments-go:8081`. Эти порты доступны внутри `backend`.

[Dockerfile](../../services/payments-go/Dockerfile) собирает два бинарника с `CGO_ENABLED=0` и копирует их в образ Alpine с сертификатами. Контейнер работает с UID и GID 65532, файловой системой только для чтения и без Linux capabilities. Для сервиса и мигратора заданы 128 MiB RAM, 0,3 CPU и максимум 64 процесса. `GOMEMLIMIT=96MiB` задаёт мягкий предел управляемой памяти Go внутри лимита контейнера. Значения служат стартовой конфигурацией и проверяются на стенде под нагрузкой.

Образ проверяет готовность через `/health/ready`. Эта проверка учитывает подключение к PostgreSQL, готовность RabbitMQ и завершение приложения. Compose посылает `SIGTERM` и даёт сервису 20 секунд на остановку. Приложение прекращает работу фоновых обработчиков, завершает HTTP и gRPC и ожидает выхода рабочих горутин.

## Первый запуск на отдельном стенде

Выполняйте команды из корня репозитория в Linux с Docker Compose v2 на тестовом хосте. Перед запуском подготовьте приватный `.env` на основе существующего `.env.example`. Добавьте три значения из хранилища учётных данных.

| Переменная | Значение |
| --- | --- |
| `PAYMENTS_DATABASE_URL` | DSN для `orderflow_payments_app` на `postgres:5432/orderflow_payments` |
| `PAYMENTS_MIGRATOR_URL` | DSN для `orderflow_payments_migrator` на том же PostgreSQL |
| `PAYMENTS_AMQP_URL` | AMQP URL для `rabbitmq:5672` с пользователем, паролем и vhost, который использует .NET. Для `/` суффикс URL — `/%2F` |
| `PAYMENTS_GO_ENABLED` | `false` при подготовке стенда. Установите `true` после проверки миграций, готовности сервиса и привязок очередей Worker |

Процентное кодирование применяется к специальным символам в паролях и имени vhost внутри URL. Используйте `sslmode`, соответствующий реальной конфигурации PostgreSQL. В изолированной сети CI применяется `sslmode=disable`. Для повторного запуска используйте тот же Compose project name. Задайте свободный порт `5080` для `web` согласно базовому Compose.

```bash
compose() {
  docker compose -p orderflow-go-stand --env-file .env \
    -f compose.yaml -f compose.payments.yaml "$@"
}
compose config --quiet
compose up --wait postgres rabbitmq
compose exec -T postgres psql -U orderflow -d postgres \
  -f - < services/payments-go/migrations/bootstrap.psql
```

Администратор PostgreSQL задаёт секреты двух LOGIN-ролей через `\password` в интерактивном `psql`. Значения должны соответствовать DSN в `.env`. Такой bootstrap применяется к пустому стенду один раз. При повторном запуске администратор проверяет существующие роли, владельца базы и схему перед изменениями. Мигратор повторно применяет только отсутствующие миграции.

```bash
compose build payments-go api worker web
compose up --wait payments-go api worker web
compose exec payments-go id
compose ps --all payments-go payments-go-migrate
docker image inspect orderflow-payments-go:local --format 'size_bytes={{.Size}}'
```

Убедитесь, что Worker объявил подписки на события оплаты, и проверьте готовность API и платёжного сервиса. После установки `PAYMENTS_GO_ENABLED=true` пересоздайте API командой `compose up --wait api`. Для возврата к приёму только .NET-заказов установите `false` и снова пересоздайте API. Go-сервис и Worker остаются запущенными, чтобы завершить уже принятые Go-заказы.

При проверке штатной остановки на стенде `compose stop payments-go` должен завершить контейнер с кодом `0`. `compose logs payments-go` должен содержать `payment service stopped`. После проверки `compose up --wait payments-go` восстанавливает сервис с теми же данными.

## Автоматические проверки

[Workflow Payments Go container checks](../../.github/workflows/payments-go-checks.yml) содержит команды сборки и испытаний Compose. Для подтверждения точного SHA используйте прогон по push ветки `feature/orderflow-go`. Прогон по PR проверяет временный результат слияния. Временное дополнение Compose подключает PostgreSQL и RabbitMQ к loopback runner для `go test -race` и .NET Saga. Команды управления из тестов адресуют только контейнеры этого Compose-проекта. Полный Compose запускается с ограниченными правами RabbitMQ для Go. Сценарий проходит по HTTP через web и API. Для подтверждения gRPC запрос статуса созданного Go-заказа должен вернуть `availability: available` и историю платежа. Workflow проверяет ограничения контейнера, health/readiness, код выхода и запись о завершении после SIGTERM. Тестовые дампы восстанавливаются в отдельный Compose-проект. Команды замеров приведены в [benchmarks.md](benchmarks.md).

Локальная проверка 30.12.2026 подтвердила синтаксис YAML и команд Bash, `go test -count=1 ./...` для тестов без внешних зависимостей и кросс-сборку обоих Linux/amd64 бинарников с `CGO_ENABLED=0` и `-trimpath`. В первоначальной кросс-сборке до итоговых правок ревью размеры бинарников составили 25 162 895 и 14 282 934 байта соответственно.

В рабочей Windows-среде Docker CLI и совместимый GCC отсутствуют, дистрибутивы WSL не установлены. Сборка Dockerfile, итоговый размер образа, PostgreSQL 16, прогоны с race detector и сигнал контейнеру ожидают выполнения workflow или изолированного Linux-прогона. Установка системных компонентов и доступ к production для этих проверок не требуются.
