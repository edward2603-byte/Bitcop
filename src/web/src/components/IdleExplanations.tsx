import { useEffect, useState } from 'react';

type Explanation = { eventId: string; occurredAtUtc: string; employee: string; computer: string; text: string | null; status?: string; startUtc?: string | null; endUtc?: string | null; approximate?: boolean };

function periodLabel(row: Explanation): string {
  if (!row.startUtc || !row.endUtc) return 'Границы периода не определены';
  const start = new Date(row.startUtc); const end = new Date(row.endUtc);
  const seconds = Math.floor((end.getTime() - start.getTime()) / 1000);
  if (!Number.isFinite(seconds) || seconds < 0) return 'Границы периода не определены';
  const format = (date: Date) => date.toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
  return `${format(start)}–${format(end)}`;
}

export function IdleExplanations({ employeeId }: { employeeId: string }) {
  const [rows, setRows] = useState<Explanation[]>([]);
  const [message, setMessage] = useState('');
  const [open, setOpen] = useState(false);
  const [page, setPage] = useState({ employeeId, offset: 0 });
  const offset = page.employeeId === employeeId ? page.offset : 0;
  const pageSize = 100;
  const [nextOffset, setNextOffset] = useState<number | null>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (!open) return;
    setRows([]); setNextOffset(null); setMessage('');
    let active = true; let sequence = 0; let pending: AbortController | null = null;
    async function load() {
      const request = ++sequence;
      pending?.abort(); const cancellation = new AbortController(); pending = cancellation;
      setBusy(true);
      try {
        const response = await fetch(`/api/admin/idle-explanations?employeeId=${encodeURIComponent(employeeId)}&limit=${pageSize}&offset=${offset}`, { credentials: 'include', signal: cancellation.signal });
        if (!response.ok) throw new Error();
        const result = await response.json() as Explanation[];
        if (active && request === sequence && !cancellation.signal.aborted) {
          const header = response.headers?.get('X-Next-Offset');
          const next = header ? Number(header) : result.length === pageSize ? offset + pageSize : null;
          setNextOffset(next !== null && Number.isInteger(next) && next > offset && next <= 100000 ? next : null);
          setRows(result); setMessage(result.length ? '' : offset ? 'На этой странице ответов нет.' : 'Ответов пока нет.');
        }
      } catch { if (active && request === sequence && !cancellation.signal.aborted) setMessage('Не удалось обновить ответы.'); }
      finally { if (active && request === sequence) setBusy(false); }
    }
    void load();
    const visible = () => { if (document.visibilityState === 'hidden') pending?.abort(); else void load(); };
    const timer = window.setInterval(() => { if (document.visibilityState !== 'hidden') void load(); }, 30_000);
    document.addEventListener('visibilitychange', visible);
    return () => { active = false; pending?.abort(); window.clearInterval(timer); document.removeEventListener('visibilitychange', visible); };
  }, [open, employeeId, offset]);
  return <details onToggle={event => setOpen(event.currentTarget.open)}><summary>Пояснения неактивности</summary>{message && <p className="admin-message" role="status">{message}</p>}{rows.map(row => <div className="idle-explanation-row" key={row.eventId}><span className="idle-explanation-period">{periodLabel(row)}</span><span aria-hidden="true"> — </span><span className="idle-explanation-text">{row.status === 'pending' ? 'Ожидает ответа' : row.status === 'dismissed' ? 'Без ответа' : row.text}</span></div>)}{open && (offset > 0 || nextOffset !== null) && <div aria-label="Страницы пояснений"><button disabled={busy || offset === 0} onClick={() => setPage({ employeeId, offset: Math.max(0, offset - pageSize) })}>Предыдущие</button><span> Страница {Math.floor(offset / pageSize) + 1} </span><button disabled={busy || nextOffset === null} onClick={() => { if (nextOffset !== null) setPage({ employeeId, offset: nextOffset }); }}>Следующие</button></div>}</details>;
}
