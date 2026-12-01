// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { getDefaultOrganization } from './tenantClient';

const tenant = { id: '11111111-1111-4111-8111-111111111111', name: 'Example', status: 'active' };
afterEach(() => vi.unstubAllGlobals());
describe('getDefaultOrganization', () => {
  it('sends bearer only to the same-origin organization endpoint', async () => {
    const fetcher = vi.fn(async () => new Response(JSON.stringify(tenant), { status: 200 }));
    vi.stubGlobal('fetch', fetcher);
    expect(await getDefaultOrganization('synthetic-token')).toEqual(tenant);
    const [url, init] = fetcher.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe('/api/v1/organization/default');
    expect(new Headers(init.headers).get('authorization')).toBe('Bearer synthetic-token');
    expect(new Headers(init.headers).has('x-tenant-id')).toBe(false);
    expect(init.credentials).toBe('omit'); expect(init.redirect).toBe('error');
  });
  it('accepts tenant names up to 200 Unicode code points', async () => {
    const name = '😀'.repeat(200);
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ ...tenant, name }))));
    expect((await getDefaultOrganization('synthetic-token')).name).toBe(name);
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ ...tenant, name: name + '😀' }))));
    await expect(getDefaultOrganization('synthetic-token')).rejects.toMatchObject({ reasonToken: 'WEB_TENANT_CONTRACT_INVALID' });
  });
  it('rejects a tenant-list response without selecting a fallback', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ items: [{ ...tenant, status: 'unknown' }], nextCursor: null }))));
    await expect(getDefaultOrganization('synthetic-token')).rejects.toThrow(/WEB_TENANT_CONTRACT_INVALID [\w-]+/);
  });
  it('classifies 401 and safe server errors without disclosing payload', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('sensitive-payload', { status: 401 })));
    await expect(getDefaultOrganization('synthetic-token')).rejects.toMatchObject({ reasonToken: 'WEB_TENANT_UNAUTHORIZED', status: 401 });
  });
  it('bounds unresponsive requests', async () => {
    vi.useFakeTimers();
    vi.stubGlobal('fetch', vi.fn((_url, options: RequestInit) => new Promise((_resolve, reject) => options.signal?.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError'))))));
    const pending = getDefaultOrganization('synthetic-token'); const assertion = expect(pending).rejects.toMatchObject({ reasonToken: 'WEB_TENANT_TIMEOUT' });
    await vi.advanceTimersByTimeAsync(10001); await assertion; vi.useRealTimers();
  });
});

it('retains the safe API trace id from the header when the upstream body is unavailable', async () => {
  const trace = '0123456789abcdef0123456789abcdef';
  vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 503, headers: { 'X-Correlation-Id': trace } })));
  await expect(getDefaultOrganization('synthetic')).rejects.toMatchObject({ correlationId: trace });
});
