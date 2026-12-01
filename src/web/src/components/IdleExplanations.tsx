import { useState } from 'react';

type Explanation = { eventId: string; occurredAtUtc: string; employee: string; computer: string; text: string | null; status?: string; startUtc?: string | null; endUtc?: string | null; approximate?: boolean };

function periodLabel(row: Explanation): string {
  if (!row.startUtc || !row.endUtc) return 'Границы периода не определены';
  const start = new Date(row.startUtc); const end = new Date(row.endUtc);
  const seconds = Math.floor((end.getTime() - start.getTime()) / 1000);
  if (!Number.isFinite(seconds) || seconds < 0) return 'Границы периода не определены';
  return `${row.approximate ? 'Примерно: ' : ''}${start.toLocaleString('ru-RU')} – ${end.toLocaleString('ru-RU')}, ${Math.floor(seconds / 60)} мин ${seconds % 60} с`;
}

export function IdleExplanations() {
  const [rows, setRows] = useState<Explanation[]>([]);
  const [message, setMessage] = useState('');
  async function load() {
    setMessage('Загрузка…');
    try {
      const response = await fetch('/api/admin/idle-explanations', { credentials: 'include' });
      if (!response.ok) throw new Error();
      const result = await response.json() as Explanation[];
      setRows(result);
      setMessage(result.length ? 'Показаны последние ответы (не более 500).' : 'Ответов пока нет.');
    } catch { setRows([]); setMessage('Не удалось загрузить ответы.'); }
  }
  return <section className="admin-card"><div className="table-heading"><h2>Пояснения неактивности</h2><button onClick={() => void load()}>Загрузить сводку</button></div><p className="admin-message">{message || 'Доступно только администратору.'}</p>{rows.map(row => <div className="admin-message" key={row.eventId}><b>{row.employee} — {row.computer}</b> · {new Date(row.occurredAtUtc).toLocaleString('ru-RU')}<p>{periodLabel(row)}</p><p style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{row.status === 'pending' ? 'Ожидает ответа' : row.status === 'dismissed' ? 'Без ответа' : row.text}</p></div>)}</section>;
}
