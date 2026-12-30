import { api, ApiError } from './api';
import type { Order, PaymentRoute } from './types';

export const paymentRouteLabel = (route?: PaymentRoute) => route === 'Go' ? 'Go Payment Service' : '.NET Payment';

export interface PaymentHistoryEvent {
  version: number;
  kind: string;
  attempts: number;
  reason: string;
  outcome: string;
  occurredAt: string | null;
}

export interface PaymentRead {
  route: {
    orderId: string;
    paymentId: string;
    state: string;
    deadlineAtUtc: string;
    cancellationReason: string | null;
  };
  availability: 'available' | 'pending' | 'unavailable' | 'not_started';
  payment?: {
    state: string;
    attempts: number;
    reason: string;
    updatedAt: string | null;
    compensation: string;
    history: PaymentHistoryEvent[];
  };
}

export async function readPayment(id: string, signal: AbortSignal): Promise<PaymentRead> {
  try {
    return await api<PaymentRead>(`/payments/demo-orders/${id}/payment`, { signal });
  } catch (error) {
    if (error instanceof ApiError && error.status === 503) {
      const body = error.body as Partial<PaymentRead> | null;
      if (body?.availability === 'unavailable' && body.route?.orderId === id) {
        return { availability: 'unavailable', route: body.route };
      }
    }
    throw error;
  }
}

export async function createDemoOrder(route: PaymentRoute, body: string, key: string) {
  const options = { method: 'POST', headers: { 'Idempotency-Key': key }, body };
  if (route === 'Go') {
    const receipt = await api<{ orderId: string }>('/payments/demo-orders', options);
    return { id: receipt.orderId };
  }
  const order = await api<Order>('/orders', options);
  return { id: order.id, order };
}

export const orderIdPattern = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
