// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { ConnectionEditor } from './ConnectionsPage';

const id = '10000000-0000-4000-8000-000000000001';
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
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
it('blocks credential writes when CRM is not served over HTTPS', async () => {
  vi.stubGlobal('fetch', vi.fn(async (_url: string, options: RequestInit) => options.method === 'POST'
    ? Response.json({ id, name: 'LMS', baseUrl: 'https://lms.example', state: 'draft', version: 1 }, { status: 201 })
    : Response.json({ items: [] }, { headers: { ETag: '"v1"' } })));
  render(<ConnectionEditor tenantId={id} token="synthetic" signal={new AbortController().signal} current={() => true} secure={false} invalidate={() => {}} denyMembership={() => {}} />);
  fireEvent.change(screen.getByLabelText('Tên kết nối'), { target: { value: 'LMS' } });
  fireEvent.change(screen.getByLabelText('Base URL HTTPS'), { target: { value: 'https://lms.example' } });
  fireEvent.click(screen.getByRole('button', { name: 'Tạo bản nháp' }));
  expect((await screen.findByRole('button', { name: 'Lưu API key' }) as HTMLButtonElement).disabled).toBe(true);
});
