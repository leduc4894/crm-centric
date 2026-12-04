import { EventReview } from './EventReview';
import { ActionDelivery } from './ActionDelivery';
import type { components } from '@crm-centric/crm-client';
import { useLayoutEffect, useRef, useState, type FormEvent } from 'react';
import { useAuth, useAuthClient } from '../auth/AuthProvider';
import { useTenant } from '../tenant/TenantProvider';

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const tag = /^"v[1-9]\d*"$/;
type Slot = 'outbound-api-key' | 'inbound-hmac';
type Connection = { id: string; name: string; baseUrl: string; state: 'draft' | 'active' | 'disabled'; version: number };
type Metadata = { slot: Slot; status: string; version: number; keyId: string | null };
type Retirement = components['schemas']['DirectConnectionRetirement'];
type Operation = { id: string; status: string; reasonToken?: string; correlationId?: string };
type Scope = { tenantId: string; token: string; signal: AbortSignal; current(): boolean; secure: boolean; invalidate(id: string): void; denyMembership(id: string): void };
class Failure extends Error { constructor(readonly reason: string, readonly correlation: string, readonly status: number) { super(reason); } }
const object = (v: unknown): v is Record<string, unknown> => !!v && typeof v === 'object' && !Array.isArray(v);
const reason = (v: unknown) => typeof v === 'string' && /^[A-Z][A-Z0-9_]{0,127}$/.test(v) ? v : 'WEB_CONNECTION_API_ERROR';
const correlation = (v: unknown) => typeof v === 'string' && (uuid.test(v) || /^[0-9a-f]{32}$/i.test(v)) ? v : crypto.randomUUID();
const slots: { id: Slot; name: string; help: string }[] = [
  { id: 'outbound-api-key', name: 'API key', help: 'CRM gửi key này khi gọi ứng dụng ngoài.' },
  { id: 'inbound-hmac', name: 'HMAC', help: 'Khóa base64 của 32 byte dùng để xác minh webhook.' },
];
export function ConnectionEditor(scope: Scope) {
  const [connection, setConnection] = useState<Connection | null>(null);
  const [items, setItems] = useState<Metadata[]>([]), [etag, setEtag] = useState<string | null>(null);
  const [name, setName] = useState(''), [url, setUrl] = useState(''), [openId, setOpenId] = useState('');
  const [eventSource, setEventSource] = useState(''), [eventType, setEventType] = useState(''), [eventEmail, setEventEmail] = useState('/email'), [eventVersion, setEventVersion] = useState('1');
  const [actionMethod, setActionMethod] = useState('POST'), [actionPath, setActionPath] = useState(''), [actionEmail, setActionEmail] = useState('/email'), [actionVersion, setActionVersion] = useState('1');
  const [busy, setBusy] = useState(false), [uncertain, setUncertain] = useState(false);
  const [failure, setFailure] = useState<Failure | null>(null), [notice, setNotice] = useState('');
  const [retirement, setRetirement] = useState<Retirement | null>(null);
  const [retirementError, setRetirementError] = useState(false), [confirmRetire, setConfirmRetire] = useState(false);
  const [operation, setOperation] = useState<Operation | null>(null);
  const [connections, setConnections] = useState<Connection[]>([]), [nextCursor, setNextCursor] = useState<string | null>(null);
  const inputs = useRef<Record<Slot, HTMLInputElement | null>>({ 'outbound-api-key': null, 'inbound-hmac': null });
  const lock = useRef(false);
  async function request(path: string, method = 'GET', body?: unknown, headers: Record<string, string> = {}) {
    if (!scope.secure) throw new Failure('WEB_CONNECTION_HTTPS_REQUIRED', crypto.randomUUID(), 0);
    if (!scope.current() || scope.signal.aborted) throw new DOMException('Aborted', 'AbortError');
    const timeout = AbortSignal.timeout(10000);
    const response = await fetch('/api/v1/integrations/connections' + path, { method, signal: AbortSignal.any([scope.signal, timeout]), credentials: 'omit', redirect: 'error', cache: 'no-store', headers: { Authorization: 'Bearer ' + scope.token, 'X-Tenant-Id': scope.tenantId, Accept: 'application/json', ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers }, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
    if (!scope.current() || scope.signal.aborted) throw new DOMException('Aborted', 'AbortError');
    let data: unknown; try { data = await response.json(); } catch { data = null; }
    if (!scope.current() || scope.signal.aborted) throw new DOMException('Aborted', 'AbortError');
    if (!response.ok) {
      const problem = object(data) ? data : {};
      const error = new Failure(reason(problem.reasonToken), correlation(problem.correlationId ?? response.headers.get('x-correlation-id')), response.status);
      if (response.status === 401) scope.invalidate(error.correlation);
      if (response.status === 403 && error.reason === 'TENANT_ACCESS_DENIED') scope.denyMembership(error.correlation);
      throw error;
    }
    const expected = method === 'PUT' && /\/(?:event|action)-catalog\/[1-9][0-9]*$/.test(path) ? 201 : method === 'PUT' || method === 'DELETE' ? 202 : method === 'POST' && path === '' ? 201 : 200;
    if (response.status !== expected) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    return { data, etag: response.headers.get('etag') };
  }
  function parseConnection(data: unknown): Connection {
    if (!object(data) || Object.keys(data).some(key => !['id', 'name', 'baseUrl', 'state', 'version'].includes(key)) || typeof data.id !== 'string' || !uuid.test(data.id) || typeof data.name !== 'string' || typeof data.baseUrl !== 'string' || (data.state !== 'draft' && data.state !== 'active' && data.state !== 'disabled') || !Number.isSafeInteger(data.version) || (data.version as number) < 1) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    return data as Connection;
  }
  function parseOperation(data: unknown): Operation {
    if (!object(data) || Object.keys(data).some(key => !['id', 'status', 'reasonToken', 'correlationId'].includes(key)) || typeof data.id !== 'string' || !uuid.test(data.id) || typeof data.status !== 'string' || !['pending', 'active', 'revoked', 'retry_required', 'failed'].includes(data.status) || (data.reasonToken !== undefined && (typeof data.reasonToken !== 'string' || !/^[A-Z][A-Z0-9_]{0,127}$/.test(data.reasonToken))) || (data.correlationId !== undefined && (typeof data.correlationId !== 'string' || !uuid.test(data.correlationId))) || (['retry_required', 'failed'].includes(data.status) && (data.reasonToken === undefined || data.correlationId === undefined))) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    return data as Operation;
  }
  function clearSelection() { setRetirement(null); setRetirementError(false); setConfirmRetire(false); setActionMethod('POST'); setActionPath(''); setActionEmail('/email'); setActionVersion('1'); setEventSource(''); setEventType(''); setEventEmail('/email'); setEventVersion('1'); setItems([]); setEtag(null); setOperation(null); for (const input of Object.values(inputs.current)) if (input) input.value = ''; }
  async function refresh(id: string, expectedVersion?: number) {
    const result = await request('/' + id + '/credentials');
    if (!object(result.data) || !Array.isArray(result.data.items) || result.data.items.length > 2 || !result.data.items.every((v: unknown) => object(v) && slots.some(s => s.id === v.slot) && typeof v.status === 'string' && ['pending', 'active', 'revoked', 'retry_required'].includes(v.status) && Number.isSafeInteger(v.version) && (v.version as number) > 0 && (v.keyId === null || (typeof v.keyId === 'string' && /^[A-Za-z0-9_-]{1,64}$/.test(v.keyId)))) || !result.etag || !tag.test(result.etag)) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    if (expectedVersion !== undefined && result.etag !== `"v${expectedVersion}"`) throw new Failure('VERSION_CONFLICT', crypto.randomUUID(), 412);
    setItems(result.data.items as Metadata[]); setEtag(result.etag); setUncertain(false);
  }
  async function refreshRetirement(id: string) {
    setRetirement(null); setRetirementError(false);
    try {
      const result = await request('/' + id + '/retirement');
      const data = result.data;
      if (!object(data) || Object.keys(data).some(key => !['connectionId', 'retiredAt', 'version'].includes(key)) || data.connectionId !== id || !(data.retiredAt === null || (typeof data.retiredAt === 'string' && !Number.isNaN(Date.parse(data.retiredAt)))) || !Number.isSafeInteger(data.version) || (data.version as number) < 1 || result.etag !== `"v${data.version}"`) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
      setRetirement(data as Retirement);
    } catch (error) { if (!scope.current() || scope.signal.aborted) return; setRetirementError(true); throw error; }
  }
  async function refreshConnection(id: string) {
    const result = await request('/' + id);
    const value = parseConnection(result.data);
    if (value.id !== id || result.etag !== `"v${value.version}"`) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    await refresh(id, value.version);
    setConnection(value);
    await refreshRetirement(id);
    setConnections(previous => previous.map(item => item.id === value.id ? value : item));
  }
  async function run(action: () => Promise<void>, ambiguous = false) {
    if (lock.current) return;
    lock.current = true; setBusy(true); setFailure(null); setNotice('');
    try { await action(); } catch (error) {
      if (!scope.current() || scope.signal.aborted) return;
      const safe = error instanceof Failure ? error : new Failure('WEB_CONNECTION_NETWORK_ERROR', crypto.randomUUID(), 0);
      setFailure(safe); if (ambiguous && (!safe.status || safe.status >= 500)) setUncertain(true);
      if (safe.status === 412) setUncertain(true);
    } finally { lock.current = false; if (scope.current() && !scope.signal.aborted) setBusy(false); }
  }
  function create(e: FormEvent) { e.preventDefault(); void run(async () => {
    const result = await request('', 'POST', { name, baseUrl: url });
    const value = parseConnection(result.data); clearSelection(); setConnection(value); setOpenId(value.id); setName(''); setUrl(''); await refresh(value.id, value.version); await refreshRetirement(value.id);
  }, true); }
  function open(e: FormEvent) { e.preventDefault(); if (!uuid.test(openId)) return; void run(async () => {
    clearSelection(); setConnection(null); await refreshConnection(openId);
  }); }
  function list(cursor: string | null = null) { void run(async () => {
    const result = await request(cursor ? '?cursor=' + encodeURIComponent(cursor) : '');
    if (!object(result.data) || Object.keys(result.data).some(k => !['items', 'nextCursor'].includes(k)) || !Array.isArray(result.data.items) || result.data.items.length > 100 || !(result.data.nextCursor === null || (typeof result.data.nextCursor === 'string' && uuid.test(result.data.nextCursor)))) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    const page = result.data.items.map(parseConnection);
    setConnections(previous => cursor ? [...previous, ...page] : page); setNextCursor(result.data.nextCursor as string | null);
  }); }
  function select(value: Connection) { void run(async () => {
    clearSelection(); setConnection(null); setOpenId(value.id); await refreshConnection(value.id);
  }); }
  function nextCatalogEtag(previous: string, next: string | null): string {
    if (!next || !tag.test(next) || !tag.test(previous) || BigInt(next.slice(2, -1)) !== BigInt(previous.slice(2, -1)) + 1n) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    return next;
  }
  const editable = !!retirement && retirement.retiredAt === null;
  function addEvent(e: FormEvent) {
    e.preventDefault();
    if (!connection || !etag || uncertain || !editable || !/^[1-9][0-9]{0,8}$/.test(eventVersion)) return;
    const body = { source: eventSource, type: eventType, schemaVersion: Number(eventVersion), emailPointer: eventEmail, dataSchema: { type: 'object' } };
    void run(async () => {
      const result = await request('/' + connection.id + '/event-catalog/' + eventVersion, 'PUT', body, { 'If-Match': etag });
      if (!object(result.data) || result.data.source !== body.source || result.data.type !== body.type || result.data.schemaVersion !== body.schemaVersion || result.data.emailPointer !== body.emailPointer || !object(result.data.dataSchema) || result.data.dataSchema.type !== 'object') throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
      setEtag(nextCatalogEtag(etag, result.etag)); setNotice('Đã lưu sự kiện.');
    }, true);
  }
  function addAction(e: FormEvent) {
    e.preventDefault();
    if (!connection || !etag || uncertain || !editable || !/^[1-9][0-9]{0,8}$/.test(actionVersion)) return;
    const body = { method: actionMethod, path: actionPath, schemaVersion: Number(actionVersion), emailPointer: actionEmail, inputSchema: { type: 'object' }, outputSchema: {} };
    void run(async () => {
      const result = await request('/' + connection.id + '/action-catalog/' + actionVersion, 'PUT', body, { 'If-Match': etag });
      if (!object(result.data) || result.data.method !== body.method || result.data.path !== body.path || result.data.schemaVersion !== body.schemaVersion || result.data.emailPointer !== body.emailPointer || !object(result.data.inputSchema) || result.data.inputSchema.type !== 'object' || !object(result.data.outputSchema) || Object.keys(result.data.outputSchema).length !== 0) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
      setEtag(nextCatalogEtag(etag, result.etag)); setNotice('Đã lưu hành động.');
    }, true);
  }
  function transition(action: 'activate' | 'disable') {
    if (!connection || !etag || uncertain || !editable) return;
    void run(async () => {
      const result = await request('/' + connection.id + '/' + action, 'POST', undefined, { 'If-Match': etag });
      const value = parseConnection(result.data);
      const expectedState = action === 'activate' ? 'active' : 'disabled';
      if (value.id !== connection.id || value.state !== expectedState || result.etag !== `"v${value.version}"`) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
      setConnection(value); setEtag(result.etag);
      setConnections(previous => previous.map(item => item.id === value.id ? value : item));
    }, true);
  }
  function mutate(slot: Slot, remove: boolean) {
    if (!connection || !etag || !scope.secure || uncertain || !editable) return;
    const input = inputs.current[slot]; const value = input?.value ?? ''; if (input) input.value = '';
    if (!remove && !value) return;
    void run(async () => {
      const result = await request('/' + connection.id + '/credentials/' + slot, remove ? 'DELETE' : 'PUT', remove ? undefined : { slot, value }, { 'If-Match': etag, 'Idempotency-Key': crypto.randomUUID() });
      setOperation(parseOperation(result.data)); await refreshConnection(connection.id);
    }, true);
  }
  function retire() {
    if (!connection || !etag || !editable || uncertain) return;
    setConfirmRetire(false);
    void run(async () => {
      try {
        const result = await request('/' + connection.id + '/retire', 'POST', undefined, { 'If-Match': etag });
        const data = result.data;
        if (!object(data) || Object.keys(data).some(key => !['connectionId', 'retiredAt', 'version'].includes(key)) || data.connectionId !== connection.id || typeof data.retiredAt !== 'string' || Number.isNaN(Date.parse(data.retiredAt)) || !Number.isSafeInteger(data.version) || (data.version as number) < 1 || result.etag !== `"v${data.version}"`) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
        setRetirement(data as Retirement); setEtag(result.etag); setConnection({ ...connection, state: 'disabled', version: data.version as number });
        setNotice('Đã ngừng vĩnh viễn kết nối.');
      } catch (error) {
        if (error instanceof Failure && error.status === 412) {
          setRetirement(null); setRetirementError(true); setUncertain(true);
          await refreshConnection(connection.id);
          setFailure(error); return;
        }
        if (!(error instanceof Failure) || !error.status || error.status >= 500) { setRetirement(null); setRetirementError(true); }
        throw error;
      }
    }, true);
  }
  function poll() { if (!connection || !operation) return; void run(async () => {
    const result = await request('/' + connection.id + '/credential-operations/' + operation.id);
    const value = parseOperation(result.data); if (value.id !== operation.id) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    setOperation(value); await refreshConnection(connection.id);
  }); }
  function test(slot: Slot) { if (!connection || connection.state === 'disabled' || !etag || uncertain || !editable) return; void run(async () => {
    const result = await request('/' + connection.id + '/credentials/' + slot + '/test', 'POST', undefined, { 'If-Match': etag });
    if (!object(result.data) || typeof result.data.status !== 'string' || !['ready', 'unavailable', 'failed'].includes(result.data.status)) throw new Failure('WEB_CONNECTION_CONTRACT_INVALID', crypto.randomUUID(), 0);
    setNotice('Kiểm tra: ' + result.data.status + ' · ' + reason(result.data.reasonToken) + ' · ' + correlation(result.data.correlationId));
  }); }
  if (!scope.secure) return <section className="contact-content"><h2>Kết nối ứng dụng</h2><p role="alert">Cần truy cập CRM qua HTTPS để quản lý kết nối.</p></section>;
  return <section className="contact-content"><h2>Kết nối ứng dụng</h2><p>Tạo kết nối trực tiếp tới API của ứng dụng. Kết nối mới luôn là bản nháp; lưu credential không kích hoạt luồng dữ liệu.</p>
    <div className="contact-card"><form className="contact-form" onSubmit={create}><h3>Tạo kết nối</h3><label>Tên kết nối<input required maxLength={128} value={name} onChange={e => setName(e.target.value)} /></label><label>Base URL HTTPS<input required type="url" pattern="https://.*" maxLength={2048} value={url} onChange={e => setUrl(e.target.value)} /></label><button type="submit" disabled={busy || uncertain}>Tạo bản nháp</button></form></div>
    <div className="contact-card"><h3>Kết nối đã tạo</h3><button disabled={busy} onClick={() => list()}>Tải danh sách kết nối</button>{connections.map(value => <p key={value.id}>{value.name} · {value.baseUrl} <button disabled={busy} onClick={() => select(value)}>Mở {value.name}</button></p>)}{nextCursor && <button disabled={busy} onClick={() => list(nextCursor)}>Xem thêm</button>}<form className="contact-form" onSubmit={open}><label>ID kết nối<input value={openId} onChange={e => setOpenId(e.target.value)} /></label><button disabled={busy || !uuid.test(openId)}>Mở kết nối</button></form></div>
    {connection && <div className="contact-card"><h3>{connection.name}</h3><p>{connection.baseUrl}</p><p>ID: {connection.id} · Trạng thái: {{ draft: 'bản nháp', active: 'đang hoạt động', disabled: 'đã tắt' }[connection.state]}</p>{retirement?.retiredAt ? <p>Đã ngừng vĩnh viễn; không thể kích hoạt lại.</p> : retirementError ? <p role="alert">Không thể kiểm tra trạng thái ngừng vĩnh viễn. Hãy tải lại kết nối.</p> : !retirement ? <p role="status">Đang kiểm tra trạng thái ngừng vĩnh viễn…</p> : <><button disabled={busy || uncertain || !etag} onClick={() => setConfirmRetire(true)}>Ngừng vĩnh viễn kết nối</button>{confirmRetire && <div role="dialog" aria-label="Xác nhận ngừng vĩnh viễn"><p>Không thể kích hoạt lại kết nối sau khi ngừng vĩnh viễn. Dữ liệu đã nhận vẫn được giữ lại.</p><button disabled={busy} onClick={retire}>Xác nhận ngừng vĩnh viễn</button><button onClick={() => setConfirmRetire(false)}>Hủy</button></div>}</>}<p>Credential được lưu riêng cho từng chiều; không hiển thị lại giá trị đã lưu.</p><form className="contact-form" onSubmit={addEvent}><h4>Sự kiện nhận từ ứng dụng</h4><label>Nguồn sự kiện<input required maxLength={2048} value={eventSource} onChange={e => setEventSource(e.target.value)} /></label><label>Loại sự kiện<input required maxLength={512} value={eventType} onChange={e => setEventType(e.target.value)} /></label><label>Đường dẫn email trong dữ liệu<input required maxLength={1024} value={eventEmail} onChange={e => setEventEmail(e.target.value)} /></label><label>Phiên bản sự kiện<input required pattern="[1-9][0-9]{0,8}" value={eventVersion} onChange={e => setEventVersion(e.target.value)} /></label><button disabled={busy || !etag || uncertain || !editable}>Lưu sự kiện</button></form><form className="contact-form" onSubmit={addAction}><h4>Hành động gửi đến ứng dụng</h4><label>Phương thức hành động<select value={actionMethod} onChange={e => setActionMethod(e.target.value)}>{['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].map(method => <option key={method} value={method}>{method}</option>)}</select></label><label>Đường dẫn hành động<input required maxLength={2048} placeholder="/api/example" value={actionPath} onChange={e => setActionPath(e.target.value)} /></label><label>Trường email của hành động<input required maxLength={1024} value={actionEmail} onChange={e => setActionEmail(e.target.value)} /></label><label>Phiên bản hành động<input required pattern="[1-9][0-9]{0,8}" value={actionVersion} onChange={e => setActionVersion(e.target.value)} /></label><button disabled={busy || !etag || uncertain || !editable}>Lưu hành động</button></form><button disabled={busy || !etag || uncertain || !editable} onClick={() => transition(connection.state === 'active' ? 'disable' : 'activate')}>{connection.state === 'active' ? 'Tắt kết nối' : 'Kích hoạt kết nối'}</button>
      {!scope.secure && <p role="alert">Cần truy cập CRM qua HTTPS để nhập hoặc thu hồi credential.</p>}
      {slots.map(slot => { const metadata = items.find(item => item.slot === slot.id); return <div className="contact-card" key={slot.id}><h4>{slot.name}</h4><p>{slot.help}</p><p>Trạng thái: {metadata?.status ?? 'chưa cấu hình'}{metadata && ` · phiên bản ${metadata.version}`}{metadata?.keyId && ` · key ID ${metadata.keyId}`}</p><label>{slot.name}<input type="password" autoComplete="new-password" ref={el => { inputs.current[slot.id] = el; }} /></label><div className="contact-actions"><button disabled={busy || !etag || !scope.secure || uncertain || !editable} onClick={() => mutate(slot.id, false)}>{metadata?.status === 'active' ? 'Đổi' : 'Lưu'} {slot.name}</button><button disabled={busy || !etag || !scope.secure || uncertain || !editable || !metadata || metadata.status === 'revoked'} onClick={() => mutate(slot.id, true)}>Thu hồi {slot.name}</button><button disabled={busy || !etag || uncertain || !editable || connection.state === 'disabled' || !metadata || metadata.status !== 'active'} onClick={() => test(slot.id)}>Kiểm tra {slot.name}</button></div></div>; })}
      {connection.state === 'disabled' && <p>Kích hoạt kết nối để kiểm tra credential.</p>}
      {operation && <p>Thao tác: {operation.status} {operation.reasonToken && `· ${reason(operation.reasonToken)} · ${correlation(operation.correlationId)}`} <button disabled={busy} onClick={poll}>Kiểm tra tiến độ</button></p>}
      <button disabled={busy} onClick={() => void run(() => refreshConnection(connection.id))}>Tải lại credential</button>
    </div>}
    <EventReview key={scope.tenantId} scope={scope} />
    <ActionDelivery key={scope.tenantId} scope={scope} />
    {notice && <p role="status">{notice}</p>}{failure && <p role="alert">{failure.reason === 'DIRECT_CONNECTION_WORK_PENDING' ? 'Còn công việc đang chờ hoặc đang chạy; hãy chờ hoàn tất trước khi ngừng vĩnh viễn. Dữ liệu đã nhận vẫn được giữ lại.' : failure.reason === 'DIRECT_CONNECTION_OPERATIONS_PENDING' ? 'Còn thao tác credential chưa hoàn tất; hãy đối soát trước khi ngừng vĩnh viễn.' : failure.status === 403 ? 'Bạn không có quyền quản trị để thực hiện thao tác này.' : failure.reason === 'DIRECT_RESTORE_FENCE_REQUIRED' ? 'Credential đang tạm khóa sau khôi phục; quản trị viên vận hành cần hoàn tất đối soát.' : failure.reason === 'DIRECT_CONNECTION_INCOMPLETE' ? 'Cần lưu credential và ít nhất một sự kiện hoặc hành động phù hợp trước khi kích hoạt. HMAC đi cùng sự kiện; API key đi cùng hành động.' : failure.reason === 'DIRECT_LIFECYCLE_DISABLED' ? 'Kích hoạt đang tạm khóa để nâng cấp các ứng dụng sử dụng CRM.' : 'Không thể hoàn tất thao tác.'} {failure.reason} · Mã đối soát: {failure.correlation}</p>}{uncertain && <p role="alert">Kết quả chưa chắc chắn hoặc dữ liệu đã thay đổi. Kiểm tra lại kết nối trước khi tiếp tục; không gửi lại tự động.</p>}
  </section>;
}
function Session({ identity, tenantId }: { identity: string; tenantId: string }) {
  const auth = useAuthClient(); const { state: owner } = useAuth(); const { denyMembership } = useTenant();
  const [scope, setScope] = useState<Scope | null>(null);
  useLayoutEffect(() => {
    const token = auth?.getAccessToken(); if (!auth || !token) return;
    const controller = new AbortController();
    const current = () => { const state = auth.getSnapshot(); return !controller.signal.aborted && state === owner && state.status === 'authenticated' && JSON.stringify([state.issuer, state.subject]) === identity && auth.getAccessToken() === token; };
    queueMicrotask(() => { if (current()) setScope({ tenantId, token, signal: controller.signal, current, secure: location.protocol === 'https:', invalidate: id => auth.invalidate(id), denyMembership }); });
    return () => controller.abort();
  }, [auth, owner, identity, tenantId, denyMembership]);
  return scope ? <ConnectionEditor {...scope} /> : <p role="status">Đang tải…</p>;
}
export function ConnectionsPage() {
  const { identity, selectedTenantId } = useTenant(); const { state } = useAuth();
  const [session, setSession] = useState({ state, generation: 0 });
  if (session.state !== state) setSession({ state, generation: session.generation + 1 });
  if (!identity || !selectedTenantId) return null;
  return <Session key={JSON.stringify([identity, selectedTenantId, session.generation])} identity={identity} tenantId={selectedTenantId} />;
}
