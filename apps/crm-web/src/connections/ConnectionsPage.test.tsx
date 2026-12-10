// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { ConnectionEditor } from './ConnectionsPage';

const id = '10000000-0000-4000-8000-000000000001';
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('lists direct connections and opens the selected connection', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url === '/api/v1/integrations/connections') return Response.json({ items: [{ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }], nextCursor: null });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { headers: { ETag: '"v1"' } });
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
    if (_url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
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
    if (_url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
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
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST') { creates++; return Response.json({ id: creates === 1 ? id : second, name: creates === 1 ? 'A' : 'B', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 }); }
    if (url.includes(second)) return Response.json({ reasonToken: 'DIRECT_RESTORE_FENCE_REQUIRED', correlationId: id }, { status: 503 });
    return Response.json({ items: [{ slot: 'outbound-api-key', version: 1, status: 'active', keyId: null }] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  const create = async (name: string) => { fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: name } }); fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } }); fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' })); };
  await create('A'); await screen.findByText(/phiên bản 1/);
  await create('B'); await screen.findByText(/Credential đang tạm khóa/);
  expect(screen.queryByText(/phiên bản 1/)).toBeNull();
  expect((screen.getByRole('button', { name: 'Lưu API key' }) as HTMLButtonElement).disabled).toBe(true);
});
it.each([{ http: 200, status: 'active' }, { http: 202, status: 'invented' }, { http: 202, status: ['active'] }])('rejects an invalid credential operation response ($http, $status)', async ({ http, status }) => {
  vi.stubGlobal('fetch', vi.fn(async (_url: string, options: RequestInit) => {
    if (_url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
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
    if (_url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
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
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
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

it.each([{ state: 'active', label: 'đang hoạt động' }, { state: 'disabled', label: 'đã tắt' }])('opens and displays a $state connection', async ({ state, label }) => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url === '/api/v1/integrations/connections') return Response.json({ items: [{ id, name: 'LMS', baseUrl: 'https://lms.example', state, version: 2 }], nextCursor: null });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v2"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state, version: 2 }, { headers: { ETag: '"v2"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải danh sách kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Mở LMS' }));
  expect(await screen.findByText(new RegExp('Trạng thái: ' + label))).toBeTruthy();
});

it('uses the current ETag to activate and disable a connection', async () => {
  const matches: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections')
      return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/activate') || url.endsWith('/disable')) {
      matches.push((options.headers as Record<string, string>)['If-Match'] ?? '');
      const active = url.endsWith('/activate');
      return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: active ? 'active' : 'disabled', version: active ? 2 : 3 }, { headers: { ETag: active ? '"v2"' : '"v3"' } });
    }
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Kích hoạt kết nối' }));
  await screen.findByText(/Trạng thái: đang hoạt động/);
  fireEvent.click(screen.getByRole('button', { name: 'Tắt kết nối' }));
  await screen.findByText(/Trạng thái: đã tắt/);
  expect(matches).toEqual(['"v1"', '"v2"']);
});

it('fences further changes after an outdated activation version', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections')
      return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/activate')) return Response.json({ reasonToken: 'VERSION_CONFLICT', correlationId: id }, { status: 412 });
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  const button = await screen.findByRole('button', { name: 'Kích hoạt kết nối' });
  await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button);
  expect(await screen.findByText(/VERSION_CONFLICT/)).toBeTruthy();
  expect((button as HTMLButtonElement).disabled).toBe(true);
});

it('registers an inbound event and its email field on the selected connection', async () => {
  let catalogBody: unknown; let catalogMatch: string | undefined;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/event-catalog/1')) {
      catalogBody = JSON.parse(options.body as string); catalogMatch = (options.headers as Record<string, string>)['If-Match'];
      return Response.json(catalogBody, { status: 201, headers: { ETag: '"v2"' } });
    }
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  fireEvent.change(await screen.findByLabelText('Nguồn sự kiện'), { target: { value: 'lms' } });
  fireEvent.change(screen.getByLabelText('Loại sự kiện'), { target: { value: 'course.registered' } });
  fireEvent.change(screen.getByLabelText('Đường dẫn email trong dữ liệu'), { target: { value: '/email' } });
  fireEvent.click(screen.getByRole('button', { name: 'Lưu sự kiện' }));
  await waitFor(() => expect(catalogBody).toEqual({ source: 'lms', type: 'course.registered', schemaVersion: 1, emailPointer: '/email', dataSchema: { type: 'object' } }));
  expect(await screen.findByText(/Đã lưu sự kiện/)).toBeTruthy();
  expect(catalogMatch).toBe('"v1"');
});

it('registers a fixed outbound action with an email field', async () => {
  let actionBody: unknown; let actionMatch: string | undefined;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/action-catalog/1')) {
      actionBody = JSON.parse(options.body as string); actionMatch = (options.headers as Record<string, string>)['If-Match'];
      return Response.json(actionBody, { status: 201, headers: { ETag: '"v2"' } });
    }
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  fireEvent.change(await screen.findByLabelText('Phương thức hành động'), { target: { value: 'POST' } });
  fireEvent.change(screen.getByLabelText('Đường dẫn hành động'), { target: { value: '/api/enroll' } });
  fireEvent.change(screen.getByLabelText('Trường email của hành động'), { target: { value: '/email' } });
  fireEvent.click(screen.getByRole('button', { name: 'Lưu hành động' }));
  await waitFor(() => expect(actionBody).toEqual({ method: 'POST', path: '/api/enroll', schemaVersion: 1, emailPointer: '/email', inputSchema: { type: 'object' }, outputSchema: {} }));
  expect(await screen.findByText(/Đã lưu hành động/)).toBeTruthy();
  expect(actionMatch).toBe('"v1"');
});

it('uses the updated version when activating after saving an event', async () => {
  let activateMatch: string | undefined;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/event-catalog/1')) return Response.json(JSON.parse(options.body as string), { status: 201, headers: { ETag: '"v2"' } });
    if (url.endsWith('/activate')) {
      activateMatch = (options.headers as Record<string, string>)['If-Match'];
      return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'active', version: 3 }, { headers: { ETag: '"v3"' } });
    }
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  fireEvent.change(await screen.findByLabelText('Nguồn sự kiện'), { target: { value: 'lms' } });
  fireEvent.change(screen.getByLabelText('Loại sự kiện'), { target: { value: 'course.registered' } });
  fireEvent.click(screen.getByRole('button', { name: 'Lưu sự kiện' }));
  await screen.findByText(/Đã lưu sự kiện/);
  fireEvent.click(screen.getByRole('button', { name: 'Kích hoạt kết nối' }));
  await screen.findByText(/Trạng thái: đang hoạt động/);
  expect(activateMatch).toBe('"v2"');
});

it('explains what configuration is needed before activation', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/activate')) return Response.json({ reasonToken: 'DIRECT_CONNECTION_INCOMPLETE', correlationId: id }, { status: 409 });
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  const button = await screen.findByRole('button', { name: 'Kích hoạt kết nối' });
  await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button);
  expect(await screen.findByText(/Cần lưu credential và ít nhất một sự kiện hoặc hành động phù hợp/)).toBeTruthy();
});

it('explains when activation is temporarily disabled for client compatibility', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/activate')) return Response.json({ reasonToken: 'DIRECT_LIFECYCLE_DISABLED', correlationId: id }, { status: 503 });
    return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  const button = await screen.findByRole('button', { name: 'Kích hoạt kết nối' });
  await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button);
  expect(await screen.findByText(/Kích hoạt đang tạm khóa để nâng cấp các ứng dụng sử dụng CRM/)).toBeTruthy();
});

it('reloads current connection state when selecting a stale list entry', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url === '/api/v1/integrations/connections') return Response.json({ items: [{ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }], nextCursor: null });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v2"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'active', version: 2 }, { headers: { ETag: '"v2"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.click(screen.getByRole('button', { name: 'Tải danh sách kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Mở LMS' }));
  expect(await screen.findByText(/Trạng thái: đang hoạt động/)).toBeTruthy();
});

it('does not permit credential probing when the connection is disabled', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url.endsWith('/credentials')) return Response.json({ items: [{ slot: 'outbound-api-key', version: 2, status: 'active', keyId: null }] }, { headers: { ETag: '"v2"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 2 }, { headers: { ETag: '"v2"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } });
  fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  await screen.findByText(/phiên bản 2/);
  expect((screen.getByRole('button', { name: 'Kiểm tra API key' }) as HTMLButtonElement).disabled).toBe(true);
});

it('reloads state after a version conflict before allowing another transition', async () => {
  let conflicted = false;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (url.endsWith('/activate')) { conflicted = true; return Response.json({ reasonToken: 'VERSION_CONFLICT', correlationId: id }, { status: 412 }); }
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: conflicted ? '"v2"' : '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'active', version: 2 }, { headers: { ETag: '"v2"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  const button = await screen.findByRole('button', { name: 'Kích hoạt kết nối' });
  await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button);
  await screen.findByText(/VERSION_CONFLICT/);
  fireEvent.click(screen.getByRole('button', { name: 'Tải lại credential' }));
  expect(await screen.findByRole('button', { name: 'Tắt kết nối' })).toBeTruthy();
  expect(screen.queryByText(/Kết quả chưa chắc chắn/)).toBeNull();
});

it('refreshes connection state after a credential write races with disable', async () => {
  let written = false;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (options.method === 'POST' && url === '/api/v1/integrations/connections') return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 });
    if (options.method === 'PUT') { written = true; return Response.json({ id, status: 'active' }, { status: 202 }); }
    if (url.endsWith('/credentials')) return Response.json({ items: [{ slot: 'outbound-api-key', version: 1, status: 'active', keyId: null }] }, { headers: { ETag: written ? '"v3"' : '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: written ? 'disabled' : 'draft', version: written ? 3 : 1 }, { headers: { ETag: written ? '"v3"' : '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  const input = await screen.findByLabelText('API key');
  await waitFor(() => expect((screen.getByRole('button', { name: 'Đổi API key' }) as HTMLButtonElement).disabled).toBe(false));
  fireEvent.change(input, { target: { value: 'new-key' } });
  fireEvent.click(screen.getByRole('button', { name: 'Đổi API key' }));
  expect(await screen.findByText(/Trạng thái: đã tắt/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Kiểm tra API key' }) as HTMLButtonElement).disabled).toBe(true);
});

it('rejects inconsistent connection and credential versions while loading', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v3"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'active', version: 2 }, { headers: { ETag: '"v2"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } });
  fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  expect(await screen.findByText(/VERSION_CONFLICT/)).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Tắt kết nối' })).toBeNull();
});

it('keeps activation disabled while retirement status is unavailable', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return new Promise<Response>(() => {});
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 1 }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } });
  fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  expect((await screen.findByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(true);
});

it('confirms permanent retirement and keeps retired controls disabled after reload', async () => {
  let retired = false, posts = 0;
  const fetcher = vi.fn(async (url: string, options: RequestInit) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: retired ? '2026-12-03T00:00:00Z' : null, version: retired ? 2 : 1 }, { headers: { ETag: retired ? '"v2"' : '"v1"' } });
    if (url.endsWith('/retire')) { posts++; expect((options.headers as Record<string, string>)['If-Match']).toBe('"v1"'); expect(options.body).toBeUndefined(); retired = true; return Response.json({ connectionId: id, retiredAt: '2026-12-03T00:00:00Z', version: 2 }, { headers: { ETag: '"v2"' } }); }
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: retired ? '"v2"' : '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: retired ? 2 : 1 }, { headers: { ETag: retired ? '"v2"' : '"v1"' } });
  });
  vi.stubGlobal('fetch', fetcher);
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Ngừng vĩnh viễn kết nối' }));
  expect(screen.getByText(/Không thể kích hoạt lại kết nối sau/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Hủy' })); expect(posts).toBe(0);
  fireEvent.click(screen.getByRole('button', { name: 'Ngừng vĩnh viễn kết nối' })); fireEvent.click(screen.getByRole('button', { name: 'Xác nhận ngừng vĩnh viễn' }));
  expect(await screen.findByText(/Đã ngừng vĩnh viễn; không thể kích hoạt lại/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Lưu sự kiện' }) as HTMLButtonElement).disabled).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: 'Tải lại credential' }));
  await waitFor(() => expect(fetcher.mock.calls.filter(([url]) => url.endsWith('/retirement')).length).toBe(2));
  expect(await screen.findByText(/Đã ngừng vĩnh viễn; không thể kích hoạt lại/)).toBeTruthy();
});

it.each([['DIRECT_CONNECTION_WORK_PENDING', 409, /Còn công việc đang chờ hoặc đang chạy/], ['FORBIDDEN', 403, /không có quyền quản trị/]])('explains retirement refusal %s', async (reasonToken, status, message) => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url.endsWith('/retire')) return Response.json({ reasonToken, correlationId: id }, { status });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 1 }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Ngừng vĩnh viễn kết nối' })); fireEvent.click(screen.getByRole('button', { name: 'Xác nhận ngừng vĩnh viễn' }));
  expect(await screen.findByText(message)).toBeTruthy();
});

it('refetches status after a retirement version conflict', async () => {
  let changed = false, reads = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) { reads++; return Response.json({ connectionId: id, retiredAt: changed ? '2026-12-03T00:00:00Z' : null, version: changed ? 2 : 1 }, { headers: { ETag: changed ? '"v2"' : '"v1"' } }); }
    if (url.endsWith('/retire')) { changed = true; return Response.json({ reasonToken: 'VERSION_CONFLICT', correlationId: id }, { status: 412 }); }
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: changed ? '"v2"' : '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: changed ? 2 : 1 }, { headers: { ETag: changed ? '"v2"' : '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Ngừng vĩnh viễn kết nối' })); fireEvent.click(screen.getByRole('button', { name: 'Xác nhận ngừng vĩnh viễn' }));
  expect(await screen.findByText(/VERSION_CONFLICT/)).toBeTruthy(); expect(reads).toBe(2);
  expect(screen.getByText(/Đã ngừng vĩnh viễn; không thể kích hoạt lại/)).toBeTruthy();
});

it('fails closed on status error and allows a retry', async () => {
  let failed = true;
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) return failed ? Response.json({ reasonToken: 'DIRECT_CONNECTION_UNAVAILABLE', correlationId: id }, { status: 503 }) : Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 1 }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  expect(await screen.findByText(/Không thể kiểm tra trạng thái ngừng vĩnh viễn/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(true);
  failed = false; fireEvent.click(screen.getByRole('button', { name: 'Tải lại credential' }));
  await waitFor(() => expect((screen.getByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(false));
});

it('ignores the old tenant retirement response after switching tenants', async () => {
  const tenant2 = '20000000-0000-4000-8000-000000000002';
  let finishOld: ((response: Response) => void) | undefined;
  vi.stubGlobal('fetch', vi.fn(async (url: string, options: RequestInit) => {
    const tenant = (options.headers as Record<string, string>)['X-Tenant-Id'];
    if (url.endsWith('/retirement') && tenant === id) return new Promise<Response>(resolve => { finishOld = resolve; });
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 1 }, { headers: { ETag: '"v1"' } });
  }));
  const old = new AbortController();
  const make = (tenant: string, signal: AbortSignal) => <ConnectionEditor key={tenant} tenantId={tenant} token="synthetic" signal={signal} current={() => !signal.aborted} secure invalidate={() => {}} denyMembership={() => {}} />;
  const view = render(make(id, old.signal));
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  await waitFor(() => expect(finishOld).toBeDefined()); old.abort(); view.rerender(make(tenant2, new AbortController().signal));
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  await screen.findByRole('button', { name: 'Ngừng vĩnh viễn kết nối' });
  finishOld!(Response.json({ connectionId: id, retiredAt: '2026-12-03T00:00:00Z', version: 2 }, { headers: { ETag: '"v2"' } }));
  await waitFor(() => expect(screen.queryByText(/Đã ngừng vĩnh viễn; không thể kích hoạt lại/)).toBeNull());
  expect((screen.getByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(false);
});

it('fails closed when the retirement status request times out', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retirement')) throw new DOMException('Timed out', 'TimeoutError');
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 1 }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  expect(await screen.findByText(/Không thể kiểm tra trạng thái ngừng vĩnh viễn/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Lưu API key' }) as HTMLButtonElement).disabled).toBe(true);
});

it.each([['connection', 404], ['credentials', 403]])('keeps controls disabled when retirement conflict reconciliation fails at %s', async (stage, status) => {
  let conflicted = false;
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/retire')) { conflicted = true; return Response.json({ reasonToken: 'VERSION_CONFLICT', correlationId: id }, { status: 412 }); }
    if (conflicted && ((stage === 'connection' && url.endsWith('/' + id)) || (stage === 'credentials' && url.endsWith('/credentials')))) return Response.json({ reasonToken: 'FORBIDDEN', correlationId: id }, { status });
    if (url.endsWith('/retirement')) return Response.json({ connectionId: id, retiredAt: null, version: 1 }, { headers: { ETag: '"v1"' } });
    if (url.endsWith('/credentials')) return Response.json({ items: [] }, { headers: { ETag: '"v1"' } });
    return Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'disabled', version: 1 }, { headers: { ETag: '"v1"' } });
  }));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('ID kết nối'), { target: { value: id } }); fireEvent.click(screen.getByRole('button', { name: 'Mở kết nối' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Ngừng vĩnh viễn kết nối' })); fireEvent.click(screen.getByRole('button', { name: 'Xác nhận ngừng vĩnh viễn' }));
  await screen.findByText(/FORBIDDEN/);
  expect((screen.getByRole('button', { name: 'Kích hoạt kết nối' }) as HTMLButtonElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Lưu sự kiện' }) as HTMLButtonElement).disabled).toBe(true);
});
