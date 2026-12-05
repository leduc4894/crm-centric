// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { RouterContextProvider } from '@tanstack/react-router';
import type { ReactNode } from 'react';
import { createAppRouter } from '../router';
import { afterEach, expect, it, vi } from 'vitest';
import { ConnectionEditor } from './ConnectionsPage';

const router = createAppRouter();
function wrapper({ children }: { children: ReactNode }) {
  return <RouterContextProvider router={router}>{children}</RouterContextProvider>;
}
const inboxId = '11111111-1111-4111-a111-111111111111';
const contactId = '22222222-2222-4222-a222-222222222222';
const row = { inboxId, connectionId: contactId, state: 'review', source: 'LMS', type: 'course.finished', occurredAt: '2026-12-03T00:00:00Z', payload: 'hidden-body', email: 'hidden@example.test' };
const scope = { tenantId: inboxId, token: 'fixture', signal: new AbortController().signal, current: () => true, secure: true, invalidate() {}, denyMembership() {} };
const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
const page = () => Response.json({ items: [row], nextCursor: null });
const snapshot = (etag?: string) => Response.json({ id: contactId, displayName: 'Minh', version: 2, createdAt: row.occurredAt, updatedAt: row.occurredAt }, { headers: etag ? { ETag: etag } : {} });
async function open() {
  render(<ConnectionEditor {...scope} />, { wrapper });
  click('Tải sự kiện chờ duyệt');
  fireEvent.click(await screen.findByRole('button', { name: /Duyệt sự kiện/ }));
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('shows_pending_without_candidate', async () => {
  vi.stubGlobal('fetch', async () => page());
  await open();
  expect(screen.getByText('LMS')).toBeTruthy();
  expect(screen.getByText('course.finished')).toBeTruthy();
  expect(screen.getByText('Chưa có liên hệ gợi ý.')).toBeTruthy();
  expect(document.body.textContent).not.toMatch(/hidden-body|hidden@example/);
});
it('requires_explicit_contact_and_version', async () => {
  const post = vi.fn();
  vi.stubGlobal('fetch', async (r: Request) => r.method === 'POST' ? post() : r.url.includes('/contacts/') ? snapshot() : page());
  await open();
  const confirm = screen.getByRole('button', { name: 'Xác nhận gắn sự kiện' }) as HTMLButtonElement;
  expect(confirm.disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('ID liên hệ hiện có'), { target: { value: contactId } });
  click('Kiểm tra liên hệ');
  expect((await screen.findByRole('alert')).textContent).toContain('WEB_CRM_CONTRACT_INVALID');
  expect(confirm.disabled).toBe(true);
  expect(post).not.toHaveBeenCalled();
});
it('stale_conflict_keeps_selection_and_refreshes', async () => {
  let reads = 0;
  const posts: string[] = [];
  vi.stubGlobal('fetch', async (r: Request) => {
    if (r.url.includes('/contacts/')) return snapshot(++reads === 1 ? '"v21"' : '"v22"');
    if (r.method !== 'POST') return page();
    expect(await r.json()).toEqual({ contactId });
    expect(r.headers.get('X-Tenant-Id')).toBe(inboxId);
    posts.push(r.headers.get('If-Match')!);
    return posts.length === 1 ? Response.json({ reasonToken: 'VERSION_CONFLICT', correlationId: inboxId }, { status: 412 }) : Response.json({ inboxId, contactId, timelineEntryId: inboxId });
  });
  await open();
  fireEvent.change(screen.getByLabelText('ID liên hệ hiện có'), { target: { value: contactId } });
  click('Kiểm tra liên hệ');
  await screen.findByText('Minh');
  click('Xác nhận gắn sự kiện');
  expect((await screen.findByRole('alert')).textContent).toContain('VERSION_CONFLICT');
  expect((screen.getByLabelText('ID liên hệ hiện có') as HTMLInputElement).value).toBe(contactId);
  click('Kiểm tra liên hệ');
  await screen.findByText('Minh');
  expect(posts).toEqual(['"v21"']);
  click('Xác nhận gắn sự kiện');
  await screen.findByText('Đã gắn sự kiện.');
  expect(posts).toEqual(['"v21"', '"v22"']);
});
it('tenant_switch_discards_old_results', async () => {
  let resolve!: (r: Response) => void;
  vi.stubGlobal('fetch', () => new Promise<Response>(r => { resolve = r; }));
  const view = render(<ConnectionEditor {...scope} />, { wrapper });
  click('Tải sự kiện chờ duyệt');
  await waitFor(() => expect(resolve).toBeTypeOf('function'));
  view.rerender(<ConnectionEditor {...scope} tenantId={contactId} />);
  resolve(page());
  await new Promise(r => setTimeout(r, 10));
  expect(screen.queryByText('LMS')).toBeNull();
});
it.each([403, 503])('denied_or_unavailable_is_explained %s', async status => {
  vi.stubGlobal('fetch', async () => Response.json({ reasonToken: status === 403 ? 'INSUFFICIENT_SCOPE' : 'EVENT_REVIEW_UNAVAILABLE', correlationId: inboxId }, {status}));
  render(<ConnectionEditor {...scope} />, { wrapper });
  click('Tải sự kiện chờ duyệt');
  const message = (await screen.findByRole('alert')).textContent;
  expect(message).toContain(status === 403 ? 'quyền' : 'tạm thời');
  expect(message).toContain(inboxId);
});
it('loads the next page and requires explicit candidate selection and contact inspection', async () => {
  const second = { ...row, inboxId: contactId, type: 'next.event', candidate: { contactId, version: 7 } };
  vi.stubGlobal('fetch', async (r: Request) => {
    expect(r.method).toBe('GET');
    if (r.url.includes('/contacts/')) return snapshot('"v8"');
    return Response.json(new URL(r.url).searchParams.get('cursor') === 'next+page'
      ? { items: [second], nextCursor: null } : { items: [row], nextCursor: 'next+page' });
  });
  render(<ConnectionEditor {...scope} />, { wrapper });
  click('Tải sự kiện chờ duyệt');
  fireEvent.click(await screen.findByRole('button', { name: 'Tải thêm sự kiện' }));
  await screen.findByText('next.event');
  fireEvent.click(screen.getByRole('button', { name: 'Duyệt sự kiện next.event ' + contactId }));
  const input = screen.getByLabelText('ID liên hệ hiện có') as HTMLInputElement;
  expect(input.value).toBe('');
  click('Chọn liên hệ gợi ý');
  expect(input.value).toBe(contactId);
  expect((screen.getByRole('button', { name: 'Xác nhận gắn sự kiện' }) as HTMLButtonElement).disabled).toBe(true);
  click('Kiểm tra liên hệ');
  expect((await screen.findByText('Minh')).getAttribute('href')).toBe('/app/contacts/' + contactId);
});
