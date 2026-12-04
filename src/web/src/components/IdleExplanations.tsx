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
  useEffect(() => {
    if (!open) return;
    let active = true; let sequence = 0;
    async function load() {
      const request = ++sequence;
      try {
        const response = await fetch(`/api/admin/idle-explanations?employeeId=${encodeURIComponent(employeeId)}`, { credentials: 'include' });
        if (!response.ok) throw new Error();
        const result = await response.json() as Explanation[];
        if (active && request === sequence) { setRows(result); setMessage(result.length ? '' : 'Ответов пока нет.'); }
      } catch { if (active && request === sequence) setMessage('Не удалось обновить ответы.'); }
    }
    void load();
    const timer = window.setInterval(() => void load(), 10_000);
    return () => { active = false; window.clearInterval(timer); };
  }, [open, employeeId]);
  return <details onToggle={event => setOpen(event.currentTarget.open)}><summary>Пояснения неактивности</summary>{message && <p className="admin-message" role="status">{message}</p>}{rows.map(row => <div className="idle-explanation-row" key={row.eventId}><span className="idle-explanation-period">{periodLabel(row)}</span><span aria-hidden="true"> — </span><span className="idle-explanation-text">{row.status === 'pending' ? 'Ожидает ответа' : row.status === 'dismissed' ? 'Без ответа' : row.text}</span></div>)}</details>;
}
