import { useAuth } from '../auth/AuthProvider.tsx';
import { useTenant } from './TenantProvider.tsx';
export function TenantPicker() {
  const auth = useAuth(); const tenant = useTenant();
  if (auth.state.status === 'error') return <section aria-label="Account"><p role="alert">{auth.state.reasonToken} ({auth.state.correlationId})</p><button onClick={() => void auth.login().catch(() => undefined)}>Sign in</button></section>;
  if (auth.state.status === 'anonymous') return <section aria-label="Account"><button onClick={() => void auth.login().catch(() => undefined)}>Sign in</button></section>;
  return <section aria-label="Account"><button onClick={() => void auth.logout().catch(() => undefined)}>Sign out</button>
    {tenant.status === 'loading' && <p role="status">Loading organization…</p>}
    {tenant.status === 'error' && <>
      <p role="alert">{tenant.reasonToken === 'TENANT_ACCESS_DENIED'
        ? 'You do not have access to this organization. Contact your administrator.'
        : 'Unable to load your organization. Contact your administrator if this persists.'} {tenant.reasonToken} ({tenant.correlationId})</p>
      {tenant.reasonToken !== 'TENANT_ACCESS_DENIED' && <button onClick={tenant.retry}>Retry</button>}
    </>}
  </section>;
}
