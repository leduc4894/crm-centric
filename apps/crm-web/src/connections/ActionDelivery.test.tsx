// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { ActionDelivery } from './ActionDelivery';
const tenant = '11111111-1111-4111-a111-111111111111';
const action = '22222222-2222-4222-a222-222222222222';
const scope = { secure: true, tenantId: tenant, token: 'fixture-token', signal: new AbortController().signal, current: () => true, invalidate() {}, denyMembership() {} };
const item = { actionId: action, state: 'outcome_unknown', attemptCount: 1, reasonToken: 'DIRECT_ACTION_OUTCOME_UNKNOWN', correlationId: tenant, payload: 'hidden-payload' };
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('lists safe statuses and requires explicit verified outcome with version and idempotency', async () => {
  const requests: Request[] = [];
  vi.stubGlobal('fetch', async (r: Request) => {
    requests.push(r);
    if (r.method === 'POST') return Response.json({ ...item, state: 'succeeded' }, { headers: { ETag: '"v2"' } });
    if (r.url.endsWith(action)) return Response.json(item, { headers: { ETag: '"v1"' } });
    return Response.json({ items: [item], nextCursor: null });
  });
  render(<ActionDelivery scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Đối soát ' + action }));
  await screen.findByText(/Kết quả chưa xác định/);
  expect(document.body.textContent).not.toContain('hidden-payload');
  expect(screen.queryByRole('button', { name: /thử lại/i })).toBeNull();
  fireEvent.change(screen.getByLabelText('Lý do đã xác minh'), { target: { value: 'Đã kiểm tra với ứng dụng nhận' } });
  fireEvent.click(screen.getByRole('button', { name: 'Xác nhận đã áp dụng' }));
  await screen.findByText('Đã ghi kết quả đối soát.');
  const post = requests.find(r => r.method === 'POST')!;
  expect(post.headers.get('If-Match')).toBe('"v1"');
  expect(post.headers.get('Idempotency-Key')).toMatch(/^[0-9a-f-]{36}$/i);
  expect(post.headers.get('X-Tenant-Id')).toBe(tenant);
  expect(await post.clone().json()).toEqual({ outcome: 'confirmed_success', reason: 'Đã kiểm tra với ứng dụng nhận' });
});
it('requires fresh inspection after a stale response', async () => {
  vi.stubGlobal('fetch', async (r: Request) => r.method === 'POST' ? Response.json({reasonToken:'VERSION_CONFLICT',correlationId:tenant},{status:412}) : r.url.endsWith(action) ? Response.json(item,{headers:{ETag:'"v1"'}}) : Response.json({items:[item],nextCursor:null}));
  render(<ActionDelivery scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Đối soát ' + action }));
  await screen.findByText(/Kết quả chưa xác định/);
  fireEvent.change(screen.getByLabelText('Lý do đã xác minh'), { target: { value: 'Đã xác minh' } });
  fireEvent.click(screen.getByRole('button', { name: 'Xác nhận đã áp dụng' }));
  expect((await screen.findByRole('alert')).textContent).toContain('Dữ liệu đã thay đổi');
  expect(screen.queryByRole('button', { name: 'Xác nhận đã áp dụng' })).toBeNull();
});
it('does not show a prior tenant response after switching tenants', async () => {
  let resolve!: (r: Response) => void;
  vi.stubGlobal('fetch', () => new Promise<Response>(r => { resolve = r; }));
  const view = render(<ActionDelivery key={tenant} scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  await vi.waitFor(() => expect(resolve).toBeTypeOf('function'));
  view.rerender(<ActionDelivery key={action} scope={{ ...scope, tenantId: action }} />);
  resolve(Response.json({items:[item],nextCursor:null}));
  await new Promise(r => setTimeout(r, 10));
  expect(screen.queryByText(item.actionId)).toBeNull();
});
it('displays authorization failure without exposing data', async () => {
  vi.stubGlobal('fetch', async () => Response.json({reasonToken:'INSUFFICIENT_SCOPE',correlationId:tenant},{status:403}));
  render(<ActionDelivery scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  expect((await screen.findByRole('alert')).textContent).toContain('không có quyền');
  expect(document.body.textContent).not.toContain('fixture-token');
});
it('reports refused rescheduling without a blind retry', async () => {
  let posts = 0;
  vi.stubGlobal('fetch', async (r: Request) => {
    if (r.method === 'POST') { posts++; expect((await r.json()).outcome).toBe('confirmed_not_applied'); return Response.json({reasonToken:'ACTION_RECONCILIATION_FENCING_REQUIRED',correlationId:tenant},{status:409}); }
    return r.url.endsWith(action) ? Response.json(item,{headers:{ETag:'"v1"'}}) : Response.json({items:[item],nextCursor:null});
  });
  render(<ActionDelivery scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Đối soát ' + action }));
  await screen.findByText(/Kết quả chưa xác định/);
  fireEvent.change(screen.getByLabelText('Lý do đã xác minh'), { target: { value: 'Đã xác minh' } });
  fireEvent.click(screen.getByRole('button', { name: 'Xác nhận chưa áp dụng' }));
  expect((await screen.findByRole('alert')).textContent).toContain('ACTION_RECONCILIATION_FENCING_REQUIRED');
  expect(posts).toBe(1);
  expect(screen.queryByRole('button', { name: 'Xác nhận chưa áp dụng' })).toBeNull();
});

it('fails closed when HTTPS is unavailable without sending credentials', async () => {
  const fetchMock = vi.fn(); vi.stubGlobal('fetch', fetchMock);
  render(<ActionDelivery scope={{ ...scope, secure: false }} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  const alert = await screen.findByRole('alert');
  expect(alert.textContent).toContain('WEB_CONNECTION_HTTPS_REQUIRED');
  expect(alert.textContent).toMatch(/Mã đối soát: [0-9a-f-]{36}/i);
  expect(fetchMock).not.toHaveBeenCalled();
  expect(document.body.textContent).not.toContain('fixture-token');
});
it('does not inspect or reconcile if the connection becomes insecure', async () => {
  const fetchMock = vi.fn(async (r: Request) => r.url.endsWith(action) ? Response.json(item,{headers:{ETag:'"v1"'}}) : Response.json({items:[item],nextCursor:null}));
  vi.stubGlobal('fetch', fetchMock);
  const view = render(<ActionDelivery scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải hành động gửi đi' }));
  await screen.findByRole('button', { name: 'Đối soát ' + action });
  view.rerender(<ActionDelivery scope={{ ...scope, secure: false }} />);
  fireEvent.click(screen.getByRole('button', { name: 'Đối soát ' + action }));
  expect((await screen.findByRole('alert')).textContent).toContain('WEB_CONNECTION_HTTPS_REQUIRED');
  expect(fetchMock).toHaveBeenCalledTimes(1);
  view.rerender(<ActionDelivery scope={scope} />);
  fireEvent.click(screen.getByRole('button', { name: 'Đối soát ' + action }));
  await screen.findByText(/Kết quả chưa xác định/);
  fireEvent.change(screen.getByLabelText('Lý do đã xác minh'), { target: { value: 'Lý do riêng tư' } });
  view.rerender(<ActionDelivery scope={{ ...scope, secure: false }} />);
  fireEvent.click(screen.getByRole('button', { name: 'Xác nhận đã áp dụng' }));
  expect((await screen.findByRole('alert')).textContent).toContain('WEB_CONNECTION_HTTPS_REQUIRED');
  expect(fetchMock).toHaveBeenCalledTimes(2);
  expect(document.body.textContent).not.toContain('Lý do riêng tư');
});
