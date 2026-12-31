import { ArrowDown, ArrowRight, ArrowUpRight, Database, GitBranch, Layers3, ShieldCheck } from 'lucide-react';
import './architecture.css';

const connections = [
  ['React', 'ASP.NET Core Web API', 'HTTP / JSON', 'Создание заказов, чтение состояния и истории'],
  ['ASP.NET Core Web API', 'Go Payment Service', 'Внутренний gRPC / Protobuf', 'Чтение состояния и журнала платежа'],
  ['API и .NET Worker', 'PostgreSQL · orderflow', 'SQL', 'Заказы, события, Saga, EF Inbox/Outbox'],
  ['API и .NET Worker', 'Redis', 'Redis', 'Кэш чтения и инвалидация после изменений заказа'],
  ['Go Payment Service', 'PostgreSQL · orderflow_payments', 'SQL', 'Платежи, попытки, события, Inbox и Outbox'],
];

const messageFlows = [
  ['API / .NET Worker', '.NET Worker', 'RabbitMQ · MassTransit', 'События заказа и прежний маршрут оплаты в .NET'],
  ['.NET Worker', 'Go Payment Service', 'RabbitMQ · MassTransit JSON', 'Команды запроса платежа и отмены'],
  ['Go Payment Service', '.NET Worker', 'RabbitMQ · MassTransit JSON', 'Ошибки попыток, итог платежа и подтверждение компенсации'],
];

const scenarios = [
  {
    title: 'Успешный заказ',
    steps: [
      ['ASP.NET Core Web API', 'Сохраняет заказ и Saga, публикует событие создания через Outbox.'],
      ['.NET Worker', 'Резервирует инвентарь, переводит Saga в AwaitingPayment и ставит команду оплаты в Outbox.'],
      ['Go Payment Service', 'Сохраняет успешный платёж и отправляет результат через RabbitMQ.'],
      ['.NET Worker', 'Проверяет результат и завершает заказ и Saga.'],
    ],
  },
  {
    title: 'Повторная попытка платежа',
    steps: [
      ['Go Payment Service', 'Фиксирует временную ошибку и время следующей попытки в PostgreSQL.'],
      ['.NET Worker', 'Получает событие ошибки попытки и дополняет историю заказа. Saga продолжает ожидать платёж.'],
      ['Go Payment Service', 'При наступлении сохранённого срока выполняет следующую попытку.'],
    ],
  },
  {
    title: 'Окончательный отказ',
    steps: [
      ['Go Payment Service', 'При окончательном отказе или исчерпании попыток фиксирует ошибку и публикует итог.'],
      ['.NET Worker', 'Проверяет версию и состояние Saga, освобождает резерв и завершает заказ с ошибкой.'],
      ['React', 'Показывает итог заказа и фактическую историю попыток.'],
    ],
  },
  {
    title: 'Отмена заказа',
    steps: [
      ['.NET Worker', 'Проверяет сохранённый дедлайн. При истечении переводит Saga в Compensating и публикует команду отмены.'],
      ['Go Payment Service', 'Фиксирует отмену и определяет результат по состоянию платежа.'],
      ['.NET Worker', 'После подтверждения освобождает резерв и завершает компенсацию.'],
    ],
  },
  {
    title: 'Поздний успех платежа',
    steps: [
      ['.NET Worker', 'Дедлайн истёк. Saga переходит к отмене под блокировкой строки.'],
      ['RabbitMQ', 'Доставляет результат уже успешного платежа после перехода Saga в Compensating.'],
      ['.NET Worker', 'Учитывает поздний результат и сохраняет фазу компенсации до подтверждения от Go.'],
    ],
  },
  {
    title: 'Компенсационная операция',
    steps: [
      ['Go Payment Service', 'Получает команду отмены. Имитирует возврат успешного платежа или аннулирует незавершённый платёж. Может подтвердить, что платёж уже завершился отказом.'],
      ['Go Payment Service', 'Сохраняет исход компенсации и отправляет его через Outbox.'],
      ['.NET Worker', 'Фиксирует подтверждение, переводит Saga в Compensated и освобождает резерв.'],
    ],
  },
];

const patterns = [
  { title: 'Saga', icon: GitBranch, text: '.NET Worker хранит состояние, дедлайн и связь с заказом. Подтверждение платежа и компенсация завершают разные бизнес-сценарии.' },
  { title: 'Inbox / Outbox', icon: Layers3, text: 'Inbox помогает распознать повторную доставку. Outbox сохраняет исходящее сообщение в транзакции с изменением состояния, чтобы публикацию можно было повторить.' },
  { title: 'Идемпотентность', icon: ShieldCheck, text: 'Стабильные идентификаторы платежей и сообщений, версии результатов и проверки состояний защищают от повторного бизнес-эффекта.' },
];

export default function Architecture({ orderId }: { orderId?: string }) {
  return <div className="service-architecture">
    <section className="service-architecture-panel" aria-labelledby="architecture-map-heading">
      <h2 id="architecture-map-heading"><Database size={19} aria-hidden="true"/>Карта взаимодействий</h2>
      <h3>Синхронно</h3>
      <ul className="architecture-connections">
        {connections.map(([from, to, protocol, purpose]) =>
          <li key={from + to}>
            <div className="architecture-connection-route">
              <strong>{from}</strong><ArrowRight size={15} aria-label="к"/><strong>{to}</strong>
            </div>
            <span className="architecture-protocol">{protocol}</span>
            <p>{purpose}</p>
          </li>)}
      </ul>
      <h3>Асинхронно через RabbitMQ</h3>
      <ul className="architecture-connections">
        {messageFlows.map(([from, to, protocol, purpose]) =>
          <li key={from + to}>
            <div className="architecture-connection-route">
              <strong>{from}</strong><ArrowRight size={15} aria-label="к"/><strong>{to}</strong>
            </div>
            <span className="architecture-protocol">{protocol}</span>
            <p>{purpose}</p>
          </li>)}
      </ul>
      <p className="architecture-ownership">.NET владеет данными заказа и Saga. Go владеет платежом, попытками и компенсацией в отдельной базе. Redis хранит временные копии данных заказа.</p>
    </section>

    <section className="service-architecture-panel" aria-labelledby="architecture-scenarios-heading">
      <h2 id="architecture-scenarios-heading"><GitBranch size={19} aria-hidden="true"/>Сценарии Go-маршрута</h2>
      <p>Пояснительные схемы показывают типовую последовательность действий сервисов. Фактические события и время операций доступны в Payments.</p>
      {orderId && <a className="architecture-payment-link" href={`/payments?orderId=${encodeURIComponent(orderId)}`}>
        Открыть историю выбранного заказа <ArrowUpRight size={15} aria-hidden="true"/>
      </a>}
      <div className="architecture-scenarios">
        {scenarios.map(({ title, steps }, index) => <details key={title} open={index === 0 || undefined}>
          <summary>{title}</summary>
          <ol className="architecture-steps">
            {steps.map(([service, action], step) => <li key={action}>
              {step > 0 && <ArrowDown size={16} aria-hidden="true"/>}
              <div><strong>{service}</strong><p>{action}</p></div>
            </li>)}
          </ol>
        </details>)}
      </div>
    </section>

    <section className="service-architecture-panel" aria-labelledby="architecture-patterns-heading">
      <h2 id="architecture-patterns-heading">Архитектурные паттерны</h2>
      <div className="architecture-patterns">
        {patterns.map(({ title, icon: Icon, text }) => <article key={title}>
          <Icon size={20} aria-hidden="true"/>
          <h3>{title}</h3>
          <p>{text}</p>
        </article>)}
      </div>
    </section>
  </div>;
}
