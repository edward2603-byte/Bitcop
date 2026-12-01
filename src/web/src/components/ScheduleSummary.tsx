import type { DashboardRow } from '../api/dashboard';

const duration = (value: number) => `${Math.floor(value / 3600)} ч ${String(Math.floor(value % 3600 / 60)).padStart(2, '0')} мин`;

export function ScheduleSummary({ rows }: { rows: DashboardRow[] }) {
  return <section className="admin-card"><div className="table-heading"><h2>Оценка в пределах тестового графика</h2></div><p className="admin-message">Пн–пт 09:00–18:00; обед 13:00–14:00 исключён. Время сервера. Это техническая оценка, не табель; неизвестные периоды не считаются отработанными.</p>{rows.filter(row => row.schedule).map((row, i) => <p className="admin-message" key={`${row.computer}-${i}`}><b>{row.employee} — {row.computer}:</b> активность {duration(row.schedule!.activeSeconds)}, неактивность {duration(row.schedule!.idleSeconds)}, неизвестно {duration(row.schedule!.unknownSeconds)}.</p>)}</section>;
}
