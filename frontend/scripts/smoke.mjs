import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const base = new URL(process.argv[2] ?? 'http://127.0.0.1:5080');
assert(base.protocol === 'http:' && ['127.0.0.1', '[::1]'].includes(base.hostname)
  && base.pathname === '/' && !base.username && !base.password && !base.search && !base.hash,
  'Укажите HTTP-адрес локального стенда в корне на 127.0.0.1 или [::1].');
assert.equal(typeof WebSocket, 'function', 'Требуется Node.js 22 или новее.');

const browser = process.env.ORDERFLOW_BROWSER || [
  process.env['ProgramFiles(x86)'] && join(process.env['ProgramFiles(x86)'], 'Microsoft/Edge/Application/msedge.exe'),
  process.env.ProgramFiles && join(process.env.ProgramFiles, 'Google/Chrome/Application/chrome.exe'),
  process.env['ProgramFiles(x86)'] && join(process.env['ProgramFiles(x86)'], 'Google/Chrome/Application/chrome.exe'),
  '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser',
].find(candidate => candidate && existsSync(candidate));
assert(browser, 'Укажите путь к установленному Chromium, Chrome или Edge в ORDERFLOW_BROWSER.');

async function getApi(path) {
  let response;
  try {
    response = await fetch(new URL(path, base), { redirect: 'error', signal: AbortSignal.timeout(5000) });
  } catch (error) {
    throw new Error(`Локальный API недоступен по адресу ${base.origin}${path}.`, { cause: error });
  }
  assert(response.ok, `${path}: HTTP ${response.status}`);
  return response.json();
}

const capabilities = await getApi('/api/payments/capabilities');
assert.equal(capabilities.goEnabled, true, 'Для smoke включите Go-маршрут на локальном стенде.');

async function waitFor(label, check, timeoutMs = 20_000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const result = await check();
    if (result) return result;
    await delay(250);
  }
  throw new Error(`Истекло время проверки «${label}».`);
}

class Cdp {
  constructor(socket, origin) {
    this.socket = socket;
    this.origin = origin;
    this.id = 0;
    this.pending = new Map();
    socket.addEventListener('message', event => {
      const message = JSON.parse(event.data);
      if (message.method === 'Fetch.requestPaused') {
        const { request, requestId } = message.params;
        const permitted = new URL(request.url).origin === this.origin;
        void this.send(permitted ? 'Fetch.continueRequest' : 'Fetch.failRequest',
          permitted ? { requestId } : { requestId, errorReason: 'BlockedByClient' }).catch(() => this.socket.close());
        return;
      }
      const pending = this.pending.get(message.id);
      if (pending) {
        clearTimeout(pending.timer);
        this.pending.delete(message.id);
        if (message.error) pending.reject(new Error(message.error.message));
        else pending.resolve(message.result);
      }
    });
  }

  send(method, params = {}) {
    const id = ++this.id;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`CDP не ответил на ${method}`));
      }, 5000);
      this.pending.set(id, { resolve, reject, timer });
      this.socket.send(JSON.stringify({ id, method, params }));
    });
  }

  async evaluate(expression) {
    const reply = await this.send('Runtime.evaluate', { expression, returnByValue: true });
    if (reply.exceptionDetails) throw new Error(reply.exceptionDetails.exception?.description ?? reply.exceptionDetails.text);
    return reply.result.value;
  }

  async navigate(path) {
    const url = new URL(path, this.origin);
    assert.equal(url.origin, this.origin);
    const reply = await this.send('Page.navigate', { url: url.href });
    assert(!reply.errorText, `Переход на ${path}: ${reply.errorText}`);
    await waitFor(path, async () => {
      try {
        return await this.evaluate(`location.pathname === ${JSON.stringify(url.pathname)}
          && location.search === ${JSON.stringify(url.search)} && !!document.querySelector('main h1')`);
      } catch (error) {
        if (!/context.*(destroyed|find)|find.*context/i.test(error.message)) throw error;
        return false;
      }
    });
  }
}

const profile = mkdtempSync(join(tmpdir(), 'orderflow-browser-smoke-'));
const child = spawn(browser, [
  '--headless=new', '--disable-gpu', '--no-first-run', '--disable-background-networking',
  '--disable-sync', '--disable-component-update', '--remote-debugging-address=127.0.0.1',
  '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank',
], { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] });
let launchError;
child.on('error', error => { launchError = error; });
let browserStderr = '';
child.stderr.setEncoding('utf8');
child.stderr.on('data', chunk => { browserStderr = (browserStderr + chunk).slice(-4096); });
let client;

async function connect() {
  const portFile = join(profile, 'DevToolsActivePort');
  let port;
  try {
    port = await waitFor('запуск локального DevTools браузера', () => {
      if (launchError) throw launchError;
      if (child.exitCode !== null || child.signalCode !== null)
        throw new Error(`Браузер завершился: ${child.exitCode ?? child.signalCode}.`);
      return existsSync(portFile) && Number.parseInt(readFileSync(portFile, 'utf8'), 10);
    });
  } catch (error) {
    throw new Error(`Не удалось запустить DevTools (${browser}): ${error.message}\n${browserStderr.trim()}`, { cause: error });
  }
  const response = await fetch(`http://127.0.0.1:${port}/json/list`, { redirect: 'error', signal: AbortSignal.timeout(5000) });
  const target = (await response.json()).find(page => page.type === 'page' && page.url === 'about:blank');
  assert(target, 'DevTools не вернул пустую вкладку.');
  const url = new URL(target.webSocketDebuggerUrl);
  assert(url.protocol === 'ws:' && url.hostname === '127.0.0.1' && Number(url.port) === port);
  const ws = new WebSocket(url);
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => { ws.close(); reject(new Error('Таймаут подключения к DevTools.')); }, 5000);
    ws.addEventListener('open', () => { clearTimeout(timer); resolve(); }, { once: true });
    ws.addEventListener('error', () => { clearTimeout(timer); reject(new Error('Подключение к DevTools недоступно.')); }, { once: true });
  });
  client = new Cdp(ws, base.origin);
  await client.send('Fetch.enable', { patterns: [{ urlPattern: '*' }] });
}

const routeSelector = ".modal select:has(option[value='Go'])";
async function createOrder(route) {
  await client.navigate('/');
  await client.evaluate("document.querySelector('.page-heading button.primary').click()");
  const selector = JSON.stringify(routeSelector);
  const selected = await waitFor('маршрут по умолчанию', () => client.evaluate(`document.querySelector(${selector})?.value`));
  assert.equal(selected, 'DotNet');
  if (route === 'Go') {
    await waitFor('доступность Go в форме', () => client.evaluate(`document.querySelector(${selector})?.options[1].disabled === false`));
    await client.evaluate(`(() => {
      const select = document.querySelector(${selector});
      select.value = 'Go';
      select.dispatchEvent(new Event('change', { bubbles: true }));
      document.querySelector('.modal input[value="TransientFailure"]').click();
    })()`);
  }
  await waitFor('загрузка каталога', () => client.evaluate("document.querySelector('.modal button.full')?.disabled === false"));
  await client.evaluate("document.querySelector('.modal button.full').click()");
  if (route === 'DotNet') {
    await waitFor('карточка заказа .NET', () => client.evaluate("!!document.querySelector('.detail-panel .timeline')"));
    await client.evaluate("document.querySelector('.detail-panel .secondary').click()");
  }
  const id = await waitFor(`переход к платежу ${route}`, () => client.evaluate(
    "location.pathname === '/payments' && new URLSearchParams(location.search).get('orderId')"));
  await waitFor(`итог заказа ${route}`, async () => {
    const order = await getApi(`/api/orders/${encodeURIComponent(id)}`);
    assert.equal(order.paymentRoute, route);
    assert.notEqual(order.status, 'Failed', `Заказ ${route} неожиданно завершился ошибкой.`);
    return order.status === 'Completed';
  }, 50_000);
  const service = route === 'Go' ? 'Go Payment Service' : '.NET Payment';
  await waitFor(`история ${route} в Payments`, () => client.evaluate(`(() => {
    const panel = document.querySelector('.payment-histories');
    const name = document.querySelector('.payment-panel h2');
    return name?.textContent === ${JSON.stringify(service)} && panel?.innerText.includes('Оплата выполнена')
      ${route === 'Go' ? "&& panel.innerText.includes('Временная ошибка')" : ''};
  })()`));
  process.stdout.write(`Проверен маршрут ${service}, заказ ${id}\n`);
  return id;
}

async function checkPages(goOrderId) {
  await client.send('Emulation.setDeviceMetricsOverride', { width: 375, height: 812, deviceScaleFactor: 1, mobile: false });
  for (const [path, heading] of [
    [`/payments?orderId=${encodeURIComponent(goOrderId)}`, 'Payments'],
    ['/architecture', 'Проследите путь сообщения.'],
    ['/diagnostics', 'Diagnostics'],
    ['/comparison', '.NET vs Go'],
  ]) {
    await client.navigate(path);
    assert.equal(await client.evaluate("document.querySelector('main h1').textContent.trim()"), heading);
    if (heading === 'Payments') {
      await waitFor('загрузка платежа на мобильном экране', () => client.evaluate("!!document.querySelector('.payment-histories')"));
    }
    if (heading === 'Diagnostics') {
      await waitFor('статусы в Diagnostics', () => client.evaluate("document.querySelector('main')?.innerText.includes('Go Payment Service')"));
      const status = await getApi('/api/diagnostics');
      assert.equal(status.api.live, true);
      assert.equal(status.worker.ready, true);
      assert.equal(status.go.ready, true);
      assert.equal(status.postgres, true);
      assert.equal(status.rabbitMq, true);
    }
    assert(await client.evaluate('document.documentElement.scrollWidth <= window.innerWidth'), `Горизонтальный скролл страницы ${path} при 375 px.`);
  }
  process.stdout.write('Проверены прямые ссылки и ширина 375 px для Payments, Architecture, Diagnostics и .NET vs Go.\n');
}

try {
  await connect();
  await createOrder('DotNet');
  const goOrderId = await createOrder('Go');
  await checkPages(goOrderId);
} finally {
  if (client) {
    await client.send('Browser.close').catch(() => {});
    client.socket.close();
  }
  if (child.exitCode === null && child.signalCode === null) child.kill();
  try { rmSync(profile, { recursive: true, maxRetries: 5, retryDelay: 200 }); }
  catch { process.stderr.write('Профиль smoke остался в системной временной папке.\n'); }
}
