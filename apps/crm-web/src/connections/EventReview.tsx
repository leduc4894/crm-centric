import { useLayoutEffect, useRef, useState } from 'react';
import { Link } from '@tanstack/react-router';
import type { components } from '@crm-centric/crm-client';
import { contactIdPattern, createCrmClient, CrmError } from '../contacts/crmClient';

type Scope = Omit<Parameters<typeof createCrmClient>[0], 'origin'>;
type Review = components['schemas']['DirectEventReview'];
type SelectedContact = { id: string; name: string; etag: string };

export function EventReview({ scope }: { scope: Scope }) {
  const [rows, setRows] = useState<Review[] | null>(null);
  const [cursor, setCursor] = useState<string | null>(null);
  const [selected, setSelected] = useState<Review | null>(null);
  const [contactId, setContactId] = useState('');
  const [verified, setVerified] = useState<SelectedContact | null>(null);
  const [failure, setFailure] = useState<CrmError | null>(null);
  const [attached, setAttached] = useState('');
  const [busy, setBusy] = useState(false);
  const mounted = useRef(false);
  const lock = useRef(false);
  useLayoutEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);
  const current = () => mounted.current && !scope.signal.aborted && scope.current?.() !== false;
  const api = () => createCrmClient({ ...scope, origin: location.origin, current });
  async function run(action: () => Promise<void>) {
    if (!current() || lock.current) return;
    lock.current = true;
    setBusy(true);
    setFailure(null);
    setAttached('');
    try { await action(); }
    catch (error) {
      if (current()) setFailure(error instanceof CrmError ? error : new CrmError('WEB_CRM_NETWORK_ERROR'));
    } finally {
      lock.current = false;
      if (current()) setBusy(false);
    }
  }
  function choose(row: Review | null) {
    setSelected(row);
    setContactId('');
    setVerified(null);
    setFailure(null);
    setAttached('');
  }
  function list(next?: string) {
    void run(async () => {
      choose(null);
      if (!next) { setRows(null); setCursor(null); }
      const { data } = await api().listEventReviews(next);
      if (!current()) return;
      setRows(previous => next ? [...(previous ?? []), ...data.items] : data.items);
      setCursor(data.nextCursor);
    });
  }
  function inspect() {
    void run(async () => {
      setVerified(null);
      const { data, etag } = await api().getContact(contactId);
      if (!current()) return;
      if (!etag || data.id.toLowerCase() !== contactId.toLowerCase()) throw new CrmError('WEB_CRM_CONTRACT_INVALID');
      setVerified({ id: data.id, name: data.displayName, etag });
    });
  }
  function attach() {
    if (!selected || !verified) return;
    void run(async () => {
      setVerified(null);
      await api().attachEvent(selected.inboxId, verified.id, verified.etag);
      if (!current()) return;
      setRows(previous => previous?.filter(row => row.inboxId !== selected.inboxId) ?? []);
      choose(null);
      setAttached(verified.id);
    });
  }
  return <section aria-label="Duyệt sự kiện"><h3>Sự kiện chờ gắn vào liên hệ</h3>
    <button disabled={busy} onClick={() => list()}>Tải sự kiện chờ duyệt</button>
    {rows && (rows.length ? <ul>{rows.map(row => <li key={row.inboxId}>
      <span>{row.source}</span> · <span>{row.type}</span> · <time>{row.occurredAt}</time> · Kết nối {row.connectionId} · Sự kiện {row.inboxId}{' '}
      <button disabled={busy} aria-label={'Duyệt sự kiện ' + row.type + ' ' + row.inboxId} onClick={() => choose(row)}>Duyệt sự kiện</button>
    </li>)}</ul> : <p>Không có sự kiện chờ duyệt.</p>)}
    {cursor && <button disabled={busy} onClick={() => list(cursor)}>Tải thêm sự kiện</button>}
    {selected && <fieldset disabled={busy}><legend>Gắn sự kiện {selected.inboxId}</legend>
      {selected.candidate ? <p>Liên hệ gợi ý <Link to="/app/contacts/$contactId" params={{ contactId: selected.candidate.contactId }}>{selected.candidate.contactId}</Link>{' '}
        <button onClick={() => { setContactId(selected.candidate!.contactId); setVerified(null); }}>Chọn liên hệ gợi ý</button></p> : <p>Chưa có liên hệ gợi ý.</p>}
      <label>ID liên hệ hiện có <input value={contactId} onChange={e => { setContactId(e.target.value); setVerified(null); }} /></label>
      <button disabled={!contactIdPattern.test(contactId)} onClick={inspect}>Kiểm tra liên hệ</button>
      {verified && <p><Link to="/app/contacts/$contactId" params={{ contactId: verified.id }}>{verified.name}</Link> · {verified.etag}</p>}
      <button disabled={!verified} onClick={attach}>Xác nhận gắn sự kiện</button>
    </fieldset>}
    {attached && <p role="status"><span>Đã gắn sự kiện.</span> <Link to="/app/contacts/$contactId" params={{ contactId: attached }}>Mở liên hệ</Link></p>}
    {failure && <p role="alert">{failure.status === 403 ? 'Bạn không có quyền duyệt sự kiện.' :
      failure.status === 412 ? 'Dữ liệu đã thay đổi. Kiểm tra lại liên hệ trước khi xác nhận.' :
      failure.status === 409 ? 'Sự kiện đã được gắn. Tải lại danh sách để đối soát.' :
      failure.status === 503 ? 'Dịch vụ duyệt sự kiện tạm thời không khả dụng.' : 'Không thể hoàn tất thao tác duyệt sự kiện.'}
      {' '}{failure.reasonToken} · Mã đối soát: {failure.correlationId}</p>}
  </section>;
}
