import { describe, expect, it } from 'vitest';
import { dateTime, eventLabel, eventLabels, locale, ru, scenarioLabels, statusLabels, time } from './ru';
import { money, scenarioLabel, statusLabel } from '../types';

describe('Russian user interface', () => {
  it('provides Russian navigation, actions, form labels and explanations', () => {
    expect(ru.overview).toBe('Обзор');
    expect(ru.createOrder).toBe('Создать заказ');
    expect(ru.customerName).toBe('Имя покупателя');
    expect(ru.timeline).toBe('История событий');
    expect(ru.outboxDescription).toContain('Outbox');
    expect(ru.deliverText).toContain('MassTransit');
    expect(ru.deliverText).toContain('RabbitMQ');
    expect(ru.acceptText).toContain('PostgreSQL');
  });
  it('maps every technical status and scenario without changing identifiers', () => {
    expect(statusLabels).toEqual({ Pending: 'В очереди', InventoryReserved: 'В обработке', Completed: 'Завершён', Failed: 'С ошибкой' });
    expect(Object.keys(scenarioLabels)).toEqual(['Normal', 'TransientFailure', 'TerminalFailure', 'RetryExhausted']);
    expect(statusLabel('InventoryReserved')).toBe('В обработке');
    expect(scenarioLabel.TransientFailure).toBe('Временный сбой');
    for (const label of Object.values(scenarioLabels)) expect(label).toMatch(/[А-Яа-яЁё]/);
  });
  it('localizes all timeline event titles and handles unknown events', () => {
    expect(Object.keys(eventLabels)).toEqual([
      'OrderCreated', 'InventoryReserved', 'PaymentRetried', 'PaymentSucceeded', 'OrderCompleted', 'InventoryReleased', 'OrderFailed',
      'GoPaymentAttemptFailed', 'GoPaymentRequested', 'PaymentCancellationRequested', 'PaymentSucceededAfterCancellation', 'PaymentCompensationResolved',
    ]);
    for (const type of Object.keys(eventLabels)) expect(eventLabel(type)).toMatch(/[А-Яа-яЁё]/);
    expect(eventLabel('OrderCreated')).toBe('Заказ создан');
    expect(eventLabel('UnknownTechnicalEvent')).toBe('Событие обработки заказа');
  });
  it('uses Russian number formatting while retaining USD', () => {
    expect(locale).toBe('ru-RU');
    const parts = new Intl.NumberFormat(locale, { style: 'currency', currency: 'USD' }).formatToParts(1234.5);
    expect(money(1234.5)).toBe(parts.map(p => p.value).join(''));
    expect(parts.find(p => p.type === 'decimal')?.value).toBe(',');
    expect(parts.find(p => p.type === 'currency')?.value).toMatch(/\$|USD/);
  });
  it('uses Russian date order and 24-hour time independently of browser locale', () => {
    const value = new Date(2026, 10, 14, 18, 5, 9).toISOString();
    expect(time(value)).toBe('18:05:09');
    expect(dateTime(value)).toContain('14.11.2026');
    expect(dateTime(value)).toContain('18:05:09');
    expect(ru.showing(1, 10, 23)).toBe('Показаны 1–10 из 23');
  });
});
