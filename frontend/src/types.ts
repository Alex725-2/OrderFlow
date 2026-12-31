export type Status = 'Pending' | 'InventoryReserved' | 'Completed' | 'Failed';
export type Scenario = 'Normal' | 'TransientFailure' | 'TerminalFailure' | 'RetryExhausted';
export type PaymentRoute = 'DotNet' | 'Go';
export interface Product { id: string; name: string; category: string; price: number; symbol: string }
export interface OrderEvent { id: number; type: string; description: string; timestamp: string }
export interface Order { id: string; customerName: string; productId: string; productName: string; quantity: number; unitPrice: number; total: number; status: Status; scenario: Scenario; createdAt: string; paymentAttempts: number; failureReason: string | null; events: OrderEvent[]; paymentRoute?: PaymentRoute }
export interface OrderPage { items: Order[]; total: number; page: number; pageSize: number }
export interface Dashboard { total: number; processing: number; completed: number; failed: number; revenue: number }
import { locale, scenarioLabels, statusLabels } from './locales/ru';
export const money = (value: number) => new Intl.NumberFormat(locale, { style: 'currency', currency: 'USD' }).format(value);
export const statusLabel = (status: Status) => statusLabels[status];
export const scenarioLabel: Record<Scenario, string> = scenarioLabels;
