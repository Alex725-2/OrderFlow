import { ru } from './locales/ru';

export class ApiError extends Error {
  constructor(message: string, readonly status: number, readonly body: unknown) {
    super(message);
  }
}

export async function api<T>(path: string, options?: RequestInit): Promise<T> {
  const timeout = AbortSignal.timeout(12000);
  const signal = options?.signal ? AbortSignal.any([options.signal, timeout]) : timeout;
  let response: Response;
  try {
    response = await fetch(`/api${path}`, { ...options, signal, headers: { 'Content-Type': 'application/json', ...options?.headers } });
  } catch (error) {
    const name = error instanceof Error ? error.name : '';
    throw new Error(name === 'TimeoutError' ? ru.errors.timeout : name === 'AbortError' ? ru.errors.cancelled : ru.errors.network);
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => null) as { detail?: string; errors?: Record<string, string[]> } | null;
    const message = Object.values(problem?.errors ?? {}).flat().join(' ') || problem?.detail;
    throw new ApiError(response.status === 429 ? ru.errors.busy : message && /[А-Яа-яЁё]/.test(message) ? message : ru.errors.request(response.status), response.status, problem);
  }
  try { return await response.json() as T; }
  catch { throw new Error(ru.errors.invalidResponse); }
}
