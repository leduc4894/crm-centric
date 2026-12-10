// @vitest-environment jsdom
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { TenantPicker } from './TenantPicker';
import { AuthProvider } from '../auth/AuthProvider';
import { TenantProvider } from './TenantProvider';
import type { AuthClient } from '../auth/authClient';
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const organization = { id: '11111111-1111-4111-8111-111111111111', name: 'Example', status: 'active' };
function mount() {
  const state = { status: 'authenticated', issuer: 'https://issuer/', subject: 'a' } as const;
  const client = { getSnapshot: () => state, subscribe: () => () => undefined, getAccessToken: () => 'synthetic', login: vi.fn(), logout: vi.fn(async () => undefined) };
  render(<AuthProvider client={client as unknown as AuthClient}><TenantProvider><TenantPicker /></TenantProvider></AuthProvider>);
  return client;
}
it('explains denied membership without showing a selector', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({ reasonToken: 'TENANT_ACCESS_DENIED', correlationId: organization.id }, { status: 403 })));
  const client = mount();
  expect(screen.getByRole('status')).toBeTruthy();
  const alert = await screen.findByRole('alert');
  expect(alert.textContent).toMatch(/access|quyền/i);
  expect(alert.textContent).toContain(organization.id);
  expect(screen.queryByText(/choose a tenant/i)).toBeNull();
  screen.getByRole('button', { name: /sign out/i }).click();
  expect(client.logout).toHaveBeenCalledOnce();
});
it.each(['unavailable', 'offline'])('retries a failed lookup (%s)', async (failure) => {
  const fetcher = vi.fn();
  if (failure === 'offline') fetcher.mockRejectedValueOnce(new TypeError('offline'));
  else fetcher.mockResolvedValueOnce(Response.json({reasonToken: 'DEFAULT_ORGANIZATION_CONFIGURATION_INVALID', correlationId: organization.id}, {status: 503}));
  fetcher.mockResolvedValueOnce(Response.json(organization));
  vi.stubGlobal('fetch', fetcher); mount();
  const alert = await screen.findByRole('alert');
  if (failure === 'unavailable') expect(alert.textContent).toContain('DEFAULT_ORGANIZATION_CONFIGURATION_INVALID');
  screen.getByRole('button', { name: /retry/i }).click();
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(2));
  expect(screen.queryByRole('alert')).toBeNull();
  expect(screen.queryByRole('button', { name: organization.name })).toBeNull();
});

it('keeps sign-in available while anonymous without requesting an organization', () => {
  const login = vi.fn(async () => undefined);
  const client = { getSnapshot: () => ({ status: 'anonymous' }), subscribe: () => () => undefined, login };
  const fetcher = vi.fn(); vi.stubGlobal('fetch', fetcher);
  render(<AuthProvider client={client as unknown as AuthClient}><TenantProvider><TenantPicker /></TenantProvider></AuthProvider>);
  screen.getByRole('button', { name: 'Sign in' }).click();
  expect(login).toHaveBeenCalledOnce();
  expect(fetcher).not.toHaveBeenCalled();
});
