# Spike MassTransit ↔ Go

Два исполняемых приложения проверяют транспортную совместимость на настоящем RabbitMQ. .NET использует ту же версию MassTransit 8.3.6, что и OrderFlow. Spike располагается отдельно от решения и не меняет обработку заказов.

## Инструменты

Версии закреплены для Windows amd64. Распакуйте официальные архивы вне репозитория в `C:\Tools\OrderFlow.Go`. Для другого корня задайте `OF_SPIKE_TOOLS` и скорректируйте пути в примерах. SHA-256 сверяется с источником релиза перед распаковкой.

| Инструмент | Версия и размещение |
|---|---|
| Go SDK | `1.27.5`, `go/`. SHA-256 Windows amd64 ZIP `d32fac0b088b92c35df5c230fd5e8a71f3b68c5196c5c53dd349cbcb989e1847`. [Релизы Go](https://go.dev/dl/) |
| protoc | `37.1`, `protoc/`. SHA-256 ZIP `45c8ba4bd45cee831504da9a1bd410e5c50e3a48bf658553de5586071e7640c0`. [Protocol Buffers](https://github.com/protocolbuffers/protobuf/releases/tag/v37.1) |
| Генераторы Go | `protoc-gen-go v1.36.12`, `protoc-gen-go-grpc v1.6.2`, `bin/`. [Инструкция gRPC](https://grpc.io/docs/languages/go/quickstart/) |
| Erlang/OTP | `27.3.4.21`, `erlang/`. SHA-256 ZIP `2859708c815e52ef8365da50925a97861286d6de0849c243b50f36e2cd85bd93`. [Erlang/OTP](https://www.erlang.org/patches/OTP-27.3.4.21) |
| RabbitMQ | `4.1.8`, `rabbit/rabbitmq_server-4.1.8/`. SHA-256 ZIP `223f48d0e5d94baf154a38079a6cc4fd8e021166b2118749a080bfa1544da348`. [RabbitMQ](https://github.com/rabbitmq/rabbitmq-server/releases/tag/v4.1.8) · [Матрица Erlang](https://www.rabbitmq.com/docs/4.1/which-erlang) |
| Инструменты хоста | .NET SDK `8.0.428` из `global.json`, Python 3.12 для запуска оркестратора |

Нативные ZIP RabbitMQ и Erlang позволяют запустить брокер как временный процесс Win32. Docker Desktop, WSL и установка Windows-службы для spike не требуются. buf имеет смысл добавить при появлении командной потребности в lint/breaking-проверках протокола. Сейчас два закреплённых плагина и protoc дают воспроизводимую генерацию без отдельного инструмента.

## Команды

Выполните из корня feature-worktree в PowerShell. Переменные окружения применяются к текущему процессу.

```powershell
$tools = 'C:\Tools\OrderFlow.Go'
$env:OF_SPIKE_TOOLS = $tools
$env:GOPATH = "$tools\gopath"
$env:GOCACHE = "$tools\go-cache"
$env:GOBIN = "$tools\bin"
$env:GOTOOLCHAIN = 'local'
$go = "$tools\go\bin\go.exe"
& $go install google.golang.org/protobuf/cmd/protoc-gen-go@v1.36.12
& $go install google.golang.org/grpc/cmd/protoc-gen-go-grpc@v1.6.2
dotnet build spikes/payment-wire/dotnet/PaymentWire.csproj -c Release
Push-Location spikes/payment-wire/go
& $go test -count=1 -v ./...
& $go vet ./...
& $go build -o "$tools\bin\payment-wire-go.exe" .
Pop-Location
py -3.12 spikes/payment-wire/run.py
```

Для контрольной генерации RPC передайте оба плагина абсолютными путями через `--plugin=protoc-gen-go=...` и `--plugin=protoc-gen-go-grpc=...`. Параметры `--go_out=paths=source_relative:.` и `--go-grpc_out=paths=source_relative:.` создают два выходных файла для proto c `go_package` и service.

Оркестратор требует свободные локальные порты 5678 (AMQP), 43679 (отдельный EPMD), 25678 (Erlang distribution). Создаёт уникальный каталог `runs/wire-*`, vhost `orderflow_spike`, временную конфигурацию, журналы клиента и Go, снимки очередей и bindings. После остановки брокера скрипт удаляет временный конфиг и проверяет закрытие портов. Для публикации используйте отфильтрованные строки журналов и результаты.

Сценарии harness — обычный двусторонний проход, повтор с тем же message ID, повтор с новым message ID и тем же PaymentId, NACK с requeue, подтверждённый карантин некорректного JSON, mandatory return, остановка/возобновление приложения RabbitMQ и успешный обмен после переподключения того же процесса Go. Дополнительно unit-тесты проверяют обработку неверного URN, денежную точность и конфликт повторного использования ключа. Память процесса Go сбрасывается при новом запуске, поэтому проверка дублей демонстрирует доменный инвариант spike. Устойчивый Inbox/Outbox требует PostgreSQL и отдельных аварийных испытаний на следующем этапе.

## Выбор библиотек

- `github.com/rabbitmq/amqp091-go v1.17.0` — официальный AMQP 0-9-1 клиент RabbitMQ. Позволяет управлять ACK/NACK, publisher confirms и mandatory returns напрямую. Повторное подключение явно принадлежит Go-приложению. [Релиз библиотеки](https://github.com/rabbitmq/amqp091-go/releases/tag/v1.17.0)
- `encoding/json`, `time`, `context` — envelope с типизированным `int64`, UTC и ограниченным временем операций. Транспортные метаданные подтверждаются в дополнение к телу JSON.
- Для сервиса следующего этапа предусмотрены `pgx/v5` для транзакций PostgreSQL и стандартные Go-библиотеки gRPC/Protobuf `grpc-go` и `protobuf-go`. Версии библиотек исполнения закрепляются при добавлении реальных зависимостей модуля сервиса.
