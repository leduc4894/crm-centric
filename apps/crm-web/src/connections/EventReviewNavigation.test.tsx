// @vitest-environment jsdom
// @vitest-environment-options {"url":"https://crm.example/"}
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { createMemoryHistory, RouterProvider } from '@tanstack/react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { AuthProvider } from '../auth/AuthProvider';
import { AuthClient } from '../auth/authClient';
import { createAppRouter } from '../router';

const tenantId = '11111111-1111-4111-a111-111111111111';
const contactId = '22222222-2222-4222-a222-222222222222';
const inboxId = '33333333-3333-4333-a333-333333333333';
const date = '2026-12-03T00:00:00Z';
afterEach(() => { cleanup(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });
it.each(['candidate', 'inspected', 'receipt'])('opens the %s contact link in the current authenticated session', async source => {
  const client = new AuthClient({ issuer: 'https://id.example', clientId: 'web', callbackUrl: location.origin + '/auth/callback', logoutUrl: location.origin + '/', allowLocalHttp: false });
  vi.spyOn(client, 'getSnapshot').mockReturnValue({ status: 'authenticated', issuer: 'https://id.example', subject: 'operator' });
  vi.spyOn(client, 'getAccessToken').mockReturnValue('fixture');
  vi.spyOn(window, 'scrollTo').mockImplementation(() => {});
  const detailAuth: string[] = [];
  vi.stubGlobal('fetch', async (input: Request | string) => {
    const path = new URL(typeof input === 'string' ? input : input.url, location.origin).pathname;
    if (path.endsWith('/organization/default')) return Response.json({ id: tenantId, name: 'Example', status: 'active' });
    if (path.endsWith('/event-reviews')) return Response.json({ items: [{ inboxId, connectionId: tenantId, source: 'LMS', type: 'course.finished', occurredAt: date, state: 'review', candidate: { contactId, version: 1 } }], nextCursor: null });
    if (path.endsWith('/attach')) return Response.json({ inboxId, contactId, timelineEntryId: inboxId });
    if (input instanceof Request && path.endsWith('/contacts/' + contactId)) {
      expect(input.headers.get('X-Tenant-Id')).toBe(tenantId);
      detailAuth.push(input.headers.get('Authorization') ?? '');
      return Response.json({ id: contactId, displayName: 'Minh', version: 1, createdAt: date, updatedAt: date }, { headers: { ETag: '"v1"' } });
    }
    return Response.json({ items: [], nextCursor: null });
  });
  const history = createMemoryHistory({ initialEntries: ['/app/connections'] });
  render(<AuthProvider client={client}><RouterProvider router={createAppRouter(history)} /></AuthProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Tải sự kiện chờ duyệt' }));
  fireEvent.click(await screen.findByRole('button', { name: /Duyệt sự kiện/ }));
  if (source !== 'candidate') {
    fireEvent.click(screen.getByRole('button', { name: 'Chọn liên hệ gợi ý' }));
    fireEvent.click(screen.getByRole('button', { name: 'Kiểm tra liên hệ' }));
    await screen.findByRole('link', { name: 'Minh' });
  }
  if (source === 'receipt') fireEvent.click(screen.getByRole('button', { name: 'Xác nhận gắn sự kiện' }));
  const label = source === 'candidate' ? contactId : source === 'inspected' ? 'Minh' : 'Mở liên hệ';
  detailAuth.length = 0;
  fireEvent.click(await screen.findByRole('link', { name: label }));
  expect(await screen.findByRole('heading', { name: 'Minh' })).toBeTruthy();
  expect(history.location.pathname).toBe('/app/contacts/' + contactId);
  expect(detailAuth).toContain('Bearer fixture');
});
