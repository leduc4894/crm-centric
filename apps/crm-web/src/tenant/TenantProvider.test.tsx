// @vitest-environment jsdom
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { AuthProvider } from '../auth/AuthProvider';
import type { AuthClient, AuthState } from '../auth/authClient';
import { TenantProvider, useTenant } from './TenantProvider';

const first = { id: '11111111-1111-4111-8111-111111111111', name: 'First', status: 'active' };
const suspended = { id: '22222222-2222-4222-8222-222222222222', name: 'Suspended', status: 'suspended' };
function fixture() {
  let state: AuthState = { status: 'authenticated', issuer: 'https://id.example/', subject: 'user-a' };
  let listener: (value: AuthState) => void = () => undefined;
  const client = { getSnapshot: () => state, subscribe: (l: typeof listener) => { listener = l; return () => undefined; }, getAccessToken: () => state.status === 'authenticated' ? 'synthetic' : null, login: async () => undefined, logout: async () => undefined, invalidate: () => { state = { status: 'anonymous' }; listener(state); } } as unknown as AuthClient;
  const change = (next: AuthState) => { state = next; listener(next); };
  return { client, change };
}
function Probe() { const tenant = useTenant(); return <><p>{tenant.status}</p><p>{tenant.selectedTenantId ?? 'none'}</p><p>{tenant.reasonToken}</p></>; }
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('automatically selects the verified organization', async () => {
  const f = fixture(); vi.stubGlobal('fetch', vi.fn(async () => Response.json(first)));
  render(<AuthProvider client={f.client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  expect(await screen.findByText(first.id)).toBeTruthy();
});
it('drops pending results after logout or identity change', async () => {
  let resolve!: (value: Response) => void; vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((r) => { resolve = r; })));
  const f = fixture(); render(<AuthProvider client={f.client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await waitFor(() => expect(resolve).toBeDefined()); act(() => f.change({ status: 'anonymous' }));
  await act(async () => resolve(Response.json(first)));
  expect(screen.queryByText(first.id)).toBeNull(); expect(screen.getByText('none')).toBeTruthy();
});
it('invalidates authentication on a 401', async () => {
  const f = fixture(); vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 401 })));
  render(<AuthProvider client={f.client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await waitFor(() => expect(f.client.getSnapshot().status).toBe('anonymous'));
});
it('never applies an old account response after switching to another account', async () => {
  const pending: ((value: Response) => void)[] = [];
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => pending.push(resolve))));
  const f = fixture(); render(<AuthProvider client={f.client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await waitFor(() => expect(pending).toHaveLength(1));
  act(() => f.change({ status: 'authenticated', issuer: 'https://id.example/', subject: 'user-b' }));
  await waitFor(() => expect(pending).toHaveLength(2));
  await act(async () => pending[1]!(Response.json({ ...first, id: suspended.id })));
  await act(async () => pending[0]!(Response.json(first)));
  expect(screen.queryByText(first.id)).toBeNull(); expect(screen.getByText('ready')).toBeTruthy();
});
it('rejects suspended organizations', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => Response.json(suspended)));
  const f = fixture(); render(<AuthProvider client={f.client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await screen.findByText('WEB_TENANT_CONTRACT_INVALID'); expect(screen.getByText('none')).toBeTruthy();
});
it('does not invalidate a newer account when an older request returns 401 before React is notified', async () => {
  let state: AuthState = { status: 'authenticated', issuer: 'https://id.example/', subject: 'a' };
  let resolve!: (value: Response) => void;
  const invalidate = vi.fn();
  const client = { getSnapshot: () => state, subscribe: () => () => undefined, getAccessToken: () => state.status === 'authenticated' ? state.subject : null, invalidate, login: async () => undefined, logout: async () => undefined } as unknown as AuthClient;
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((r) => { resolve = r; })));
  render(<AuthProvider client={client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await waitFor(() => expect(resolve).toBeDefined());
  state = { status: 'authenticated', issuer: 'https://id.example/', subject: 'b' };
  await act(async () => resolve(new Response('', { status: 401 })));
  expect(invalidate).not.toHaveBeenCalled();
});
it('does not invalidate a new session for the same identity when an old token receives 401', async () => {
  let token = 'first-token'; let resolve!: (value: Response) => void; const invalidate = vi.fn();
  const state = { status: 'authenticated', issuer: 'https://id.example/', subject: 'a' } as const;
  const client = { getSnapshot: () => state, subscribe: () => () => undefined, getAccessToken: () => token, invalidate, login: async () => undefined, logout: async () => undefined } as unknown as AuthClient;
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((r) => { resolve = r; })));
  render(<AuthProvider client={client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await waitFor(() => expect(resolve).toBeDefined()); token = 'new-token';
  await act(async () => resolve(new Response('', { status: 401 })));
  expect(invalidate).not.toHaveBeenCalled();
});

it('ignores an old 401 after a new login has reused the identity and token', async () => {
  let state: AuthState = { status: 'authenticated', issuer: 'https://id.example/', subject: 'a' };
  let release!: (value: Response) => void;
  const invalidate = vi.fn();
  const client = { getSnapshot: () => state, getAccessToken: () => 'synthetic', subscribe: () => () => undefined, invalidate } as unknown as AuthClient;
  vi.stubGlobal('fetch', () => new Promise<Response>(resolve => { release = resolve; }));
  render(<AuthProvider client={client}><TenantProvider><Probe /></TenantProvider></AuthProvider>);
  await waitFor(() => expect(release).toBeDefined());
  state = { ...state };
  await act(async () => release(new Response(null, { status: 401 })));
  expect(invalidate).not.toHaveBeenCalled();
});

it('rechecks a continuously open ready session and closes it on an unavailable lookup', async () => {
  vi.useFakeTimers();
  try {
    const fetcher = vi.fn().mockResolvedValueOnce(Response.json(first))
      .mockResolvedValueOnce(Response.json({ ...first, id: suspended.id }))
      .mockResolvedValueOnce(new Response(null, { status: 503 }));
    vi.stubGlobal('fetch', fetcher);
    const f = fixture();
    await act(async () => { render(<AuthProvider client={f.client}><TenantProvider><Probe /></TenantProvider></AuthProvider>); });
    expect(screen.getByText(first.id)).toBeTruthy();
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(screen.getByText(suspended.id)).toBeTruthy();
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(screen.getByText('none')).toBeTruthy();
    expect(screen.getByText('error')).toBeTruthy();
  } finally { vi.useRealTimers(); }
});
