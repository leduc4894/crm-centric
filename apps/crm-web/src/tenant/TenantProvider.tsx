import { createContext, useCallback, useContext, useLayoutEffect, useState, type ReactNode } from 'react';
import { useAuth, useAuthClient } from '../auth/AuthProvider.tsx';
import { getDefaultOrganization, TenantError } from './tenantClient.ts';

interface Selection {
  status: 'anonymous' | 'loading' | 'ready' | 'error';
  selectedTenantId: string | null;
  reasonToken: string | null;
  correlationId: string | null;
}
interface TenantContextValue extends Selection { identity: string | null; retry(): void; denyMembership(correlationId: string): void }
const Context = createContext<TenantContextValue | null>(null);
const empty = (status: Selection['status']): Selection => ({ status, selectedTenantId: null, reasonToken: null, correlationId: null });
export function useTenant(): TenantContextValue {
  const value = useContext(Context);
  if (!value) throw new Error(`WEB_TENANT_CONTEXT_MISSING ${crypto.randomUUID()}`);
  return value;
}

export function TenantProvider({ children }: { children: ReactNode }) {
  const { state } = useAuth();
  const client = useAuthClient();
  const identity = state.status === 'authenticated' ? JSON.stringify([state.issuer, state.subject]) : null;
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<{ state: typeof state; client: typeof client; attempt: number; selection: Selection } | null>(null);
  const selection = result?.state === state && result.client === client && result.attempt === attempt
    ? result.selection : empty(identity ? 'loading' : 'anonymous');
  const { status, selectedTenantId } = selection;
  useLayoutEffect(() => {
    if (!client || state.status !== 'authenticated' || status === 'error') return;
    const controller = new AbortController();
    const token = client.getAccessToken();
    if (!token) { client.invalidate(); return; }
    const current = () => {
      const live = client.getSnapshot();
      return !controller.signal.aborted && live === state && client.getAccessToken() === token;
    };
    let running = false;
    const verify = async () => {
      if (running || !current()) return;
      running = true;
      try {
        const organization = await getDefaultOrganization(token, controller.signal);
        if (!current()) return;
        setResult(previous => {
          if (status === 'ready' && (previous?.selection.status !== 'ready' ||
            previous.selection.selectedTenantId === organization.id)) return previous;
          return { state, client, attempt, selection: { ...empty('ready'), selectedTenantId: organization.id } };
        });
      } catch (error) {
        if (!current()) return;
        const failure = error instanceof TenantError ? error : new TenantError('WEB_TENANT_NETWORK_ERROR');
        if (failure.status === 401) { client.invalidate(failure.correlationId); return; }
        setResult({ state, client, attempt, selection: { ...empty('error'), reasonToken: failure.reasonToken, correlationId: failure.correlationId } });
      } finally { running = false; }
    };
    if (status === 'loading') {
      queueMicrotask(() => void verify());
      return () => controller.abort();
    }
    // Preserve the current route and draft when the authenticated lookup confirms the same ID.
    const refresh = () => void verify();
    const timer = window.setInterval(refresh, 60_000);
    window.addEventListener('focus', refresh);
    return () => {
      controller.abort();
      window.clearInterval(timer);
      window.removeEventListener('focus', refresh);
    };
  }, [client, state, attempt, status]);
  const denyMembership = useCallback((correlationId: string) => {
    setResult(previous => previous?.state === state && previous.client === client && previous.attempt === attempt &&
      previous.selection.selectedTenantId === selectedTenantId
      ? { ...previous, selection: { ...empty('error'), reasonToken: 'TENANT_ACCESS_DENIED', correlationId } }
      : previous);
  }, [state, client, attempt, selectedTenantId]);
  return <Context.Provider value={{ ...selection, identity, denyMembership, retry: () => { if (selection.status === 'error') setAttempt(n => n + 1); } }}>{children}</Context.Provider>;
}
