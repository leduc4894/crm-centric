import type { components } from '@crm-centric/crm-client';

type Organization = components['schemas']['DefaultOrganization'];
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export class TenantError extends Error {
  constructor(readonly reasonToken: string, readonly status?: number, readonly correlationId: string = crypto.randomUUID()) {
    super(`${reasonToken} ${correlationId}`);
    this.name = 'TenantError';
  }
}

function validOrganization(value: unknown): value is Organization {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return false;
  const item = value as Record<string, unknown>;
  return Object.keys(item).every(key => ['id', 'name', 'status'].includes(key)) &&
    typeof item.id === 'string' && uuid.test(item.id) && item.status === 'active' &&
    typeof item.name === 'string' && item.name.length > 0 && [...item.name].length <= 200;
}

async function problem(response: Response) {
  const payload: unknown = await response.json().catch(() => null);
  const body = payload && typeof payload === 'object' ? payload as Record<string, unknown> : {};
  const id = [body.correlationId, response.headers.get('X-Correlation-Id')].find(
    (value): value is string => typeof value === 'string' && (uuid.test(value) || /^[0-9a-f]{32}$/i.test(value))
  );
  let reason = 'WEB_TENANT_API_ERROR';
  if (response.status === 401) reason = 'WEB_TENANT_UNAUTHORIZED';
  if (response.status === 403) reason = 'TENANT_ACCESS_DENIED';
  if (response.status === 503 && (body.reasonToken === 'DEFAULT_ORGANIZATION_CONFIGURATION_INVALID' || body.reasonToken === 'IDENTITY_STORE_UNAVAILABLE')) reason = body.reasonToken;
  return new TenantError(reason, response.status, id);
}

export async function getDefaultOrganization(accessToken: string, signal?: AbortSignal): Promise<Organization> {
  if (!accessToken) throw new TenantError('WEB_TENANT_UNAUTHORIZED', 401);
  const controller = new AbortController();
  let timedOut = false;
  const abort = () => controller.abort();
  signal?.throwIfAborted();
  signal?.addEventListener('abort', abort, { once: true });
  const timer = setTimeout(() => { timedOut = true; controller.abort(); }, 10_000);
  try {
    const response = await fetch('/api/v1/organization/default', {
      method: 'GET', headers: { Authorization: `Bearer ${accessToken}`, Accept: 'application/json' },
      credentials: 'omit', redirect: 'error', cache: 'no-store', signal: controller.signal
    });
    if (!response.ok) throw await problem(response);
    const value: unknown = await response.json().catch(() => null);
    if (response.status !== 200 || !validOrganization(value)) throw new TenantError('WEB_TENANT_CONTRACT_INVALID');
    return value;
  } catch (error) {
    if (timedOut) throw new TenantError('WEB_TENANT_TIMEOUT');
    signal?.throwIfAborted();
    if (error instanceof TenantError) throw error;
    throw new TenantError('WEB_TENANT_NETWORK_ERROR');
  } finally { clearTimeout(timer); signal?.removeEventListener('abort', abort); }
}
