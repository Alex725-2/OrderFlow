import { useEffect, useState } from 'react';
import { api } from './api';
import { dateTime } from './locales/ru';

interface Health { live: boolean | null; ready: boolean | null }
interface DiagnosticsData {
  checkedAt: string;
  api: Health;
  worker: Health;
  go: Health;
  postgres: boolean | null;
  rabbitMq: boolean | null;
  redis: boolean | null;
  orders: Record<string, number> | null;
  goCounters: Record<string, number> | null;
}

const availability = (value: boolean | null) =>
  value === null ? 'Нет данных' : value ? 'Доступен' : 'Недоступен';

const orderMetrics = {
  completed: 'Успешные Go-платежи', failed: 'Окончательные отказы Go Saga',
  compensated: 'Завершённые компенсации', temporaryFailures: 'Временные ошибки Go (запланированные повторы)',
  inbox: 'Записи .NET Inbox', outbox: 'Записи .NET Outbox',
};
const processMetrics = {
  acceptedCommands: 'Подтверждённые команды', rejectedCommands: 'Отклонённые команды',
  dispatchedOutbox: 'Отправки из Go Outbox', brokerInterruptions: 'Разрывы связи с RabbitMQ',
  processingSteps: 'Шаги обработки платежей',
};

function MetricList({ values, names }: {
  values: Record<string, number> | null; names: Record<string, string>;
}) {
  if (!values) return <p>Показатели недоступны.</p>;
  return <dl>{Object.entries(names).map(([field, label]) =>
    <div key={field}><dt>{label}</dt><dd>{values[field]?.toLocaleString('ru-RU') ?? 'Нет данных'}</dd></div>)}</dl>;
}

export default function Diagnostics() {
  const [snapshot, setSnapshot] = useState<DiagnosticsData | null>(null);
  const [error, setError] = useState('');
  const [revision, setRevision] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    async function refresh() {
      try {
        const data = await api<DiagnosticsData>('/diagnostics', { signal: controller.signal });
        if (controller.signal.aborted) return;
        setSnapshot(data);
        setError('');
      } catch {
        if (!controller.signal.aborted) setError('API диагностики недоступен. Повторяем проверку.');
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(refresh, 15000);
      }
    }
    void refresh();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [revision]);

  return <div className="architecture">
    <div className="section-top">
      <p role="status">{error || (snapshot ? `Последняя проверка · ${dateTime(snapshot.checkedAt)}` : 'Проверяем сервисы…')}</p>
      <button className="secondary" onClick={() => setRevision(value => value + 1)}>Обновить</button>
    </div>
    {snapshot && <>
      <section className="architecture-notes" aria-label="Сервисы">
        {([['.NET API', snapshot.api], ['.NET Worker', snapshot.worker], ['Go Payment Service', snapshot.go]] as const)
          .map(([label, state]) => <article key={label}>
            <h3>{label}</h3>
            <p>Health · {availability(state.live)}</p>
            <p>Readiness · {state.ready === true ? 'Готов' : state.ready === false ? 'Не готов' : 'Нет данных'}</p>
          </article>)}
      </section>
      <section className="architecture-notes" aria-label="Инфраструктура">
        {([['PostgreSQL', snapshot.postgres], ['RabbitMQ', snapshot.rabbitMq], ['Redis', snapshot.redis]] as const)
          .map(([label, state]) => <article key={label}><h3>{label}</h3><p>{availability(state)}</p></article>)}
      </section>
      <section className="architecture-notes" aria-label="Показатели">
        <article><h3>Сохранённые данные .NET</h3><p>Объём текущего окна хранения.</p><MetricList values={snapshot.orders} names={orderMetrics}/></article>
        <article><h3>Go Payment Service</h3><p>Счётчики с момента запуска процесса.</p><MetricList values={snapshot.goCounters} names={processMetrics}/></article>
        <article><h3>Демонстрация отказов</h3><p>В форме заказа выберите временный сбой, отказ или исчерпание попыток. Результат появится в Payments.</p></article>
      </section>
    </>}
  </div>;
}
