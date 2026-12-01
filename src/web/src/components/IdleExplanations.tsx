import { useState } from 'react';

type Explanation = { eventId: string; occurredAtUtc: string; employee: string; computer: string; text: string };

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
  return <section className="admin-card"><div className="table-heading"><h2>Пояснения неактивности</h2><button onClick={() => void load()}>Загрузить сводку</button></div><p className="admin-message">{message || 'Доступно только администратору.'}</p>{rows.map(row => <div className="admin-message" key={row.eventId}><b>{row.employee} — {row.computer}</b> · {new Date(row.occurredAtUtc).toLocaleString('ru-RU')}<p style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{row.text}</p></div>)}</section>;
}
