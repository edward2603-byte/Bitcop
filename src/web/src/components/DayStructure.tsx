import { useEffect, useRef, useState } from 'react';
import { loadDashboard, type DashboardRow } from '../api/dashboard';
import { ActivityTimeline } from './ActivityTimeline';

type DayRows = { date: string; rows: DashboardRow[] };
function datesBetween(start: string, end: string): string[] {
  const first = Date.parse(`${start}T00:00:00Z`), last = Date.parse(`${end}T00:00:00Z`);
  if (!Number.isFinite(first) || !Number.isFinite(last) || last < first || last - first > 30 * 86400000) return [];
  return Array.from({ length: Math.floor((last - first) / 86400000) + 1 }, (_, index) => new Date(first + index * 86400000).toISOString().slice(0, 10));
}
export function DayStructure({ rows, mode = 'structure' }: { rows: DashboardRow[]; mode?: 'structure' | 'productivity' }) {
  const [start, setStart] = useState(''); const [end, setEnd] = useState('');
  const [days, setDays] = useState<DayRows[] | null>(null); const [message, setMessage] = useState('');
  const generation = useRef(0);
  const controller = useRef<AbortController | null>(null);
  useEffect(() => () => { generation.current++; controller.current?.abort(); }, []);
  const [selectedGroups, setSelectedGroups] = useState<string[]>([]); const [selectedPeople, setSelectedPeople] = useState<string[]>([]);
  const groups = [...new Map(rows.filter(r => r.groupId).map(r => [r.groupId!, r.group])).entries()];
  const people = [...new Map(rows.filter(r => r.employeeId).map(r => [r.employeeId!, { name: r.employee, groupId: r.groupId }])).entries()];
  const toggle = (id: string, values: string[], set: (value: string[]) => void) => set(values.includes(id) ? values.filter(value => value !== id) : [...values, id]);
  async function load() {
    controller.current?.abort();
    const request = ++generation.current;
    const dates = datesBetween(start, end);
    if (!dates.length) { setMessage('Укажите корректный период не более 31 дня.'); return; }
    const cancellation = new AbortController(); controller.current = cancellation;
    setMessage('Загрузка…'); setDays(null);
    try { const result = await Promise.all(dates.map(async date => ({ date, rows: await loadDashboard(date, false, { signal: cancellation.signal }) }))); if (request === generation.current) { setDays(result); setMessage(''); } }
    catch { if (request === generation.current) setMessage('Не удалось загрузить период. Проверьте даты и соединение.'); }
  }
  const source = message ? [] : days ?? [{ date: 'Сегодня', rows }];
  return <section className="table-card"><div className="table-heading"><h2>{mode === 'structure' ? 'Структура дня' : 'Продуктивность по компьютерной активности'}</h2></div>
    <p className="footnote">{mode === 'structure' ? 'Техническая хронология по компьютерам, не оценка работы. Периоды без сигналов показаны как неактивность по принятому правилу.' : 'Расчёт: оценка компьютерной активности за выбранный день ÷ 8 часов × 100%. Отклонение — активность минус 8 часов. Это не подтверждённое отработанное время: неизвестные периоды не определены, а работа вне компьютера не учитывается. Данные разных компьютеров не суммируются.'}</p>
    <div className="controls"><label>С <input type="date" value={start} onChange={e => setStart(e.target.value)} /></label><label>По <input type="date" value={end} onChange={e => setEnd(e.target.value)} /></label><button onClick={() => void load()}>Показать период</button><button onClick={() => { generation.current++; controller.current?.abort(); setDays(null); setStart(''); setEnd(''); setMessage(''); }}>Сегодня</button></div>
    <div className="structure-filters"><details><summary>Группы {selectedGroups.length ? `(${selectedGroups.length})` : '(все)'}</summary><button onClick={() => setSelectedGroups([])}>Все группы</button>{groups.map(([id, name]) => <label key={id}><input type="checkbox" checked={selectedGroups.includes(id)} onChange={() => toggle(id, selectedGroups, setSelectedGroups)} /> {name}</label>)}</details>
    <details><summary>Сотрудники {selectedPeople.length ? `(${selectedPeople.length})` : '(все)'}</summary><button onClick={() => setSelectedPeople([])}>Все сотрудники</button>{people.map(([id, person]) => <label key={id}><input type="checkbox" checked={selectedPeople.includes(id)} onChange={() => toggle(id, selectedPeople, setSelectedPeople)} /> {person.name}</label>)}</details></div>
    {message && <p role="status">{message}</p>}
    {source.map(day => <section key={day.date}><h3>{day.date}</h3>{day.rows.filter(row => (!selectedGroups.length || (!!row.groupId && selectedGroups.includes(row.groupId))) && (!selectedPeople.length || (!!row.employeeId && selectedPeople.includes(row.employeeId)))).map((row, i) => <div className="structure-row" key={row.deviceId ?? `${row.employeeId}-${row.computer}-${i}`}><b>{row.employee} — {row.computer}</b>{mode === 'structure' ? <LazyTimeline row={row} date={day.date === 'Сегодня' ? undefined : day.date} /> : <ProductivityRow row={row} />}</div>)}</section>)}
  </section>;
}

function LazyTimeline({ row, date }: { row: DashboardRow; date?: string }) {
  const [open, setOpen] = useState(false);
  const [timeline, setTimeline] = useState(row.timeline);
  const [message, setMessage] = useState('');
  const [refresh, setRefresh] = useState(0);
  useEffect(() => {
    if (!open || !row.deviceId) return;
    let active = true; let pending: AbortController | null = null;
    const load = async () => {
      pending?.abort(); const request = new AbortController(); pending = request;
      try {
        const result = await loadDashboard(date, false, { deviceId: row.deviceId!, includeDetails: true, signal: request.signal });
        if (active && !request.signal.aborted) { setTimeline(result[0]?.timeline); setMessage(result[0]?.timeline ? '' : 'Нет доступных данных.'); }
      } catch { if (active && !request.signal.aborted) setMessage('Не удалось обновить хронологию.'); }
    };
    void load();
    const visible = () => { if (document.visibilityState === 'hidden') pending?.abort(); else void load(); };
    const timer = window.setInterval(() => { if (!date && document.visibilityState !== 'hidden') void load(); }, 30_000);
    document.addEventListener('visibilitychange', visible);
    return () => { active = false; pending?.abort(); window.clearInterval(timer); document.removeEventListener('visibilitychange', visible); };
  }, [open, row.deviceId, date, refresh]);
  if (row.timeline) return <ActivityTimeline timeline={row.timeline} />;
  if (!row.deviceId || row.hasDevice === false) return <p>Нет данных</p>;
  return <details onToggle={event => setOpen(event.currentTarget.open)}><summary>Показать хронологию</summary>
    {open && <><button onClick={() => setRefresh(value => value + 1)}>Обновить хронологию</button>{message && <p role="status">{message}</p>}{timeline ? <ActivityTimeline timeline={timeline} /> : !message && <p>Загрузка…</p>}</>}
  </details>;
}

function ProductivityRow({ row }: { row: DashboardRow }) {
  if (row.activeSeconds == null || !row.observedSeconds || !row.firstSignalUtc || !row.lastSignalUtc || row.firstSignalUtc === row.lastSignalUtc) return <p>Недостаточно данных для оценки.</p>;
  const active = row.activeSeconds, delta = active - 28800;
  const duration = (value: number) => `${Math.floor(Math.abs(value) / 3600)} ч ${String(Math.floor(Math.abs(value) % 3600 / 60)).padStart(2, '0')} мин`;
  const percent = active / 28800 * 100;
  return <div><p>Активность — оценка: {duration(active)} · {percent.toLocaleString('ru-RU', { maximumFractionDigits: 1 })}% от 8 ч</p><div className="productivity-bar" role="img" aria-label={`Активность: ${percent.toFixed(1)} процентов от восьми часов`}><span style={{ width: `${Math.min(100, percent)}%` }} /></div><p>Отклонение от 8 ч: {delta < 0 ? '−' : '+'}{duration(delta)} · Неактивность по правилу: {row.idleSeconds == null || row.unknownSeconds == null ? 'нет данных' : duration(row.idleSeconds + row.unknownSeconds)}</p></div>;
}
