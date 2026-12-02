using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace OrderFlow.Infrastructure.Caching;

// Singleton владеет одним ConnectionMultiplexer на процесс. Multiplexer распределяет
// команды по своим соединениям и восстанавливает их после обрыва связи.
public sealed class RedisConnection : IDisposable
{
    private readonly RedisCacheOptions settings;
    private readonly Func<ConfigurationOptions, Task<IConnectionMultiplexer>> connect;
    private readonly object gate = new();
    private Task<IConnectionMultiplexer?>? connectionTask;
    private IConnectionMultiplexer? connection;
    private long lastAttempt;
    private bool disposed;

    public RedisConnection(IOptions<RedisCacheOptions> options)
        : this(options, async configuration => await ConnectionMultiplexer.ConnectAsync(configuration).ConfigureAwait(false))
    {
    }

    internal RedisConnection(IOptions<RedisCacheOptions> options,
        Func<ConfigurationOptions, Task<IConnectionMultiplexer>> connect)
    {
        settings = options.Value;
        this.connect = connect;
    }

    internal async Task<IConnectionMultiplexer?> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (!settings.Enabled) return null;
        cancellationToken.ThrowIfCancellationRequested();

        // Блокировка согласует запуск попытки с передачей владения соединением и Dispose.
        // Все ожидающие используют одну Task, чтобы параллельные обращения не открывали отдельные соединения.
        Task<IConnectionMultiplexer?> attempt;
        lock (gate)
        {
            if (disposed) return null;
            // Если исходная попытка завершилась ошибкой, новое обращение повторит её
            // не раньше чем через ConnectTimeoutMs от её запуска.
            if (connectionTask is null ||
                (connectionTask.IsFaulted && Environment.TickCount64 - lastAttempt >= settings.ConnectTimeoutMs))
            {
                lastAttempt = Environment.TickCount64;
                connectionTask = ConnectAsync();
                ObserveFault(connectionTask);
            }
            attempt = connectionTask;
        }

        try
        {
            // Таймаут и отмена ограничивают ожидание этого вызова. Общая попытка
            // продолжает работу для других вызывающих и будущих обращений.
            var multiplexer = await attempt.WaitAsync(TimeSpan.FromMilliseconds(settings.ConnectTimeoutMs), cancellationToken)
                .ConfigureAwait(false);
            lock (gate)
            {
                return disposed ? null : multiplexer;
            }
        }
        catch (RedisException) { return null; }
        catch (TimeoutException) { return null; }
    }

    public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
    {
        var multiplexer = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (multiplexer is null) return false;

        try
        {
            var ping = multiplexer.GetDatabase().PingAsync();
            ObserveFault(ping);
            await ping.WaitAsync(TimeSpan.FromMilliseconds(settings.OperationTimeoutMs), cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (RedisException) { return false; }
        catch (TimeoutException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    private async Task<IConnectionMultiplexer?> ConnectAsync()
    {
        var configuration = ConfigurationOptions.Parse(settings.ConnectionString!);
        // Клиент может вернуть multiplexer без активного соединения и восстановить связь
        // в фоне. FailFast отклоняет команды при разрыве связи без накопления очереди.
        configuration.AbortOnConnectFail = false;
        configuration.ConnectRetry = 0;
        configuration.ConnectTimeout = settings.ConnectTimeoutMs;
        configuration.AsyncTimeout = settings.OperationTimeoutMs;
        configuration.SyncTimeout = settings.OperationTimeoutMs;
        configuration.BacklogPolicy = BacklogPolicy.FailFast;

        var multiplexer = await connect(configuration).ConfigureAwait(false);
        lock (gate)
        {
            if (!disposed)
            {
                connection = multiplexer;
                return multiplexer;
            }
        }

        // Если DI уже освободил singleton, позднее соединение закрывает сама попытка.
        multiplexer.Dispose();
        return null;
    }

    internal static void ObserveFault(Task task)
    {
        // После отмены или таймаута у задачи может не остаться ожидающих.
        // Наблюдаем её исключение без вывода деталей подключения в журнал.
        _ = task.ContinueWith(faulted => { _ = faulted.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Dispose()
    {
        IConnectionMultiplexer? ownedConnection;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ownedConnection = connection;
            connection = null;
        }
        // Одна сторона забирает ресурс под блокировкой, а закрывает вне неё,
        // чтобы сетевое завершение не блокировало доступ к состоянию singleton.
        ownedConnection?.Dispose();
    }
}
