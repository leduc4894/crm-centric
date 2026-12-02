// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { ConnectionEditor } from './ConnectionsPage';

const id = '10000000-0000-4000-8000-000000000001';
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('lists direct connections and opens the selected connection', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url === '/api/v1/integrations/connections') return Response.json({ items: [{ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }], nextCursor: null });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải danh sách kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Mở LMS' }));
  expect(await screen.findByLabelText('API key')).toBeTruthy();
});
it('creates a draft and clears a masked credential immediately after submission', async () => {
  let finish: ((value: Response) => void) | undefined;
  let write: RequestInit | undefined;
  vi.stubGlobal('fetch', vi.fn(async (_url: string, options: RequestInit) => {
    if (options.method === 'POST') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201, headers: { ETag: '"v1"' } });
    if (options.method === 'GET') return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    write = options; return new Promise<Response>(resolve => { finish = resolve; });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  await screen.findByText('LMS');
  const secret = await screen.findByLabelText('API key');
  expect(secret.getAttribute('type')).toBe('password');
  fireEvent.change(secret, { target: { value: 'secret-key' } });
  fireEvent.click(screen.getByRole('button', { name: 'Lưu API key' }));
  expect((secret as HTMLInputElement).value).toBe('');
  await waitFor(() => expect(finish).toBeDefined());
  expect((write!.headers as Record<string, string>)['If-Match']).toBe('"v1"');
  expect((write!.headers as Record<string, string>)['Idempotency-Key']).toMatch(/^[0-9a-f-]{36}$/);
  expect(JSON.parse(write!.body as string)).toEqual({ slot: 'outbound-api-key', value: 'secret-key' });
  finish!(Response.json({ id, status: 'active' }, { status: 202 }));
});
it('explains the restore fence and never claims credential activation', async () => {
  vi.stubGlobal('fetch', vi.fn(async (_url: string, options: RequestInit) => {
    if (options.method === 'POST') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    return Response.json({ reasonToken: 'DIRECT_RESTORE_FENCE_REQUIRED', correlationId: id }, { status: 503 });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  expect((await screen.findByText(/Credential đang tạm khóa/)).textContent).toContain(id);
  expect(screen.queryByText(/Trạng thái: active/)).toBeNull();
});
it('ignores an old session response and does not invalidate the new session', async () => {
  let finish: ((value: Response) => void) | undefined;
  vi.stubGlobal('fetch', () => new Promise<Response>(resolve => { finish = resolve; }));
  const controller = new AbortController(), invalidate = vi.fn();
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={controller.signal} current={() => !controller.signal.aborted} secure invalidate={invalidate} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  controller.abort(); finish!(new Response(null, { status: 401 }));
  await waitFor(() => expect(invalidate).not.toHaveBeenCalled());
  expect(screen.queryByRole('alert')).toBeNull();
});
it('never sends authenticated requests when the page is HTTP', async () => {
  const fetcher = vi.fn(); vi.stubGlobal('fetch', fetcher);
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure={false} invalidate={() => {}} denyMembership={() => {}} />);
  expect(screen.getByText(/Cần truy cập CRM qua HTTPS/)).toBeTruthy();
  expect(fetcher).not.toHaveBeenCalled();
  expect(screen.queryByRole('button', { name: 'Tạo bản nháp' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Mở kết nối' })).toBeNull();
  expect(screen.queryByRole('button', { name: /Kiểm tra API key/ })).toBeNull();
});
it('clears the previous connection credentials before a new draft refresh fails', async () => {
  const second = '20000000-0000-4000-8000-000000000002'; let creates = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (options.method === 'POST') { creates++; return Response.json({ id: creates === 1 ? id : second, name: creates === 1 ? 'A' : 'B', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 }); }
    if (url.includes(second)) return Response.json({ reasonToken: 'DIRECT_RESTORE_FENCE_REQUIRED', correlationId: id }, { status: 503 });
    return Response.json({ items: [{ slot: 'outbound-api-key', version: 3, status: 'active', keyId: null }] }, { headers: { ETag: '"v3"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  const create = async (name: string) => { fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: name } }); fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } }); fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' })); };
  await create('A'); await screen.findByText(/phiên bản 3/);
  await create('B'); await screen.findByText(/Credential đang tạm khóa/);
  expect(screen.queryByText(/phiên bản 3/)).toBeNull();
  expect((screen.getByRole('button', { name: 'Lưu API key' }) as HTMLButtonElement).disabled).toBe(true);
});
it.each([{ http: 200, status: 'active' }, { http: 202, status: 'invented' }, { http: 202, status: ['active'] }])('rejects an invalid credential operation response ($http, $status)', async ({ http, status }) => {
  vi.stubGlobal('fetch', vi.fn(async (_url: string, options: RequestInit) => {
    if (options.method === 'POST') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (options.method === 'GET') return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, status }, { status: http });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  fireEvent.change(await screen.findByLabelText('API key'), { target: { value: 'key' } });
  fireEvent.click(screen.getByRole('button', { name: 'Lưu API key' }));
  expect(await screen.findByText(/WEB_CONNECTION_CONTRACT_INVALID/)).toBeTruthy();
  expect(screen.queryByText(/Thao tác: active/)).toBeNull();
});

it('rejects a credential metadata status that is not a string', async () => {
  vi.stubGlobal('fetch', vi.fn(async (_url: string, options: RequestInit) => {
    if (options.method === 'POST') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    return Response.json({ items: [{ slot: 'outbound-api-key', version: 1, status: ['active'], keyId: null }] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  expect(await screen.findByText(/WEB_CONNECTION_CONTRACT_INVALID/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Lưu API key' }) as HTMLButtonElement).disabled).toBe(true);
});

it('rejects a connection test status that is not a string', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (options.method === 'POST' && url === '/api/v1/integrations/connections') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (options.method === 'POST') return Response.json({ status: ['ready'], reasonToken: 'TEST_READY', correlationId: id });
    return Response.json({ items: [{ slot: 'outbound-api-key', version: 1, status: 'active', keyId: null }] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  await screen.findByText(/phiên bản 1/);
  fireEvent.click(screen.getByRole('button', { name: 'Kiểm tra API key' }));
  expect(await screen.findByText(/WEB_CONNECTION_CONTRACT_INVALID/)).toBeTruthy();
});
