# Интеграция платежей и Saga

## Владение и маршрутизация

`POST /api/orders` остаётся legacy-входом. `POST /api/payments/demo-orders` с тем же телом и `Idempotency-Key` явно выбирает Go. Приём через Go выключен по умолчанию, включается настройкой `Payments__GoEnabled`. Маркер маршрута, состояние Saga и стабильные идентификаторы команд хранятся в `PaymentSagas`, связанной с заказом. В старых строках такой записи нет. Контракт ответа прежнего API сохраняется.

`POST /api/payments/demo-orders/{orderId}/cancel` запрашивает отмену. `GET /api/payments/demo-orders/{orderId}/payment` возвращает фазу Saga и фактическую доступность gRPC. `Payments__GrpcUrl` задаёт внутренний адрес Go. Тайм-аут RPC — 2 секунды. Чтение статуса не меняет Saga. `Payments__DeadlineSeconds` и `Payments__MaxActiveOrders` управляют отдельными сроком и лимитом активных Go-заказов.

```mermaid
sequenceDiagram
    participant API as ASP.NET API
    participant DB as PostgreSQL orderflow
    participant MQ as RabbitMQ
    participant W as .NET Worker
    participant G as Go Payment Service
    participant PG as PostgreSQL orderflow_payments
    API->>DB: Order + PaymentSaga + EF Outbox
    DB->>MQ: OrderCreated
    MQ->>W: Резерв товара
    W->>DB: Резерв + AwaitingPayment + EF Outbox
    DB->>MQ: RequestPaymentV1
    MQ->>G: Команда платежа
    G->>PG: Inbox + попытка + Outbox
    PG->>MQ: Версионированный результат
    MQ->>W: Обновление Saga
    W->>DB: Результат + EF Inbox/Outbox
    API->>G: GetPaymentStatus по gRPC
```

.NET владеет заказом, логическим резервом, Saga и инвалидацией Redis. Go владеет платежом, попытками, компенсацией и журналом платежа. Оба участника используют локальные транзакции. .NET не читает платёжную БД.

## Переходы

| Состояние | Событие | Итог |
|---|---|---|
| `PendingInventory` | Резерв успешен | `AwaitingPayment`, RequestPaymentV1 помещается в EF Outbox |
| `AwaitingPayment` | Временная ошибка | Отражается попытка. Go сохраняет и планирует повтор |
| `AwaitingPayment` | Успех до дедлайна | `Completed`, прежний OrderCompleted и инвалидация Redis |
| `AwaitingPayment` | Отказ или исчерпание попыток | `Failed`, логический резерв освобождается один раз |
| `PendingInventory` / `AwaitingPayment` | Отмена или срок истёк | `Compensating`, CancelPaymentV1 с устойчивым MessageId |
| `Compensating` | Поздний успех | Заказ остаётся в компенсации. Успех не завершает заказ |
| `Compensating` | Подтверждённый void, reversal или уже терминальный платёж | `Compensated`, имеющийся резерв освобождается один раз |

Переходы защищены блокировкой строки Saga. Worker сверяет PaymentId, CorrelationId, версию, сумму, валюту и допустимость результата для текущего состояния. Повторные и устаревшие результаты не меняют заказ. Дедлайн читается по PostgreSQL. Фоновая проверка возобновляет работу с сохранёнными сроками при перезапуске Worker. Остановка Go оставляет активный заказ в текущем маршруте. Откат включения начинается с отключения новых Go-заказов и завершения существующих Saga. Down-миграция удаляет маркер маршрута и для работающего контура с принятыми Go-заказами непригодна.

## Хранение

Legacy сохраняет 24 часа от создания и лимит 2 000 свежих записей. Ни одна из этих веток не удаляет Go-заказы. Отдельная ветка удаляет только Go-заказы с терминальной фазой после 24 часов от последнего изменения. Возраст активного заказа и число legacy-записей на него не влияют.

Go-платёж, Inbox и Outbox сохраняются в собственной БД, включая сведения, нужные для дедупликации. Текущий контур ограничен числом активных Go-заказов, 2 000 удерживаемых Saga и бюджетом 20 000 принятых Go-заказов на базу. При исчерпании бюджета новые заказы отклоняются. Откат транзакции может потратить позицию последовательности. Таблица `PaymentAdmissions` сохраняет только уникальный HTTP-ключ после очистки заказа. Повтор такого ключа возвращает 410 на Go-входе и конфликт на legacy-входе. Для длительного публичного пилота перед снятием бюджета нужна отдельная согласованная политика архивирования с горизонтом переигрывания сообщений.

## Файлы и точки для обучения

- [Контракты и exchanges](../../src/OrderFlow.Contracts/Payments.cs) · [Настройка MassTransit](../../src/OrderFlow.Infrastructure/ServiceSetup.cs).
- [Opt-in API](../../src/OrderFlow.Api/PaymentEndpoints.cs) · [gRPC gateway](../../src/OrderFlow.Api/PaymentStatusGateway.cs).
- [PaymentSaga, блокировка и публикация команд](../../src/OrderFlow.Infrastructure/PaymentSaga.cs) · [развилка резервирования](../../src/OrderFlow.Worker/Consumers.cs).
- [Обработчик результатов](../../src/OrderFlow.Worker/PaymentResultConsumer.cs) · [восстановление дедлайнов](../../src/OrderFlow.Worker/PaymentDeadlineService.cs) · [очистка](../../src/OrderFlow.Worker/RetentionService.cs).
- [Интеграционные проверки](../../tests/OrderFlow.Tests/PaymentSagaIntegrationTests.cs) · [локальный оркестратор](../../scripts/test-payments-saga.py).

## Локальный прогон

Из feature-worktree выполните `py -3.12 -B scripts/test-payments-saga.py`. Используется подготовленное окружение `C:\Tools\OrderFlow.Go` и локальный PostgreSQL вне PATH. PostgreSQL, RabbitMQ и Redis запускаются с отдельными данными и loopback-портами. Для Redis используется переносимый [Windows-порт Redis 7.4.8](https://github.com/redis-windows/redis-windows/releases/tag/7.4.8) под `C:\Tools\OrderFlow.Go\redis-7.4.8`. Архив `Redis-7.4.8-Windows-x64-msys2.zip` проверен по SHA-256 `8e2c889d3dab9d55d64f484cef4105d3348326c16ef7d27bd9ec492bfe8480f2`. Глобальный PATH и службы Windows не меняются.

Обязательные проверки на этапе контейнеризации сохраняются. Использовать Linux с GCC для `go test -race`, собрать Dockerfile, проверить миграции и интеграцию на PostgreSQL 16 и штатную остановку Go-контейнера сигналом. Публичный opt-in и доступ к команде отмены требуют согласования перед выпуском.

## Файлы этапа

- `OrderFlow.Contracts/Payments.cs`.
- `OrderFlow.Api/{PaymentEndpoints.cs,PaymentStatusGateway.cs,Program.cs,OrderFlow.Api.csproj}`.
- `OrderFlow.Infrastructure/{PaymentSaga.cs,OrderDbContext.cs,ServiceSetup.cs}`, миграция `20261229175430_AddPaymentSaga` и снимок EF.
- `OrderFlow.Worker/{Consumers.cs,PaymentDeadlineService.cs,PaymentResultConsumer.cs,Program.cs,RetentionService.cs,WorkerSetup.cs}`.
- `tests/OrderFlow.Tests/{IntegrationTests.cs,PaymentSagaIntegrationTests.cs}`, `scripts/test-payments-saga.py`, общий запуск стенда `services/payments-go/test-local.py`.
- Корневой `Dockerfile` включает proto для прежней контейнерной сборки API. Этот отчёт, карточка проекта и контрольная точка содержат инструкции продолжения.

## Проверки

Полный локальный прогон завершился кодом 0: **116/116**. В том числе 9 прежних проверок с реальными PostgreSQL и RabbitMQ, 6 проверок на Redis 7.4.8 и 4 проверки Saga. У legacy подтверждены прежние числа попыток 1/3/1/4 для normal, transient, terminal и retry-exhausted. У Go подтверждены успех, временная ошибка, отказ, исчерпание попыток, отмена до резерва, поздний успех с последующим reversal, недоступность Go и RabbitMQ. Изолированные PostgreSQL 15.0 и RabbitMQ 4.1.8 использовали отдельные данные. Журнал полного прогона — `C:\Tools\OrderFlow.Go\runs\payments-yr91a7bd\dotnet-tests.log`.

Проверка EF `migrations has-pending-model-changes` завершилась кодом 0. Новый снимок совпадает с моделью. Тест очистки создаёт более 2 000 legacy-записей, отдельные просроченные Go-заказы во всех активных состояниях и терминальные заказы с разным временем завершения. Проверены сохранность активных строк, удаление по обеим прежним веткам и HTTP 410 при повторе ключа ранее очищенного Go-заказа.

Финальный адресный прогон Saga завершился **4/4**. В усиленном наборе повторена реальная команда Go с прежним и новым MessageId, проверены два ACK без второй попытки оплаты. Пять конкурентных результатов и устаревшее событие дали единственное завершение активной Saga. После рестарта Worker обработал сохранённые дедлайны для заказа, уже ожидавшего Go, и для заказа, принятого во время остановки RabbitMQ. В сценарии позднего успеха после отмены проверены `Failed`, одна компенсация, одно освобождение резерва и отсутствие `OrderCompleted`. Журнал — `C:\Tools\OrderFlow.Go\runs\payments-7jzyjx01\dotnet-tests.log`.
