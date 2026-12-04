import { useLayoutEffect, useRef, useState } from 'react';
import type { components } from '@crm-centric/crm-client';
import { createCrmClient, CrmError } from '../contacts/crmClient';
type Scope = Omit<Parameters<typeof createCrmClient>[0], 'origin'> & { secure: boolean };
type Delivery = components['schemas']['DirectActionDeliveryStatus'];
export function ActionDelivery({ scope }: { scope: Scope }) {
  const [rows, setRows] = useState<Delivery[] | null>(null);
  const [cursor, setCursor] = useState<string | null>(null);
  const [selected, setSelected] = useState<{ item: Delivery; etag: string } | null>(null);
  const [reason, setReason] = useState(''), [notice, setNotice] = useState('');
  const [busy, setBusy] = useState(false), [failure, setFailure] = useState<CrmError | null>(null);
  const mounted = useRef(false), lock = useRef(false);
  useLayoutEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  const current = () => mounted.current && !scope.signal.aborted && scope.current?.() !== false;
  const api = () => {
    if (!scope.secure) throw new CrmError('WEB_CONNECTION_HTTPS_REQUIRED');
    return createCrmClient({ ...scope, origin: location.origin, current });
  };
  async function run(fn: () => Promise<void>) {
    if (!current() || lock.current) return;
    lock.current = true; setBusy(true); setFailure(null); setNotice('');
    try { await fn(); }
    catch (error) { if (current()) { setSelected(null); setReason(''); setFailure(error instanceof CrmError ? error : new CrmError('WEB_CRM_NETWORK_ERROR')); } }
    finally { lock.current = false; if (current()) setBusy(false); }
  }
  function list(next?: string) { void run(async () => {
    setSelected(null); setReason(''); if (!next) { setRows(null); setCursor(null); }
    const result = await api().listActionDeliveries(next); if (!current()) return;
    setRows(previous => next ? [...(previous ?? []), ...result.data.items] : result.data.items); setCursor(result.data.nextCursor);
  }); }
  function inspect(actionId: string) { void run(async () => {
    setSelected(null); setReason(''); const result = await api().getActionDelivery(actionId); if (!current()) return;
    if (!result.etag || result.data.actionId !== actionId) throw new CrmError('WEB_CRM_CONTRACT_INVALID');
    setSelected({ item: result.data, etag: result.etag });
  }); }
  function reconcile(outcome: 'confirmed_success' | 'confirmed_not_applied') {
    if (!selected || !reason.trim() || selected.item.state !== 'outcome_unknown') return;
    const { item, etag } = selected; const operatorReason = reason.trim();
    void run(async () => {
      await api().reconcileActionDelivery(item.actionId, etag, crypto.randomUUID(), outcome, operatorReason);
      if (!current()) return;
      setSelected(null); setReason(''); setRows(null); setCursor(null); setNotice('Đã ghi kết quả đối soát.');
    });
  }
  return <section aria-label="Hành động gửi đi"><h3>Hành động gửi đi</h3>
    <button disabled={busy} onClick={() => list()}>Tải hành động gửi đi</button>
    {rows && (rows.length ? <ul>{rows.map(item => <li key={item.actionId}>
      <span>{item.actionId}</span> · <span>{item.state}</span> · Lần gửi: {item.attemptCount} · {item.reasonToken} · Mã đối soát: {item.correlationId}{' '}
      <button disabled={busy} onClick={() => inspect(item.actionId)}>Đối soát {item.actionId}</button>
    </li>)}</ul> : <p>Không có hành động gửi đi.</p>)}
    {cursor && <button disabled={busy} onClick={() => list(cursor)}>Tải thêm hành động</button>}
    {selected && <div><p>Trạng thái hiện tại: {selected.item.state}</p>
      {selected.item.state === 'outcome_unknown' && <fieldset disabled={busy}><legend>Kết quả chưa xác định</legend>
        <p>Chỉ xác nhận sau khi kiểm tra độc lập với ứng dụng nhận. Việc lên lịch lại chỉ khả dụng khi receiver có cam kết dedup phù hợp.</p>
        <label>Lý do đã xác minh <textarea maxLength={512} value={reason} onChange={e => setReason(e.target.value)} /></label>
        <button disabled={!reason.trim()} onClick={() => reconcile('confirmed_success')}>Xác nhận đã áp dụng</button>{' '}
        <button disabled={!reason.trim()} onClick={() => reconcile('confirmed_not_applied')}>Xác nhận chưa áp dụng</button>
      </fieldset>}
    </div>}
    {notice && <p role="status">{notice}</p>}
    {failure && <p role="alert">{failure.reasonToken === 'WEB_CONNECTION_HTTPS_REQUIRED' ? 'Cần truy cập CRM qua HTTPS để quản lý hành động.' : failure.status === 412 ? 'Dữ liệu đã thay đổi; hãy kiểm tra lại.' : failure.status === 403 ? 'Bạn không có quyền đối soát.' : failure.status === 409 ? 'Không thể ghi kết quả với trạng thái hoặc quyền hiện tại; hãy kiểm tra lại.' : 'Không thể hoàn tất thao tác; hãy kiểm tra lại trước khi thử tiếp.'} {failure.reasonToken} · Mã đối soát: {failure.correlationId}</p>}
  </section>;
}
