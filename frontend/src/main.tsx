import { useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Activity, ArrowRight, ArrowUpRight, Box, Check, CheckCircle2, ChevronLeft, ChevronRight, CreditCard, Database, GitBranch, Layers3, LayoutDashboard, LoaderCircle, Plus, Radio, RefreshCw, ShieldCheck, ShoppingBag, SlidersHorizontal, Workflow, X, XCircle, Zap } from 'lucide-react';
import { api } from './api';
import RedisDashboard from './RedisDashboard';
import Payments from './Payments';
import Architecture from './Architecture';
import Diagnostics from './Diagnostics';
import StackComparison from './StackComparison';
import { createDemoOrder, paymentRouteLabel } from './paymentApi';
import { money, scenarioLabel, statusLabel } from './types';
import type { Dashboard, Order, OrderPage, PaymentRoute, Product, Scenario, Status } from './types';
import { ru, time, dateTime, shortTime, eventLabel } from './locales/ru';
import './styles.css';


function Badge({ status }: { status: Status }) { return <span className={`badge ${status}`}><i />{statusLabel(status)}</span>; }
const paths = { orders: '/', architecture: '/architecture', redis: '/redis', payments: '/payments', diagnostics: '/diagnostics', comparison: '/comparison' } as const;
type Page = keyof typeof paths;

function readLocation() {
  const pathname = window.location.pathname.replace(/\/$/, '') || '/';
  const page = (Object.keys(paths) as Page[]).find(page => paths[page] === pathname) ?? 'orders';
  const orderId = new URLSearchParams(window.location.search).get('orderId')?.toLowerCase() ?? '';
  return { page, orderId };
}

function App() {
  const [location, setLocation] = useState(readLocation);
  const view = location.page;
  const redisView = view === 'redis';
  const diagnosticsView = view === 'diagnostics';
  const comparisonView = view === 'comparison';
  const pollOrders = !redisView && !diagnosticsView && !comparisonView;
  const title = view === 'orders' ? ru.ordersHeading : ru.architectureHeading;
  const subtitle = view === 'orders' ? ru.ordersSubtitle : ru.architectureSubtitle;
  const paymentView = { active: view === 'payments', orderId: location.orderId };
  const lastOrderId = useRef('');
  const [products, setProducts] = useState<Product[]>([]);
  const [data, setData] = useState<OrderPage>({ items: [], total: 0, page: 1, pageSize: 10 });
  const [stats, setStats] = useState<Dashboard | null>(null);
  const [selected, setSelected] = useState<Order | null>(null);
  const selectedId = useRef<string | null>(null);
  const [creating, setCreating] = useState(false);
  const [filter, setFilter] = useState('');
  const [page, setPage] = useState(1);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [lastSync, setLastSync] = useState<Date | null>(null);
  const [refresh, setRefresh] = useState(0);
  useEffect(() => {
    const syncRoute = () => setLocation(readLocation());
    window.addEventListener('popstate', syncRoute);
    return () => window.removeEventListener('popstate', syncRoute);
  }, []);

  function navigate(next: Page, orderId = '') {
    const linkedOrder = next === 'architecture' ? (location.orderId || lastOrderId.current) : orderId;
    const path = paths[next] + (linkedOrder ? `?orderId=${encodeURIComponent(linkedOrder)}` : '');
    if (path !== window.location.pathname + window.location.search) window.history.pushState(null, '', path);
    setLocation(readLocation());
  }

  useEffect(() => { selectedId.current = selected?.id ?? null; }, [selected?.id]);
  useEffect(() => {
    if (!pollOrders) return;
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout>;
    const controller = new AbortController();
    async function sync() {
      try {
        const [orders, dashboard, catalog] = await Promise.all([
          api<OrderPage>(`/orders?page=${page}&pageSize=10${filter ? `&status=${filter}` : ''}`, { signal: controller.signal }),
          api<Dashboard>('/dashboard', { signal: controller.signal }), api<Product[]>('/products', { signal: controller.signal })
        ]);
        if (cancelled) return;
        setData(orders); setStats(dashboard); setProducts(catalog); setError(''); setLastSync(new Date());
        const id = selectedId.current;
        if (id) { const order = await api<Order>(`/orders/${id}`, { signal: controller.signal }); if (!cancelled && selectedId.current === id) setSelected(order); }
      } catch (e) { if (!cancelled) setError(e instanceof Error ? e.message : ru.unreachable); }
      finally { if (!cancelled) { setLoading(false); timer = setTimeout(sync, 3000); } }
    }
    void sync();
    return () => { cancelled = true; controller.abort(); clearTimeout(timer); };
  }, [page, filter, refresh, pollOrders]);
  async function openOrder(order: Order) {
    lastOrderId.current = order.id;
    selectedId.current = order.id; setSelected(order);
    try { const detail = await api<Order>(`/orders/${order.id}`); if (selectedId.current === order.id) setSelected(detail); }
    catch (e) { setError(e instanceof Error ? e.message : ru.loadOrderError); }
  }
  return <div className="app-shell">
    <aside className="sidebar">
      <a href="/" className="brand" aria-label={ru.home} onClick={event => {
        if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
        event.preventDefault(); navigate('orders');
      }}><span className="brand-mark"><Workflow size={23}/></span>OrderFlow<span className="brand-dot">®</span></a>
      <div className="workspace"><span className="workspace-icon">O</span><div>{ru.workspaceName}<small>{ru.publicSandbox}</small></div><span className="sandbox-dot"/></div>
      <span className="nav-caption">{ru.workspaceCaption}</span>
      <nav>
        <button className={!redisView && !paymentView.active && view === 'orders' ? 'active' : ''} aria-label={ru.overview} onClick={() => navigate('orders')}><LayoutDashboard size={18}/>{ru.overview}<span className="nav-count">01</span></button>
        <button className={!redisView && !paymentView.active && view === 'architecture' ? 'active' : ''} aria-label={ru.howItWorks} onClick={() => navigate('architecture')}><GitBranch size={18}/>{ru.howItWorks}<ArrowUpRight size={14} className="push"/></button>
        <button className={paymentView.active ? 'active' : ''} aria-label={ru.paymentNavigation} aria-current={paymentView.active ? 'page' : undefined} onClick={() => navigate('payments')}><CreditCard size={18}/>Payments</button>
        <button className={diagnosticsView ? 'active' : ''} aria-current={diagnosticsView ? 'page' : undefined} onClick={() => navigate('diagnostics')}><Activity size={18}/>Diagnostics</button>
        <button className={comparisonView ? 'active' : ''} aria-current={comparisonView ? 'page' : undefined} onClick={() => navigate('comparison')}><SlidersHorizontal size={18}/>.NET vs Go</button>
        <button className={redisView ? 'redis-nav active' : 'redis-nav'} aria-label="Мониторинг Redis" aria-current={redisView ? 'page' : undefined} onClick={() => navigate('redis')}><Layers3 size={18}/>Redis</button>
      </nav>
      <div className="sidebar-bottom"><div className="sandbox-card"><ShieldCheck size={21}/><strong>{ru.safePlace}</strong><p>{ru.sandboxDescription}</p><span>{ru.freeDemo} <ArrowUpRight size={14}/></span></div><div className="sidebar-footer"><span className="avatar">OF</span><div>{ru.demoName}<small>{ru.demoTagline}</small></div><span className="version">v1.0</span></div></div>
    </aside>
    <main><header className="topbar"><div className="breadcrumb">{ru.workspace} <ChevronRight size={13}/><strong>{redisView ? 'Redis' : diagnosticsView ? 'Diagnostics' : comparisonView ? '.NET vs Go' : paymentView.active ? 'Payments' : view === 'orders' ? ru.overview : ru.architecture}</strong></div>{pollOrders && <span className={`live-pill ${error ? 'offline' : ''}`}><Radio size={13}/>{error ? ru.reconnecting : lastSync ? ru.liveDemo : ru.connecting}</span>}</header>
    {redisView ? <div className="content"><RedisDashboard /></div> : diagnosticsView ? <div className="content">
      <div className="page-heading"><div><h1>Diagnostics</h1><p>Доступность сервисов и показатели обработки платежей.</p></div></div>
      <Diagnostics/>
    </div> : comparisonView ? <div className="content">
      <div className="page-heading"><div><h1>.NET vs Go</h1><p>Результаты воспроизводимого микробенчмарка.</p></div></div>
      <StackComparison/>
    </div> : <>
    <div className="content"><div className="page-heading"><div><div className="eyebrow">{ru.eyebrow}</div><h1>{paymentView.active ? 'Payments' : title}</h1><p>{paymentView.active ? ru.paymentSubtitle : subtitle}</p></div><button className="primary" onClick={() => setCreating(true)}><Plus size={17}/>{ru.createOrder}</button></div>
    {error && <div className="error-banner" role="alert"><XCircle size={18}/><span>{error} {ru.checkServices}</span><button onClick={() => setRefresh(v => v + 1)}>{ru.retry}</button></div>}
    {paymentView.active ? <Payments key={paymentView.orderId} orderId={paymentView.orderId} recent={data.items} selectOrder={id => navigate('payments', id)}/>
      : view === 'architecture' ? <Architecture orderId={location.orderId || undefined}/> : <>
    <section className="stats-grid" aria-label={ru.summary}>{[
      { label: ru.totalOrders, value: stats?.total, icon: ShoppingBag, caption: ru.workspaceTotal, className: '' },
      { label: ru.inProgress, value: stats?.processing, icon: RefreshCw, caption: ru.pipelineProgress, className: 'blue' },
      { label: ru.completed, value: stats?.completed, icon: CheckCircle2, caption: ru.revenue(money(stats?.revenue ?? 0)), className: 'green' },
      { label: ru.failed, value: stats?.failed, icon: XCircle, caption: ru.handledFailures, className: 'orange' }
    ].map(s => <article className="stat-card" key={s.label}><div><span>{s.label}</span><s.icon className={s.className} size={18}/></div><strong>{s.value ?? '—'}</strong><small>{s.caption}</small></article>)}</section>
    <section className="pipeline-banner"><div className="pipeline-intro"><span className="icon-box"><Zap size={20}/></span><div><strong>{ru.journeyHeading}</strong><p>{ru.journeySubtitle}</p></div></div><div className="mini-pipeline"><span><Box size={15}/>{ru.order}</span><ArrowRight size={15}/><span><Layers3 size={15}/>{ru.queue}</span><ArrowRight size={15}/><span><Activity size={15}/>{ru.worker}</span><ArrowRight size={15}/><span className="pipeline-done"><CheckCircle2 size={15}/>{ru.done}</span></div><button className="text-link" onClick={() => navigate('architecture')}>{ru.exploreFlow}<ArrowUpRight size={14}/></button></section>
    <section className="orders-section"><div className="section-top"><div><h2>{ru.orders} <span>{data.total}</span></h2><p>{ru.ordersFeed}</p></div><span className="auto-refresh"><i/>{lastSync ? ru.synced(shortTime(lastSync)) : ru.connectingEllipsis} · {ru.refreshInterval}</span></div><div className="table-toolbar"><div className="tabs" aria-label={ru.filterOrders}>{[['', ru.allOrders], ['InventoryReserved', ru.processing], ['Completed', ru.completed], ['Failed', ru.failed]].map(([value, label]) => <button key={value} className={filter === value ? 'selected' : ''} onClick={() => { setFilter(value); setPage(1); }}>{label}</button>)}</div><button className="icon-button" aria-label={ru.refreshOrders} onClick={() => setRefresh(v => v + 1)}><RefreshCw size={16}/></button></div>
    <div className="table-scroll"><table><thead><tr><th>{ru.orderCustomerColumn}</th><th>{ru.productColumn}</th><th>{ru.amountColumn}</th><th>{ru.scenarioColumn}</th><th>{ru.statusColumn}</th><th>{ru.createdColumn}</th><th><span className="sr-only">{ru.details}</span></th></tr></thead><tbody>{data.items.map(o => <tr key={o.id} onClick={() => void openOrder(o)}><td><button className="order-id" onClick={e => { e.stopPropagation(); void openOrder(o); }}>OF-{o.id.slice(0, 8).toUpperCase()}</button><small>{o.customerName}</small></td><td><div className="product-cell"><span className="product-icon">{products.find(p => p.id === o.productId)?.symbol ?? '▦'}</span><div>{o.productName}<small>{ru.quantityShort} {o.quantity}</small></div></div></td><td className="amount">{money(o.total)}</td><td><span className={`scenario ${o.scenario === 'Normal' ? '' : 'simulation'}`}><GitBranch size={12}/>{scenarioLabel[o.scenario]}</span></td><td><Badge status={o.status}/></td><td className="timestamp">{time(o.createdAt)}</td><td><ChevronRight size={16}/></td></tr>)}</tbody></table></div>
    {loading && <div className="empty"><LoaderCircle className="spin"/><h3>{ru.loadingHeading}</h3><p>{ru.loadingOrders}</p></div>}
    {!loading && !data.items.length && <div className="empty"><span className="empty-icon"><ShoppingBag size={27}/></span><h3>{filter ? ru.noMatchingOrders : ru.firstOrder}</h3><p>{filter ? ru.tryFilter : ru.chooseProduct}</p><button className="secondary" onClick={() => setCreating(true)}><Plus size={15}/>{ru.createAnOrder}</button></div>}
    <div className="table-footer"><span>{data.total ? ru.showing((page - 1) * 10 + 1, Math.min(page * 10, data.total), data.total) : ru.noOrders}<span className="retention"> · {ru.retention}</span></span><div><button className="icon-button" aria-label={ru.previousPage} disabled={page === 1} onClick={() => setPage(p => p - 1)}><ChevronLeft size={16}/></button><span>{page}</span><button className="icon-button" aria-label={ru.nextPage} disabled={page * 10 >= data.total} onClick={() => setPage(p => p + 1)}><ChevronRight size={16}/></button></div></div></section>
    <div className="learning-grid"><article><span className="learning-icon"><Database size={20}/></span><div><h3>{ru.outboxHeading}</h3><p>{ru.outboxDescription}</p><button onClick={() => navigate('architecture')}>{ru.understandOutbox} <ArrowRight size={14}/></button></div></article><article><span className="learning-icon purple"><SlidersHorizontal size={20}/></span><div><h3>{ru.failuresHeading}</h3><p>{ru.failuresDescription}</p><button onClick={() => setCreating(true)}>{ru.tryFailure} <ArrowRight size={14}/></button></div></article></div></>}
    <footer className="main-footer"><span><Workflow size={14}/> {ru.footer}</span><span>.NET 8 <b>·</b> PostgreSQL <b>·</b> RabbitMQ <b>·</b> React</span></footer></div></>}</main>
    {pollOrders && creating && <CreateOrder products={products} close={() => setCreating(false)} created={receipt => {
      setCreating(false); setPage(1); setFilter(''); setRefresh(v => v + 1);
      if (receipt.order && !paymentView.active) void openOrder(receipt.order);
      else navigate('payments', receipt.id);
    }}/ >}
    {pollOrders && selected && <OrderDetail order={selected} close={() => { selectedId.current = null; setSelected(null); }} openPayments={() => {
      selectedId.current = null; setSelected(null); navigate('payments', selected.id);
    }}/ >}
  </div>;
}
function useDialog(close: () => void) {
  const ref = useRef<HTMLDivElement>(null);
  const closeRef = useRef(close); closeRef.current = close;
  useEffect(() => {
    const previous = document.activeElement as HTMLElement | null;
    const oldOverflow = document.body.style.overflow; document.body.style.overflow = 'hidden';
    ref.current?.focus();
    const listener = (e: KeyboardEvent) => {
      if (e.key === 'Escape') closeRef.current();
      if (e.key === 'Tab') {
        const elements = ref.current?.querySelectorAll<HTMLElement>('button:not(:disabled), input, select, a[href]');
        if (!elements?.length) return;
        const first = elements[0], last = elements[elements.length - 1];
        if (e.shiftKey && (document.activeElement === first || document.activeElement === ref.current)) { e.preventDefault(); last.focus(); }
        if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
      }
    };
    document.addEventListener('keydown', listener);
    return () => { document.removeEventListener('keydown', listener); document.body.style.overflow = oldOverflow; previous?.focus(); };
  }, []);
  return ref;
}
function CreateOrder({ products, close, created }: { products: Product[]; close: () => void; created: (receipt: { id: string; order?: Order }) => void }) {
  const [customer, setCustomer] = useState(ru.defaultCustomer);
  const [productId, setProductId] = useState(products[0]?.id ?? 'headphones');
  const [quantity, setQuantity] = useState(1);
  const [scenario, setScenario] = useState<Scenario>('Normal');
  const [route, setRoute] = useState<PaymentRoute>('DotNet');
  const [goAvailability, setGoAvailability] = useState<'loading' | 'enabled' | 'disabled' | 'unavailable'>('loading');
  useEffect(() => {
    const controller = new AbortController();
    void api<{ goEnabled: boolean }>('/payments/capabilities', { signal: controller.signal }).then(
      result => { if (!controller.signal.aborted) setGoAvailability(result.goEnabled ? 'enabled' : 'disabled'); },
      () => { if (!controller.signal.aborted) setGoAvailability('unavailable'); },
    );
    return () => controller.abort();
  }, []);
  const [busy, setBusy] = useState(false); const [error, setError] = useState('');
  const attempt = useRef<{ body: string; route: PaymentRoute; key: string } | null>(null);
  const dialog = useDialog(() => { if (!busy) close(); });
  const product = products.find(p => p.id === productId);
  async function submit(e: React.FormEvent) {
    e.preventDefault(); setBusy(true); setError('');
    const body = JSON.stringify({ customerName: customer, productId, quantity, scenario });
    if (attempt.current?.body !== body || attempt.current.route !== route) attempt.current = { body, route, key: crypto.randomUUID() };
    try { created(await createDemoOrder(route, body, attempt.current.key)); }
    catch (e) { setError(e instanceof Error ? e.message : ru.createOrderError); } finally { setBusy(false); }
  }
  return <div className="overlay" onMouseDown={e => { if (e.target === e.currentTarget && !busy) close(); }}><div className="modal" role="dialog" aria-modal="true" aria-labelledby="create-title" ref={dialog} tabIndex={-1}><div className="dialog-heading"><span className="icon-box"><ShoppingBag size={22}/></span><button className="icon-button" aria-label={ru.closeCreate} onClick={close} disabled={busy}><X size={20}/></button></div><h2 id="create-title">{ru.createHeading}</h2><p className="muted">{ru.createSubtitle}</p><form onSubmit={e => void submit(e)}><fieldset disabled={busy}><label>{ru.customerName} <span>{ru.syntheticNames}</span><input value={customer} onChange={e => setCustomer(e.target.value)} minLength={2} maxLength={60} onInvalid={e => e.currentTarget.setCustomValidity(ru.validation.customer)} onInput={e => e.currentTarget.setCustomValidity('')} required autoComplete="off"/></label><div className="form-row"><label>{ru.product}<select value={productId} onChange={e => setProductId(e.target.value)}>{products.map(p => <option key={p.id} value={p.id}>{p.name} · {money(p.price)}</option>)}</select></label><label className="qty">{ru.quantity}<input type="number" min={1} max={10} onInvalid={e => e.currentTarget.setCustomValidity(ru.validation.quantity)} onInput={e => e.currentTarget.setCustomValidity('')} required value={quantity} onChange={e => setQuantity(Number(e.target.value))}/></label></div>
    <label>{ru.paymentRoute}<select value={route} onChange={event => setRoute(event.target.value as PaymentRoute)}>
      <option value="DotNet">.NET Payment</option>
      <option value="Go" disabled={goAvailability !== 'enabled'}>Go Payment Service</option>
    </select></label>
    {goAvailability !== 'enabled' && <p className="form-note" role="status">{goAvailability === 'loading'
      ? ru.goRouteLoading : goAvailability === 'disabled'
      ? ru.goRouteDisabled : ru.goRouteUnavailable}</p>}
    <label className="scenario-label">{ru.processingScenario} <span>{ru.chooseScenario}</span></label><div className="scenario-options">{([
    ['Normal', ru.normalTitle, ru.normalDescription], ['TransientFailure', ru.transientTitle, route === 'Go' ? ru.goTransientDescription : ru.transientDescription], ['TerminalFailure', ru.terminalTitle, ru.terminalDescription], ['RetryExhausted', ru.exhaustedTitle, route === 'Go' ? ru.goExhaustedDescription : ru.exhaustedDescription]
  ] as [Scenario, string, string][]).map(([value, title, description]) => <label key={value} className={scenario === value ? 'scenario-option chosen' : 'scenario-option'}><input type="radio" name="scenario" value={value} checked={scenario === value} onChange={() => setScenario(value)}/><div><strong>{title}</strong><small>{description}</small></div>{scenario === value && <Check size={16}/>}</label>)}</div></fieldset><div className="order-total"><span>{ru.simulatedTotal}</span><strong>{money((product?.price ?? 0) * quantity)}</strong></div>{error && <p className="form-error" role="alert">{error}</p>}<button className="primary full" disabled={busy || !products.length}>{busy ? <LoaderCircle className="spin" size={17}/> : <Zap size={17}/ >}{busy ? ru.saving : ru.createAndWatch}</button><p className="form-note"><ShieldCheck size={13}/>{ru.noPayments}</p></form></div></div>;
}
function OrderDetail({ order, close, openPayments }: { order: Order; close: () => void; openPayments: () => void }) {
  const dialog = useDialog(close);
  return <div className="overlay detail-overlay" onMouseDown={e => { if (e.target === e.currentTarget) close(); }}><div className="detail-panel" role="dialog" aria-modal="true" aria-labelledby="detail-title" ref={dialog} tabIndex={-1}><div className="detail-top"><span className="eyebrow">{ru.orderDetails}</span><button className="icon-button" onClick={close} aria-label={ru.closeDetails}><X size={20}/></button></div><h2 id="detail-title">OF-{order.id.slice(0, 8).toUpperCase()}</h2><div className="detail-status"><Badge status={order.status}/><span>{scenarioLabel[order.scenario]}</span></div><div className="detail-product"><span className="product-icon large"><Box size={26}/></span><div><strong>{order.productName}</strong><p>{order.quantity} × {money(order.unitPrice)}</p></div><strong className="push">{money(order.total)}</strong></div><dl><div><dt>{ru.customer}</dt><dd>{order.customerName}</dd></div><div><dt>{ru.created}</dt><dd>{dateTime(order.createdAt)}</dd></div><div><dt>{ru.paymentRoute}</dt><dd>{paymentRouteLabel(order.paymentRoute)}</dd></div><div><dt>{ru.paymentAttempts}</dt><dd>{order.paymentAttempts || ru.awaitingResult}</dd></div><div><dt>{ru.correlationId}</dt><dd className="correlation">{order.id}</dd></div></dl>{order.failureReason && <div className="failure-note"><XCircle size={19}/><p>{order.failureReason}</p></div>}<div className="timeline-title"><h3>{ru.timeline}</h3><span className="auto-refresh"><i/>{ru.live}</span></div><p className="timeline-help">{ru.timelineHelp} {ru.timelinePaymentRoute(paymentRouteLabel(order.paymentRoute))}</p><button className="secondary" onClick={openPayments}>{ru.openPayments}</button><ol className="timeline">{order.events.map((event, index) => <li key={event.id || index}><span className={`timeline-dot ${event.type === 'OrderFailed' ? 'danger' : ''}`}>{event.type === 'OrderFailed' ? <X size={12}/> : <Check size={12}/>}</span><div><div className="event-title"><strong>{eventLabel(event.type)}</strong><time>{time(event.timestamp)}</time></div><p>{event.description}</p></div></li>)}</ol>{!['Completed', 'Failed'].includes(order.status) && <div className="processing-note"><LoaderCircle className="spin" size={17}/>{ru.waitingEvent}</div>}<div className="detail-foot"><ShieldCheck size={16}/>{ru.duplicateHelp}</div></div></div>;
}
createRoot(document.getElementById('root')!).render(<App/>);
