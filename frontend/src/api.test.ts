import { afterEach, describe, expect, it, vi } from 'vitest';
import { api } from './api';

afterEach(() => vi.unstubAllGlobals());
describe('API boundary', () => {
  it('returns server state and preserves idempotency headers', async () => {
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify({ status: 'Pending' })));
    vi.stubGlobal('fetch', fetch);
    expect(await api('/orders', { method: 'POST', headers: { 'Idempotency-Key': 'test-key' }, body: '{}' })).toEqual({ status: 'Pending' });
    expect(fetch).toHaveBeenCalledWith('/api/orders', expect.objectContaining({ headers: expect.objectContaining({ 'Idempotency-Key': 'test-key' }) }));
  });
  it('surfaces server validation without pretending the order succeeded', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ errors: { quantity: ['Количество должно быть от 1 до 10.'] } }), { status: 400 })));
    await expect(api('/orders')).rejects.toThrow('Количество должно быть от 1 до 10.');
  });
  it('explains the shared public rate limit', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('', { status: 429 })));
    await expect(api('/orders')).rejects.toThrow('Подождите минуту');
  });
  it('handles a non-JSON gateway failure', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('<html>Bad Gateway</html>', { status: 502 })));
    await expect(api('/orders')).rejects.toThrow('Ошибка запроса (502)');
  });
  it('preserves cancellation while adding a request timeout', async () => {
    const controller = new AbortController(); controller.abort();
    const fetch = vi.fn().mockImplementation((_url: string, init: RequestInit) => { expect(init.signal?.aborted).toBe(true); return Promise.reject(new DOMException('Aborted', 'AbortError')); });
    vi.stubGlobal('fetch', fetch);
    await expect(api('/orders', { signal: controller.signal })).rejects.toThrow('Запрос отменён.');
  });
  it('translates native network and timeout errors', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')));
    await expect(api('/orders')).rejects.toThrow('Не удалось подключиться к серверу.');
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new DOMException('Timed out', 'TimeoutError')));
    await expect(api('/orders')).rejects.toThrow('Сервер не ответил вовремя.');
  });
  it('does not expose English gateway problem details', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ detail: 'Service unavailable' }), { status: 503 })));
    await expect(api('/orders')).rejects.toThrow('Ошибка запроса (503)');
  });
  it('localizes an invalid success response', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('invalid json')));
    await expect(api('/orders')).rejects.toThrow('Сервер вернул некорректный ответ.');
  });
});
