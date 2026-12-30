import { useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { Check, LoaderCircle, RefreshCw, X } from 'lucide-react';
import { api, ApiError } from './api';
import { dateTime, eventLabel, ru, statusLabels } from './locales/ru';
import { orderIdPattern, paymentRouteLabel, readPayment } from './paymentApi';
import type { PaymentRead } from './paymentApi';
import type { Order } from './types';
import './payments.css';

const sagaStates: Record<string, string> = {
  PendingInventory: 'Ожидает резервирования',
  AwaitingPayment: 'Ожидает оплату',
  Compensating: 'Выполняет компенсацию',
  Completed: 'Завершена',
  Failed: 'Завершена с ошибкой',
  Compensated: 'Компенсация подтверждена',
};

const paymentStates: Record<string, string> = {
  Pending: 'Ожидает попытку',
  RetryScheduled: 'Назначена повторная попытка',
  Succeeded: 'Выполнен',
  Declined: 'Отклонён',
  RetryExhausted: 'Попытки исчерпаны',
  Voided: 'Отменён до списания',
  Reversed: 'Возвращён',
};

const outcomes: Record<string, string> = {
  Voided: 'Отмена до списания',
  Reversed: 'Возврат после списания',
  AlreadyTerminal: 'Платёж уже завершился без списания',
};

const reasons: Record<string, string> = {
  simulated_unavailable: 'Временная недоступность шлюза',
  payment_declined: 'Окончательный отказ шлюза',
  retry_exhausted: 'Попытки исчерпаны',
  deadline_exceeded: 'Истёк срок обработки',
  order_cancelled: 'Заказ отменён',
};

const paymentEvents: Record<string, string> = {
  attempt_failed: 'Временная ошибка. Назначен повтор',
  succeeded: 'Оплата выполнена',
  failed: 'Обработка платежа завершена с ошибкой',
  compensation_resolved: 'Компенсация обработана',
};

function eventSource(type: string, go: boolean) {
  if (type === 'OrderCreated') return 'ASP.NET Core API';
  if (type === 'GoPaymentRequested') return '.NET Worker → Go Payment Service (Outbox)';
  if (type === 'PaymentCancellationRequested') return '.NET Saga → Go Payment Service';
  if (go && ['GoPaymentAttemptFailed', 'PaymentSucceeded', 'PaymentSucceededAfterCancellation', 'PaymentCompensationResolved'].includes(type)) {
    return 'Go Payment Service → .NET Worker';
  }
  return '.NET Worker';
}

function elapsed(from: string, to: string) {
  const seconds = (Date.parse(to) - Date.parse(from)) / 1000;
  return Number.isFinite(seconds) && seconds >= 0
    ? `${seconds.toLocaleString('ru-RU', { maximumFractionDigits: 3 })} с с момента создания заказа`
    : '';
}

function dotNetState(order: Order) {
  if (order.events.some(event => event.type === 'PaymentSucceeded')) return 'Выполнен';
  if (order.status === 'Failed' && order.paymentAttempts > 0) return 'Завершён с ошибкой';
  if (order.status === 'Failed') return 'Заказ завершён до оплаты';
  return 'Результат ожидается';
}

export function PaymentDetails({ order, info, paymentError }: { order: Order; info?: PaymentRead; paymentError?: string }) {
  const go = order.paymentRoute === 'Go';
  const payment = info?.payment;
  const saga = info?.route;
  const paymentState = payment ? paymentStates[payment.state] ?? payment.state
    : info?.availability === 'not_started' ? 'Платёж не запускался'
    : info?.availability === 'pending' ? 'Платёж ещё регистрируется'
    : info?.availability === 'unavailable' || paymentError ? 'Временно недоступен'
    : 'Загружается…';
  return <section className="payment-panel">
    <h2>{paymentRouteLabel(order.paymentRoute)}</h2>
    <dl className="payment-facts">
      <div><dt>Идентификатор заказа</dt><dd>{order.id}</dd></div>
      <div><dt>{go ? 'CorrelationId' : ru.correlationId}</dt><dd>{order.id}</dd></div>
      <div><dt>Состояние заказа</dt><dd>{statusLabels[order.status]}</dd></div>
      <div><dt>Состояние Saga</dt><dd>{go ? saga ? sagaStates[saga.state] ?? saga.state : paymentError ? 'Временно недоступна' : 'Загружается…' : 'Используется обработчик .NET'}</dd></div>
      <div><dt>Состояние платежа</dt><dd>{go ? paymentState : dotNetState(order)}</dd></div>
      <div><dt>Попытки оплаты</dt><dd>{(go ? payment?.attempts : order.paymentAttempts) ?? '—'}</dd></div>
      {saga && <><div><dt>Идентификатор платежа</dt><dd>{saga.paymentId}</dd></div>
        <div><dt>Крайний срок Saga</dt><dd>{dateTime(saga.deadlineAtUtc)}</dd></div></>}
      {payment?.updatedAt && <div><dt>Последняя операция платежа</dt><dd>{dateTime(payment.updatedAt)}</dd></div>}
      {payment?.compensation && <div><dt>Компенсация</dt><dd>{outcomes[payment.compensation] ?? payment.compensation}</dd></div>}
    </dl>
    {paymentError && <p className="failure-note" role="status">{paymentError}</p>}
    {info?.availability === 'unavailable' && <p className="failure-note" role="status">Go Payment Service временно недоступен. Состояние Saga и сохранённая история заказа доступны.</p>}
    {(order.failureReason || payment?.reason || saga?.cancellationReason) && <p className="failure-note">
      {order.failureReason || reasons[payment?.reason || saga?.cancellationReason || ''] || payment?.reason || saga?.cancellationReason}
    </p>}
    <div className="payment-histories">
      <div>
        <h3>История заказа и взаимодействий</h3>
        <p className="timeline-help">События, сохранённые в журнале заказа. Для обмена между сервисами используется RabbitMQ.</p>
        <ol className="timeline">{order.events.map(event => <li key={event.id}>
          <span className={`timeline-dot ${event.type === 'OrderFailed' ? 'danger' : ''}`}>{event.type === 'OrderFailed' ? <X size={12}/> : <Check size={12}/>}</span>
          <div><strong>{eventLabel(event.type)}</strong>
            <p>{eventSource(event.type, go)} · {dateTime(event.timestamp)}</p>
            <p>{event.description}</p>
            <p>{elapsed(order.createdAt, event.timestamp)}</p></div>
        </li>)}</ol>
        {!order.events.length && <p className="timeline-help">События заказа пока отсутствуют.</p>}
      </div>
      <div>
        <h3>История попыток и компенсаций</h3>
        {go ? <><p className="timeline-help">События Go Payment Service. Отсчёт идёт от создания заказа.</p>
          {payment?.history.length ? <ol className="timeline">{payment.history.map(event => <li key={event.version}>
            <span className={`timeline-dot ${event.kind === 'attempt_failed' || event.kind === 'failed' ? 'danger' : ''}`}>
              {event.kind === 'attempt_failed' || event.kind === 'failed' ? <X size={12}/> : <Check size={12}/>}
            </span>
            <div><strong>{paymentEvents[event.kind] ?? event.kind}</strong>
              <p>{event.kind === 'compensation_resolved' ? outcomes[event.outcome] ?? event.outcome : event.attempts > 0 ? `Попытка №${event.attempts}` : ''}</p>
              {event.reason && <p>{reasons[event.reason] ?? event.reason}</p>}
              {event.occurredAt && <p>{dateTime(event.occurredAt)} · {elapsed(order.createdAt, event.occurredAt)}</p>}
            </div>
          </li>)}</ol> : <p className="timeline-help">{paymentState}.</p>}
          <p className="timeline-help">Платёжная компенсация появляется здесь, когда Saga получает результат отмены. Пример можно воспроизвести на локальном стенде.</p>
        </> : <p className="timeline-help">.NET сохраняет итог и сводку повторов в журнале заказа. При неуспешной оплате снятие резерва отображается там же.</p>}
      </div>
    </div>
  </section>;
}

interface PaymentSnapshot {
  order: Order;
  info?: PaymentRead;
  paymentError?: string;
}

export default function Payments({ orderId, recent, selectOrder }: { orderId: string; recent: Order[]; selectOrder: (id: string) => void }) {
  const [query, setQuery] = useState(orderId);
  const [snapshot, setSnapshot] = useState<PaymentSnapshot>();
  const [error, setError] = useState('');
  const [validation, setValidation] = useState('');
  const [refresh, setRefresh] = useState(0);
  const selectionValid = orderIdPattern.test(orderId);

  useEffect(() => {
    if (!selectionValid) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    async function sync() {
      try {
        const order = await api<Order>(`/orders/${orderId}`, { signal: controller.signal });
        if (controller.signal.aborted) return;
        setError('');
        if (order.paymentRoute !== 'Go') {
          setSnapshot({ order });
          return;
        }
        setSnapshot(previous => previous?.order.id === order.id ? { ...previous, order } : { order });
        try {
          const info = await readPayment(orderId, controller.signal);
          if (!controller.signal.aborted) setSnapshot({ order, info });
        } catch (failure) {
          if (!controller.signal.aborted) setSnapshot({ order, paymentError: failure instanceof Error ? failure.message : ru.unreachable });
        }
      } catch (failure) {
        if (controller.signal.aborted) return;
        if (failure instanceof ApiError && failure.status === 404) {
          setSnapshot(undefined);
          setError('Заказ не найден. Проверьте идентификатор. История удаляется по окончании срока хранения.');
        } else {
          setError(failure instanceof Error ? failure.message : ru.unreachable);
        }
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(sync, 3000);
      }
    }
    setError('');
    void sync();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [orderId, refresh, selectionValid]);

  function submit(event: FormEvent) {
    event.preventDefault();
    const id = query.trim().toLowerCase();
    if (!orderIdPattern.test(id)) {
      setValidation('Введите полный идентификатор заказа в формате UUID.');
      return;
    }
    setValidation('');
    if (id === orderId) setRefresh(value => value + 1);
    else selectOrder(id);
  }

  const selected = snapshot?.order.id === orderId ? snapshot : undefined;
  return <div className="payments-page">
    <section className="payment-panel">
      <form className="payment-search" onSubmit={submit}>
        <label>Идентификатор заказа<input value={query} onChange={event => setQuery(event.target.value)} autoComplete="off" spellCheck={false} maxLength={70}/></label>
        <button className="secondary">Открыть историю</button>
      </form>
      {(validation || (orderId && !selectionValid)) && <p className="form-error" role="alert">{validation || 'Ссылка должна содержать полный идентификатор заказа.'}</p>}
      {recent.length > 0 && <div className="payment-recent"><span>Заказы из текущей ленты</span>{recent.map(order =>
        <button key={order.id} type="button" className="secondary" aria-pressed={order.id === orderId} onClick={() => selectOrder(order.id)}>
          OF-{order.id.slice(0, 8).toUpperCase()} · {paymentRouteLabel(order.paymentRoute)}
        </button>
      )}</div>}
    </section>
    {error && <div className="error-banner" role="alert">
      <span>{error}{selected && ' Ниже показаны последние полученные данные.'}</span>
      <button onClick={() => setRefresh(value => value + 1)}>{ru.retry}</button>
    </div>}
    {selected && <>
      <div className="payment-refresh"><span>История обновляется каждые 3 секунды</span><button className="icon-button" aria-label="Обновить историю платежа" onClick={() => setRefresh(value => value + 1)}><RefreshCw size={16}/></button></div>
      <PaymentDetails {...selected}/>
    </>}
    {selectionValid && !selected && !error && <div className="empty" role="status"><LoaderCircle className="spin"/><p>Загружаем историю заказа…</p></div>}
    {!orderId && <p className="payment-empty">Создайте демонстрационный заказ или выберите существующий, чтобы увидеть его платёжный маршрут.</p>}
  </div>;
}
