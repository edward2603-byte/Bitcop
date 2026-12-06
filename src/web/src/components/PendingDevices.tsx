import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { getPendingDevices, type PendingDevice } from '../api/auth';

type PendingState = { pending: PendingDevice[]; error: string; refresh: () => Promise<void> };
const PendingContext = createContext<PendingState | null>(null);

// One request owner per authenticated panel, never a cross-user global cache.
export function PendingDevicesProvider({ enabled, children }: { enabled: boolean; children: ReactNode }) {
  const [pending, setPending] = useState<PendingDevice[]>([]);
  const [error, setError] = useState('');
  const current = useRef<AbortController | null>(null);
  const refresh = useCallback(async () => {
    if (!enabled) return;
    current.current?.abort();
    const request = new AbortController(); current.current = request;
    try {
      const rows = await getPendingDevices(request.signal);
      if (!request.signal.aborted) { setPending(rows); setError(''); }
    } catch (e) {
      if (!request.signal.aborted) { setError('Не удалось загрузить заявки.'); throw e; }
    } finally { if (current.current === request) current.current = null; }
  }, [enabled]);
  useEffect(() => {
    if (!enabled) { setPending([]); setError(''); return; }
    const update = () => {
      if (document.visibilityState === 'hidden') { current.current?.abort(); return; }
      if (!current.current || current.current.signal.aborted) void refresh().catch(() => {});
    };
    update();
    const timer = window.setInterval(update, 10_000);
    document.addEventListener('visibilitychange', update);
    window.addEventListener('focus', update);
    return () => { current.current?.abort(); current.current = null; window.clearInterval(timer); document.removeEventListener('visibilitychange', update); window.removeEventListener('focus', update); };
  }, [enabled, refresh]);
  return <PendingContext.Provider value={{ pending, error, refresh }}>{children}</PendingContext.Provider>;
}

export function usePendingDevices() {
  const state = useContext(PendingContext);
  if (!state) throw new Error('PendingDevicesProvider отсутствует');
  return state;
}
