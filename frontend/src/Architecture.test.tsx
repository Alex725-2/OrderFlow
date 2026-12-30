import { renderToStaticMarkup } from 'react-dom/server';
import { describe, expect, it } from 'vitest';
import Architecture from './Architecture';

describe('архитектура сервисов', () => {
  it('показывает фактические границы и шесть раскрываемых пояснительных схем', () => {
    const markup = renderToStaticMarkup(<Architecture/>);
    for (const label of [
      'ASP.NET Core Web API', '.NET Worker', 'Go Payment Service', 'React', 'RabbitMQ',
      'gRPC / Protobuf', 'MassTransit JSON', 'orderflow_payments', 'Redis', 'Inbox / Outbox',
      'Успешный заказ', 'Повторная попытка платежа', 'Окончательный отказ', 'Отмена заказа',
      'Поздний успех платежа', 'Компенсационная операция', 'Пояснительные схемы',
    ]) expect(markup).toContain(label);
    expect(markup.match(/<details\b/g)).toHaveLength(6);
  });

  it('связывает схему с историей выбранного заказа', () => {
    const orderId = 'c652c9f8-15bd-40df-a16b-e84aeaa0e239';
    expect(renderToStaticMarkup(<Architecture orderId={orderId}/>))
      .toContain(`href="/payments?orderId=${orderId}"`);
    expect(renderToStaticMarkup(<Architecture/>)).not.toContain('href="/payments?orderId=');
  });
});
