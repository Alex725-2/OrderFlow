import { api } from './api';

export type RedisMode = 'enabled' | 'disabled' | 'simulatedFailure';

export function updateRedisMode(mode: RedisMode) {
  return api<{ mode: RedisMode }>('/redis/mode', { method: 'PUT', body: JSON.stringify({ mode }) });
}

export interface RedisMetrics {
  hits: number | null;
  misses: number | null;
  hitRatio: number | null;
  bypasses: number | null;
  errors: number | null;
  writes: number | null;
  writeErrors: number | null;
  postgreSqlLoads: number | null;
  staleWriteRejected: number | null;
  lockAcquired: number | null;
  lockContention: number | null;
  lockWaitTimeout: number | null;
  lockWriteRejected: number | null;
  averageRedisReadMs: number | null;
  averagePostgreSqlLoadMs: number | null;
}

export interface RedisStats {
  enabled: boolean;
  mode: RedisMode;
  canChangeMode?: boolean;
  available: boolean | null;
  circuitBreaker: 'disabled' | 'open' | 'closed';
  metricsScope: string;
  cacheInvalidations: number | null;
  cacheInvalidationsScope: string;
  startedAt: string;
  generatedAt: string;
  ttl: { dashboardTtlSeconds: number; ordersListTtlSeconds: number; orderDetailsTtlSeconds: number; ttlJitterPercent: number };
  lock: { ttlMs: number; waitMs: number; pollMs: number };
  metrics: Record<'total' | 'dashboard' | 'ordersList' | 'orderDetails', RedisMetrics>;
  server: {
    version: string | null;
    uptimeSeconds: number | null;
    usedMemoryBytes: number | null;
    maxMemoryBytes: number | null;
    keyCount: number | null;
    evictedKeys: number | null;
    expiredKeys: number | null;
  } | null;
}

export interface Sample {
  at: number;
  startedAt: string;
  totals: RedisMetrics;
  hits: number | null;
  misses: number | null;
  memory: number | null;
}

const counters = [
  'hits', 'misses', 'bypasses', 'errors', 'writes', 'writeErrors', 'postgreSqlLoads',
  'staleWriteRejected', 'lockAcquired', 'lockContention', 'lockWaitTimeout', 'lockWriteRejected',
] as const;

function delta(current: number | null, previous: number | null | undefined) {
  return current == null || previous == null ? null : current - previous;
}

export function appendSample(history: Sample[], stats: RedisStats): Sample[] {
  const at = Date.parse(stats.generatedAt);
  if (!Number.isFinite(at)) return history;
  const totals = stats.metrics.total;
  const last = history.at(-1);
  if (last && last.startedAt === stats.startedAt && at <= last.at) return history;
  const sameCounters = last?.startedAt === stats.startedAt &&
    !counters.some(key => (delta(totals[key], last.totals[key]) ?? 0) < 0);
  const previous = sameCounters ? last : undefined;
  return [...(sameCounters ? history : []), {
    at, startedAt: stats.startedAt, totals,
    hits: delta(totals.hits, previous?.totals.hits),
    misses: delta(totals.misses, previous?.totals.misses),
    memory: stats.server?.usedMemoryBytes ?? null,
  }].slice(-60);
}

type PollCallbacks = {
  data: (stats: RedisStats) => void;
  error: (error: unknown) => void;
  busy: (busy: boolean) => void;
};

export function startRedisPolling(
  callbacks: PollCallbacks,
  request = (signal: AbortSignal) => api<RedisStats>('/redis/stats', { signal }),
) {
  const controller = new AbortController();
  let timer: ReturnType<typeof setTimeout>;
  let pending = false;

  async function refresh() {
    if (pending || controller.signal.aborted) return;
    clearTimeout(timer);
    pending = true;
    callbacks.busy(true);
    try {
      const stats = await request(controller.signal);
      if (!controller.signal.aborted) callbacks.data(stats);
    } catch (error) {
      if (!controller.signal.aborted) callbacks.error(error);
    } finally {
      pending = false;
      if (!controller.signal.aborted) {
        callbacks.busy(false);
        timer = setTimeout(refresh, 3000);
      }
    }
  }

  void refresh();
  return {
    refresh,
    stop() {
      controller.abort();
      clearTimeout(timer);
    },
  };
}
