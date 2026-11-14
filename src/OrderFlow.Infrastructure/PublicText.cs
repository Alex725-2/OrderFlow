namespace OrderFlow.Infrastructure;

// Public Russian text is separate from event names, enum values and transport contracts.
public static class PublicText
{
    public const string OrderCreated = "Заказ и исходящее событие сохранены в одной транзакции PostgreSQL. Ожидается доставка фоновому обработчику.";
    public const string InventoryReserved = "Фоновый обработчик зарезервировал товар. Оплата поставлена в очередь.";
    public const string OrderCompleted = "Обработка заказа успешно завершена.";
    public const string InventoryReleased = "Демонстрационный резерв товара снят.";
    public const string PaymentDeclined = "Демонстрационная оплата отклонена. Неустранимые ошибки не повторяются.";
    public const string PaymentFailed = "Оплата не выполнена после ограниченного числа попыток. Исходное сообщение сохранено в очереди ошибок оплаты.";
    public const string InventoryFailed = "Резервирование товара не выполнено после ограниченного числа попыток. Сообщение сохранено в очереди ошибок резервирования.";
    public const string IdempotencyRequired = "Передайте непустой UUID в заголовке Idempotency-Key.";
    public const string IdempotencyConflict = "Этот ключ идемпотентности уже использован для другого запроса.";
    public const string ValidationTitle = "Проверьте введённые данные.";
    public const string RateLimited = "Демосистема перегружена. Подождите минуту и повторите попытку.";

    public static string PaymentSucceeded(int attempts) => $"Демонстрационная оплата выполнена. Номер попытки: {attempts}. Реальные деньги не списывались.";
    public static string PaymentRetried(int retries) => $"Оплата восстановлена после временных сбоев. Число повторов: {retries}. Интервалы: 2, 4 и 6 секунд; не более 3 повторов.";

    public static string ErrorTitle(int status) => status switch {
        400 => ValidationTitle,
        404 => "Данные не найдены.",
        405 => "Метод запроса не поддерживается.",
        409 => "Конфликт данных.",
        413 => "Превышен допустимый размер запроса.",
        415 => "Формат запроса не поддерживается.",
        429 => "Слишком много запросов.",
        _ => "Не удалось выполнить запрос."
    };
    public static string ErrorDetail(int status) => status switch {
        400 => "Проверьте формат JSON, значения полей и параметры запроса.",
        404 => "Запрошенные данные отсутствуют или уже удалены из демосистемы.",
        409 => IdempotencyConflict,
        413 => "Размер тела запроса не должен превышать 4 КБ.",
        429 => RateLimited,
        _ => "Повторите попытку позже."
    };

    // Localize old English demo records at the HTTP boundary, without updating stored history.
    // Call only for response entities (queries use AsNoTracking).
    public static Order ForDisplay(Order order)
    {
        order.ProductName = Catalog.Products.FirstOrDefault(p => p.Id == order.ProductId)?.Name ?? order.ProductName;
        order.FailureReason = LocalizeFailure(order.FailureReason);
        foreach (var item in order.Events)
            item.Description = item.Type switch {
                "OrderCreated" => OrderCreated,
                "InventoryReserved" => InventoryReserved,
                "PaymentSucceeded" => PaymentSucceeded(order.PaymentAttempts),
                "PaymentRetried" => PaymentRetried(Math.Max(0, order.PaymentAttempts - 1)),
                "OrderCompleted" => OrderCompleted,
                "InventoryReleased" => InventoryReleased,
                "OrderFailed" => order.FailureReason ?? LocalizeFailure(item.Description)!,
                _ => ContainsRussian(item.Description) ? item.Description : "Событие обработки заказа сохранено."
            };
        return order;
    }
    private static string? LocalizeFailure(string? reason) => reason switch {
        null => null,
        "Synthetic payment declined. Terminal failures are not retried." => PaymentDeclined,
        "Payment processing failed after bounded retries. The original message is retained in the payment error queue." => PaymentFailed,
        "Inventory processing failed after bounded retries. See the inventory error queue." => InventoryFailed,
        _ => ContainsRussian(reason) ? reason : "Обработка заказа завершилась ошибкой."
    };
    private static bool ContainsRussian(string text) => text.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё');
}
