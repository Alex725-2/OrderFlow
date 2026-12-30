import { renderToStaticMarkup } from 'react-dom/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { PaymentDetails } from './Payments';
import { createDemoOrder, readPayment } from './paymentApi';
import type { PaymentRead } from './paymentApi';
import type { Order } from './types';

const id = '11111111-2222-4333-8444-555555555555';
const createdAt = '2026-12-30T12:00:00Z';
const order: Order = {
  id, createdAt, customerName: 'Демо', paymentRoute: 'Go', productId: 'headphones', productName: 'Наушники',
  quantity: 1, unitPrice: 40, total: 40, status: 'Failed', scenario: 'Normal', paymentAttempts: 1, failureReason: null,
  events: [{ id: 1, type: 'PaymentSucceededAfterCancellation', description: 'Поздний результат', timestamp: createdAt }],
};

const route: PaymentRead['route'] = {
  orderId: id, paymentId: '22222222-2222-4333-8444-555555555555',
  state: 'Compensated', deadlineAtUtc: '2026-12-30T12:00:30Z', cancellationReason: 'order_cancelled',
};

afterEach(() => vi.unstubAllGlobals());

describe('Payments', () => {
  it('creates .NET and Go orders through their own APIs and keeps the supplied request key', async () => {
    const fetch = vi.fn()
      .mockResolvedValueOnce(Response.json({ id }))
      .mockResolvedValueOnce(Response.json({ orderId: id }));
    vi.stubGlobal('fetch', fetch);
    await expect(createDemoOrder('DotNet', '{}', 'dotnet-key')).resolves.toMatchObject({ id });
    await expect(createDemoOrder('Go', '{}', 'go-key')).resolves.toEqual({ id });
    expect(fetch).toHaveBeenNthCalledWith(1, '/api/orders', expect.objectContaining({
      method: 'POST', headers: expect.objectContaining({ 'Idempotency-Key': 'dotnet-key' }),
    }));
    expect(fetch).toHaveBeenNthCalledWith(2, '/api/payments/demo-orders', expect.objectContaining({
      method: 'POST', headers: expect.objectContaining({ 'Idempotency-Key': 'go-key' }),
    }));
  });

  it('retains the Saga when Go is unavailable and distinguishes a generic gateway failure', async () => {
    vi.stubGlobal('fetch', vi.fn()
      .mockResolvedValueOnce(Response.json({ route, availability: 'unavailable' }, { status: 503 }))
      .mockResolvedValueOnce(new Response('unavailable', { status: 503 })));
    const signal = new AbortController().signal;
    await expect(readPayment(id, signal)).resolves.toEqual({ route, availability: 'unavailable' });
    await expect(readPayment(id, signal)).rejects.toMatchObject({ status: 503 });
    expect(renderToStaticMarkup(<PaymentDetails order={order} info={{ route, availability: 'unavailable' }}/>))
      .toContain('Go Payment Service временно недоступен');
  });

  it('renders actual retry, late result and compensation events with timestamps', () => {
    const html = renderToStaticMarkup(<PaymentDetails order={order} info={{ route, availability: 'available', payment: {
      state: 'Reversed', attempts: 2, reason: 'order_cancelled', updatedAt: '2026-12-30T12:00:02Z', compensation: 'Reversed',
      history: [
        { version: 1, kind: 'attempt_failed', attempts: 1, reason: 'simulated_unavailable', outcome: '', occurredAt: createdAt },
        { version: 2, kind: 'compensation_resolved', attempts: 2, reason: 'order_cancelled', outcome: 'Reversed', occurredAt: '2026-12-30T12:00:02Z' },
      ],
    } }}/>);
    for (const text of [id, 'CorrelationId', 'Временная ошибка', 'Попытка №1', 'Получен поздний успех оплаты',
      'Возвращён', 'Возврат после списания', '2 с с момента создания заказа']) {
      expect(html).toContain(text);
    }
  });

  it('shows a Go Saga that failed before payment was requested', () => {
    const html = renderToStaticMarkup(<PaymentDetails order={order} info={{ route: { ...route, state: 'Failed' }, availability: 'not_started' }}/>);
    expect(html).toContain('Платёж не запускался');
  });

  it('shows the .NET order journal on the default route without inventing a Go Saga', () => {
    const html = renderToStaticMarkup(<PaymentDetails order={{ ...order, paymentRoute: undefined, events: [] }}/>);
    expect(html).toContain('.NET Payment');
    expect(html).toContain('Используется обработчик .NET');
    expect(html).not.toContain('Идентификатор платежа');
  });
});
