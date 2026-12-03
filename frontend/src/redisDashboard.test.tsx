import { renderToStaticMarkup } from 'react-dom/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { RedisDashboardView } from './RedisDashboard';
import { appendSample, startRedisPolling, updateRedisMode } from './redisStats';
import type { RedisMetrics, RedisStats, Sample } from './redisStats';

const startedAt = '2026-01-01T00:00:00Z';

function snapshot(index = 1, hits = 12, misses = 4): RedisStats {
  const metrics: RedisMetrics = {
    hits, misses, hitRatio: hits + misses === 0 ? null : hits / (hits + misses),
    bypasses: 1, errors: 2, writes: 4, writeErrors: 1, postgreSqlLoads: 5, staleWriteRejected: 2,
    lockAcquired: 4, lockContention: 2, lockWaitTimeout: 1, lockWriteRejected: 0,
    averageRedisReadMs: 1.5, averagePostgreSqlLoadMs: 9,
  };
  return {
    enabled: true, mode: 'enabled', available: true, circuitBreaker: 'closed', metricsScope: 'api-process',
    cacheInvalidations: null, cacheInvalidationsScope: 'worker-process-unavailable', startedAt,
    generatedAt: new Date(Date.parse(startedAt) + index * 3000).toISOString(),
    ttl: { dashboardTtlSeconds: 10, ordersListTtlSeconds: 10, orderDetailsTtlSeconds: 15, ttlJitterPercent: 20 },
    lock: { ttlMs: 3000, waitMs: 200, pollMs: 25 },
    metrics: { total: metrics, ordersList: metrics, orderDetails: metrics, dashboard: metrics },
    server: { version: '7.4.8', uptimeSeconds: 900, usedMemoryBytes: 2 ** 20, maxMemoryBytes: 2 ** 21, keyCount: 6, evictedKeys: 0, expiredKeys: 4 },
  };
}

function render(stats: RedisStats | null, error = '') {
  const history = stats ? appendSample([], stats) : [];
  return renderToStaticMarkup(<RedisDashboardView stats={stats} history={history} error={error}
    busy={!stats && !error} refresh={() => {}} changeMode={() => {}} changingMode={false} modeError="" />);
}

describe('страница мониторинга Redis', () => {
  it('показывает статистику, настройки, сервер и прогресс памяти', () => {
    const page = render(snapshot());
    for (const text of ['Мониторинг Redis', 'Redis включён', 'В сети', '7.4.8', '75 %', 'Orders List',
      'Lock Acquired', 'Cache Invalidation', 'Distributed Lock TTL', 'Нет данных — метрика Worker']) {
      expect(page).toContain(text);
    }
    expect(page).toMatch(/<progress[^>]*value="0.5"/);
    expect(page).toContain('aria-label="График: Cache Hit Ratio"');
  });

  it('показывает null как отсутствие данных и сохраняет измеренный ноль', () => {
    const stats = snapshot(1, 0, 0);
    stats.server = null;
    stats.metrics.total.averageRedisReadMs = null;
    const page = render(stats);
    expect(page).toMatch(/Cache Hit Ratio.*?<strong>—<\/strong>/s);
    expect(page).toMatch(/Cache Hits.*?<strong>0<\/strong>/s);
    expect(page).not.toContain('<progress');
    expect(page).toContain('Пока нет данных для графика');
  });

  it('различает выключенный и недоступный Redis', () => {
    const stats = snapshot();
    expect(render({ ...stats, mode: 'disabled', circuitBreaker: 'disabled' }))
      .toContain('Redis выключен. Запросы к данным обслуживает PostgreSQL.');
    const offline = render({ ...stats, available: false, circuitBreaker: 'open', server: null });
    expect(offline).toContain('Сервер Redis: Недоступен');
    expect(offline).toContain('Открыт');
  });

  it('показывает режим из статистики отдельно от состояния сервера, подписи и заголовки схем', () => {
    const page = render({ ...snapshot(), mode: 'simulatedFailure', circuitBreaker: 'open' });
    expect(page).toContain('<option value="simulatedFailure" selected="">');
    expect(page).toContain('Сервер Redis: В сети');
    for (const label of [
      'Lock Acquired (Захвачено блокировок)',
      'Lock Contention (Конкуренция за блокировку)',
      'Lock Wait Timeout (Истекло время ожидания)',
      'Stale Write Rejected (Отклонено записей из-за смены поколения)',
      'Lock Write Rejected (Отклонено записей из-за потери владения блокировкой)',
      'Write Errors (Ошибки записи)',
      'Circuit Breaker (Автоматический выключатель)',
      'Cache Invalidations (Инвалидации кэша)',
      'Чтение данных — Cache Aside',
      'Изменение данных — Event-Driven Cache Invalidation',
    ]) expect(page).toContain(label);
  });

  it('отправляет изменение режима общему API', async () => {
    const fetch = vi.fn(async () => Response.json({ mode: 'disabled' }));
    vi.stubGlobal('fetch', fetch);
    try {
      await expect(updateRedisMode('disabled')).resolves.toEqual({ mode: 'disabled' });
      expect(fetch).toHaveBeenCalledWith('/api/redis/mode',
        expect.objectContaining({ method: 'PUT', body: '{"mode":"disabled"}' }));
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('обозначает устаревшие данные и отличает ошибку первой загрузки', () => {
    expect(render(null)).toContain('Загрузка статистики Redis');
    expect(render(null, 'Ошибка соединения')).not.toContain('Показаны устаревшие данные');
    const stale = render(snapshot(), 'Ошибка соединения');
    expect(stale).toContain('API недоступен');
    expect(stale).toContain('Показаны устаревшие данные');
    expect(stale).toContain('75 %');
  });
});

describe('история замеров', () => {
  it('вычитает накопительные счётчики между фактическими ответами', () => {
    const history = appendSample(appendSample([], snapshot(1, 12, 4)), snapshot(4, 17, 4));
    expect(history[0]).toMatchObject({ hits: null, misses: null });
    expect(history[1]).toMatchObject({ hits: 5, misses: 0 });
    expect(history[1].at - history[0].at).toBe(9000);
    expect(appendSample(history, snapshot(4, 17, 4))).toBe(history);
  });

  it('сбрасывает базу интервала при смене процесса или уменьшении счётчика', () => {
    const history = appendSample([], snapshot(1, 12, 4));
    const restarted = appendSample(history, { ...snapshot(2, 1, 1), startedAt: snapshot(2).generatedAt });
    expect(restarted).toHaveLength(1);
    expect(restarted[0]).toMatchObject({ hits: null, misses: null });
    expect(appendSample(history, snapshot(2, 11, 4))).toHaveLength(1);
    expect(appendSample(restarted, { ...snapshot(3, 5, 2), startedAt: restarted[0].startedAt }).at(-1))
      .toMatchObject({ hits: 4, misses: 1 });
  });

  it('ограничивает историю шестьюдесятью замерами и не заполняет пропуски', () => {
    let history: Sample[] = [];
    for (let i = 1; i <= 65; i++) history = appendSample(history, snapshot(i, i, 0));
    expect(history).toHaveLength(60);
    const next = snapshot(66, 66, 0);
    next.metrics.total.hits = null;
    next.server = null;
    expect(appendSample(history, next).at(-1)).toMatchObject({ hits: null, misses: 0, memory: null });
  });
});

describe('polling', () => {
  afterEach(() => vi.useRealTimers());

  it('обновляет через три секунды и не накладывает ручной запрос', async () => {
    vi.useFakeTimers();
    let resolve!: (value: RedisStats) => void;
    const request = vi.fn(() => new Promise<RedisStats>(complete => { resolve = complete; }));
    const data = vi.fn();
    const polling = startRedisPolling({ data, error: vi.fn(), busy: vi.fn() }, request);
    await vi.advanceTimersByTimeAsync(9000);
    await polling.refresh();
    expect(request).toHaveBeenCalledTimes(1);
    resolve(snapshot());
    await vi.advanceTimersByTimeAsync(2999);
    expect(request).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(request).toHaveBeenCalledTimes(2);
    expect(data).toHaveBeenCalledOnce();
    polling.stop();
  });

  it('возобновляет polling после ошибки, а остановка отменяет и игнорирует поздний ответ', async () => {
    vi.useFakeTimers();
    let resolve!: (value: RedisStats) => void;
    let signal: AbortSignal | undefined;
    const request = vi.fn<(signal: AbortSignal) => Promise<RedisStats>>()
      .mockRejectedValueOnce(new Error('offline'))
      .mockImplementationOnce(token => {
        signal = token;
        return new Promise(complete => { resolve = complete; });
      });
    const error = vi.fn();
    const data = vi.fn();
    const polling = startRedisPolling({ data, error, busy: vi.fn() }, request);
    await vi.advanceTimersByTimeAsync(3000);
    expect(error).toHaveBeenCalledOnce();
    polling.stop();
    expect(signal?.aborted).toBe(true);
    resolve(snapshot());
    await vi.advanceTimersByTimeAsync(12000);
    expect(data).not.toHaveBeenCalled();
    expect(request).toHaveBeenCalledTimes(2);
  });
});
