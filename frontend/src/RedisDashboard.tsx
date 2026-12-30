import { useEffect, useRef, useState } from 'react';
import { Activity, AlertCircle, ArrowDown, ArrowRight, Database, Gauge, HardDrive, Layers3, LockKeyhole, RefreshCw, Server, Workflow } from 'lucide-react';
import { appendSample, startRedisPolling, updateRedisMode } from './redisStats';
import type { RedisMetrics, RedisMode, RedisStats, Sample } from './redisStats';
import './redisDashboard.css';

const number = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 2 });
const time = new Intl.DateTimeFormat('ru-RU', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
const dateTime = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'short', timeStyle: 'medium' });
const count = (value: number | null | undefined) => value == null ? '—' : number.format(value);
const ratio = (value: number | null | undefined) => value == null ? '—' : `${count(value * 100)} %`;
const milliseconds = (value: number | null | undefined) => value == null ? '—' : `${count(value)} мс`;
const seconds = (value: number | null | undefined) => value == null ? '—' : `${count(value)} с`;

function bytes(value: number | null | undefined) {
  if (value == null) return '—';
  const units = ['Б', 'КиБ', 'МиБ', 'ГиБ', 'ТиБ'];
  const unit = value === 0 ? 0 : Math.max(0, Math.min(units.length - 1, Math.floor(Math.log(value) / Math.log(1024))));
  return `${count(value / 1024 ** unit)} ${units[unit]}`;
}

function uptime(value: number | null | undefined) {
  if (value == null) return '—';
  const days = Math.floor(value / 86400);
  const hours = Math.floor(value / 3600) % 24;
  const minutes = Math.floor(value / 60) % 60;
  return days ? `${days} д ${hours} ч` : hours ? `${hours} ч ${minutes} мин` : minutes ? `${minutes} мин ${value % 60} с` : seconds(value);
}

const breakerNames = { disabled: 'Выключен', closed: 'Закрыт', open: 'Открыт' };
const breakerText = (stats: RedisStats | null) => stats ? breakerNames[stats.circuitBreaker] : 'Неизвестно';
const modeNames: Record<RedisMode, string> = {
  enabled: 'Redis включён',
  disabled: 'Redis выключен',
  simulatedFailure: 'Имитация недоступности Redis',
};

export default function RedisDashboard() {
  const [stats, setStats] = useState<RedisStats | null>(null);
  const [history, setHistory] = useState<Sample[]>([]);
  const [busy, setBusy] = useState(true);
  const [error, setError] = useState('');
  const [changingMode, setChangingMode] = useState(false);
  const [modeError, setModeError] = useState('');
  const polling = useRef<ReturnType<typeof startRedisPolling> | null>(null);

  useEffect(() => {
    const subscription = startRedisPolling({
      data(next) {
        setStats(next);
        setHistory(previous => appendSample(previous, next));
        setError('');
      },
      error(reason) { setError(reason instanceof Error ? reason.message : 'Не удалось получить статистику.'); },
      busy: setBusy,
    });
    polling.current = subscription;
    return () => { subscription.stop(); polling.current = null; };
  }, []);

  async function changeMode(mode: RedisMode) {
    setChangingMode(true);
    setModeError('');
    try {
      await updateRedisMode(mode);
      await polling.current?.refresh();
    } catch (reason) {
      setModeError(reason instanceof Error ? reason.message : 'Не удалось изменить режим Redis.');
    } finally {
      setChangingMode(false);
    }
  }

  return <RedisDashboardView stats={stats} history={history} busy={busy} error={error}
    changingMode={changingMode} modeError={modeError} changeMode={changeMode}
    refresh={() => { void polling.current?.refresh(); }} />;
}

export function RedisDashboardView({ stats, history, busy, error, refresh, changingMode, modeError, changeMode }: {
  stats: RedisStats | null; history: Sample[]; busy: boolean; error: string; refresh: () => void;
  changingMode: boolean; modeError: string; changeMode: (mode: RedisMode) => void;
}) {
  const total = stats?.metrics.total;
  const server = stats?.server;
  const ttl = stats?.ttl;
  const lock = stats?.lock;
  const available = stats?.available ?? null;
  const memory = server?.usedMemoryBytes;
  const limit = server?.maxMemoryBytes;
  const usage = memory != null && limit != null && limit > 0 ? memory / limit : null;
  const lastUpdate = stats ? new Date(stats.generatedAt) : null;
  return <div className="redis-monitor">
    <header className="redis-heading">
      <div className="redis-heading-title">
        <span className="redis-brand-icon"><Layers3 size={27} /></span>
        <div><h1>Мониторинг Redis</h1><p>Эффективность кэша, блокировки и состояние сервера</p></div>
      </div>
      <button className="redis-refresh" type="button" disabled={busy} onClick={refresh}>
        <RefreshCw size={16} className={busy ? 'spin' : ''} /> Обновить
      </button>
    </header>

    <div className="redis-panel redis-mode">
      <label htmlFor="redis-mode">Режим работы кэша</label>
      <select id="redis-mode" value={stats?.mode ?? ''} disabled={!stats?.canChangeMode || changingMode}
        aria-describedby="redis-mode-note" onChange={event => changeMode(event.target.value as RedisMode)}>
        {!stats && <option value="">Загрузка режима…</option>}
        {Object.entries(modeNames).map(([mode, label]) =>
          <option key={mode} value={mode} disabled={mode === 'enabled' && !stats?.enabled}>{label}</option>)}
      </select>
      <p id="redis-mode-note">{stats?.canChangeMode ? 'Режим применяется ко всему локальному стенду.' : 'Переключение доступно на изолированном стенде.'}</p>
      {stats?.enabled === false && <p>Штатное кэширование выключено в конфигурации API.</p>}
      {changingMode && <p role="status">Изменение режима…</p>}
      {modeError && <p role="alert">{modeError}</p>}
    </div>

    <div className="redis-status" aria-label="Состояние сервера Redis">
      <span className="redis-pill" data-tone={available === true ? 'good' : available === false ? 'bad' : 'neutral'}>
        <i />Сервер Redis: {available === true ? 'В сети' : available === false ? 'Недоступен' : 'Доступность неизвестна'}
      </span>
      <span className="redis-meta">Версия <strong>{server?.version ?? '—'}</strong></span>
      <span className="redis-meta">Circuit Breaker <strong>{breakerText(stats)}</strong></span>
      <span className="redis-meta redis-last">Обновлено {lastUpdate && Number.isFinite(lastUpdate.getTime())
        ? <time dateTime={stats?.generatedAt} title={dateTime.format(lastUpdate)}>{time.format(lastUpdate)}</time> : '—'}</span>
    </div>

    {error ? <div className="redis-notice redis-warning" role="alert"><AlertCircle size={17} />
      <span><strong>API недоступен.</strong> {stats ? 'Показаны устаревшие данные. ' : ''}{error}</span>
    </div> : !stats ? <div className="redis-notice" role="status">Загрузка статистики Redis…</div>
      : stats.mode === 'disabled' ? <div className="redis-notice" role="status">Redis выключен. Запросы к данным обслуживает PostgreSQL.</div>
        : stats.mode === 'simulatedFailure' ? <div className="redis-notice" role="status">API имитирует сбой кэша. Запросы к данным обслуживает PostgreSQL.</div>
        : available === false ? <div className="redis-notice redis-warning" role="status">Redis недоступен. API может читать данные из PostgreSQL.</div> : null}

    <section className="redis-kpis" aria-label="Основные показатели">
      <Kpi label="Cache Hit Ratio" value={ratio(total?.hitRatio)} detail="Доля попаданий в кэш" icon={<Gauge />} accent />
      <Kpi label="Cache Hits" value={count(total?.hits)} detail="Ответы из Redis" icon={<Activity />} />
      <Kpi label="Cache Misses" value={count(total?.misses)} detail="Промахи кэша" icon={<Layers3 />} />
      <Kpi label="Загрузки PostgreSQL" value={count(total?.postgreSqlLoads)} detail="Вызовы загрузчика данных" icon={<Database />} />
      <Kpi label="Ошибки Redis" value={count(total?.errors)} detail="Ошибки операций кэша" icon={<AlertCircle />} />
      <Kpi label="Память Redis" value={bytes(memory)} detail={usage == null ? 'Данные сервера' : `${ratio(usage)} от лимита`} icon={<HardDrive />} />
    </section>

    <section className="redis-section" aria-labelledby="redis-history">
      <div className="redis-section-title"><div><h2 id="redis-history">Динамика показателей</h2>
        <p>История собирается с момента открытия страницы. До 60 замеров. При сбросе счётчиков история начинается заново.</p></div>
        <span className="redis-meta">{count(history.length)} замеров</span>
      </div>
      <div className="redis-charts">
        <Chart title="Cache Hit Ratio" history={history} series={[{ name: 'Доля попаданий', color: '#b83440', read: p => p.totals.hitRatio }]} format={ratio} fixedMax={1} />
        <Chart title="Hits и Misses за интервал" history={history} series={[
          { name: 'Hits', color: '#257359', read: p => p.hits }, { name: 'Misses', color: '#b83440', read: p => p.misses }]} format={count} />
        <Chart title="Среднее время чтения" history={history} series={[
          { name: 'Redis', color: '#b83440', read: p => p.totals.averageRedisReadMs },
          { name: 'PostgreSQL', color: '#257359', read: p => p.totals.averagePostgreSqlLoadMs }]} format={milliseconds} />
        <Chart title="Использование памяти Redis" history={history} series={[
          { name: 'Использовано', color: '#b83440', read: p => p.memory }]} format={bytes} />
      </div>
    </section>

    <section className="redis-panel redis-section" aria-labelledby="redis-efficiency">
      <div className="redis-panel-heading"><h2 id="redis-efficiency">Эффективность кэширования</h2>
        <p>Накопительные показатели текущего процесса API. Загрузки PostgreSQL учитываются по вызовам загрузчика данных.</p></div>
      <div className="redis-table-scroll" tabIndex={0} role="region" aria-label="Таблица эффективности кэширования">
        <table className="redis-table">
          <thead><tr>{['Тип запроса', 'Hits', 'Misses', 'Hit Ratio', 'Bypasses', 'Загрузки PostgreSQL', 'Writes', 'Errors',
            'Чтение Redis, мс', 'Загрузка PostgreSQL, мс'].map(label => <th key={label} scope="col">{label}</th>)}</tr></thead>
          <tbody>{([['dashboard', 'Dashboard'], ['ordersList', 'Orders List'], ['orderDetails', 'Order Details'], ['total', 'Total']] as const)
            .map(([key, label]) => <MetricRow key={key} label={label} metrics={stats?.metrics[key]} total={key === 'total'} />)}</tbody>
        </table>
      </div>
    </section>

    <div className="redis-detail-grid redis-section">
      <section className="redis-panel redis-detail"><h2><LockKeyhole size={17} />Защита от конкурентного доступа</h2>
        <Facts rows={[
          ['Lock Acquired (Захвачено блокировок)', count(total?.lockAcquired)],
          ['Lock Contention (Конкуренция за блокировку)', count(total?.lockContention)],
          ['Lock Wait Timeout (Истекло время ожидания)', count(total?.lockWaitTimeout)],
          ['Stale Write Rejected (Отклонено записей из-за смены поколения)', count(total?.staleWriteRejected)],
          ['Lock Write Rejected (Отклонено записей из-за потери владения блокировкой)', count(total?.lockWriteRejected)],
          ['Write Errors (Ошибки записи)', count(total?.writeErrors)],
          ['Circuit Breaker (Автоматический выключатель)', breakerText(stats)],
          ['Cache Invalidations (Инвалидации кэша)', stats?.cacheInvalidations == null ? 'Нет данных — метрика Worker' : count(stats.cacheInvalidations)],
        ]} />
      </section>
      <section className="redis-panel redis-detail"><h2><Server size={17} />Сервер Redis</h2>
        <div className="redis-memory">
          <div><span>Память</span><strong>{bytes(memory)} / {limit === 0 ? 'без лимита' : bytes(limit)}</strong></div>
          {usage == null ? <div className="redis-memory-empty">Доля использования недоступна</div>
            : <progress aria-label="Использование памяти Redis" value={Math.min(1, usage)} max={1}>{ratio(usage)}</progress>}
        </div>
        <Facts rows={[
          ['Версия', server?.version ?? '—'], ['Время работы', uptime(server?.uptimeSeconds)],
          ['Использовано памяти', bytes(memory)], ['Лимит памяти', limit === 0 ? 'Без лимита' : bytes(limit)],
          ['Количество ключей', count(server?.keyCount)], ['Вытеснено ключей', count(server?.evictedKeys)],
          ['Истекло ключей', count(server?.expiredKeys)],
        ]} />
      </section>
      <section className="redis-panel redis-detail"><h2><Gauge size={17} />Настройки кэша</h2>
        <Facts rows={[
          ['Dashboard TTL', seconds(ttl?.dashboardTtlSeconds)], ['Orders List TTL', seconds(ttl?.ordersListTtlSeconds)],
          ['Order Details TTL', seconds(ttl?.orderDetailsTtlSeconds)],
          ['TTL Jitter', ttl?.ttlJitterPercent == null ? '—' : `±${count(ttl.ttlJitterPercent)} %`],
          ['Distributed Lock TTL', milliseconds(lock?.ttlMs)], ['Lock Wait Timeout', milliseconds(lock?.waitMs)],
          ['Lock Poll Interval', milliseconds(lock?.pollMs)],
        ]} />
      </section>
    </div>

    <section className="redis-panel redis-section redis-architecture" aria-labelledby="redis-architecture">
      <h2 id="redis-architecture"><Workflow size={19} />Архитектура Redis</h2>
      <h3>Чтение данных — Cache Aside</h3>
      <div className="redis-flow">
        <FlowNode title="React" subtitle="Запрос данных" /><FlowArrow />
        <FlowNode title=".NET API" subtitle="Cache Aside · Distributed Lock" /><FlowArrow />
        <div className="redis-flow-targets"><FlowNode title="Redis" subtitle="Generation Tokens · Lua" accent />
          <FlowNode title="PostgreSQL" subtitle="Чтение при промахе" /></div>
      </div>
      <h3>Изменение данных — Event-Driven Cache Invalidation</h3>
      <div className="redis-flow">
        <FlowNode title="PostgreSQL Outbox" subtitle="Transactional Outbox" /><FlowArrow />
        <FlowNode title="RabbitMQ" subtitle="Доставка события" /><FlowArrow />
        <FlowNode title="Worker" subtitle="Обновление поколений" /><FlowArrow />
        <FlowNode title="Redis" subtitle="Cache Invalidation" accent />
      </div>
    </section>
  </div>;
}

function Kpi({ label, value, detail, icon, accent = false }: {
  label: string; value: string; detail: string; icon: React.ReactNode; accent?: boolean;
}) {
  return <article className={`redis-panel redis-kpi${accent ? ' redis-kpi-accent' : ''}`}>
    <div><span>{label}</span>{icon}</div><strong>{value}</strong><small>{detail}</small>
  </article>;
}

function MetricRow({ label, metrics, total }: { label: string; metrics?: RedisMetrics; total: boolean }) {
  const cells = [count(metrics?.hits), count(metrics?.misses), ratio(metrics?.hitRatio), count(metrics?.bypasses),
    count(metrics?.postgreSqlLoads), count(metrics?.writes), count(metrics?.errors),
    count(metrics?.averageRedisReadMs), count(metrics?.averagePostgreSqlLoadMs)];
  return <tr className={total ? 'redis-total-row' : undefined}><th scope="row">{label}</th>
    {cells.map((value, index) => <td key={index}>{value}</td>)}</tr>;
}

function Facts({ rows }: { rows: [string, string][] }) {
  return <dl className="redis-facts">{rows.map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}</dl>;
}

function FlowNode({ title, subtitle, accent }: { title: string; subtitle: string; accent?: boolean }) {
  return <div className={`redis-flow-node${accent ? ' redis-flow-accent' : ''}`}><strong>{title}</strong><span>{subtitle}</span></div>;
}

function FlowArrow() {
  return <span className="redis-flow-arrow" aria-hidden="true"><ArrowRight size={17} /><ArrowDown size={17} /></span>;
}

type Series = { name: string; color: string; read: (point: Sample) => number | null };

function Chart({ title, history, series, format, fixedMax }: {
  title: string; history: Sample[]; series: Series[]; format: (value: number) => string; fixedMax?: number;
}) {
  const values = series.flatMap(line => history.map(line.read).filter(value => value != null));
  const max = fixedMax ?? (Math.max(0, ...values) || 1);
  const first = history[0]?.at ?? 0;
  const last = history.at(-1)?.at ?? first;
  const x = (at: number) => first === last ? 258 : 78 + (at - first) / (last - first) * 360;
  const y = (value: number) => 126 - value / max * 108;
  return <article className="redis-panel redis-chart">
    <h3>{title}</h3>
    <div className="redis-legend">{series.map(line => <span key={line.name}><svg width="8" height="8" aria-hidden="true"><circle cx="4" cy="4" r="4" fill={line.color} /></svg>{line.name}</span>)}</div>
    {values.length === 0 ? <div className="redis-chart-empty"><Activity size={21} /><span>Пока нет данных для графика</span></div>
      : <svg viewBox="0 0 460 154" role="img" aria-label={`График: ${title}`}>
        {[1, .5, 0].map(tick => <g key={tick}><line x1="78" x2="438" y1={y(max * tick)} y2={y(max * tick)} stroke="#e4ebe6" />
          <text x="70" y={y(max * tick) + 4} textAnchor="end">{format(max * tick)}</text></g>)}
        {series.map(line => {
          let previous = false;
          const path = history.map(point => {
            const value = line.read(point);
            if (value == null) { previous = false; return ''; }
            const command = previous ? 'L' : 'M';
            previous = true;
            return `${command}${x(point.at)},${y(value)}`;
          }).join(' ');
          return <g key={line.name}><path d={path} fill="none" stroke={line.color} strokeWidth="2" strokeLinejoin="round" />
            {history.map(point => {
              const value = line.read(point);
              return value == null ? null : <circle key={point.at} cx={x(point.at)} cy={y(value)} r="2.6" fill={line.color}>
                <title>{`${time.format(point.at)} · ${line.name}: ${format(value)}`}</title>
              </circle>;
            })}</g>;
        })}
        <text x={x(first)} y="148" textAnchor={first === last ? 'middle' : 'start'}>{time.format(first)}</text>
        {first !== last && <text x={x(last)} y="148" textAnchor="end">{time.format(last)}</text>}
      </svg>}
  </article>;
}
