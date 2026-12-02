import { FormEvent, useEffect, useMemo, useState } from 'react';
import { loadDashboard, type DashboardRow } from './api/dashboard';
import { ApiError, approveDevice, createEnrollment, getCurrentUser, getEmployees, getPendingDevices, login, logout, revokeDevice, type CurrentUser, type EmployeeOption, type PendingDevice } from './api/auth';
import './styles.css';
import { ActivityTimeline } from './components/ActivityTimeline';
import { IdleExplanations } from './components/IdleExplanations';

const menu = [
  { label: 'Компьютерная активность', enabled: true },
  { label: 'Программы', enabled: false }, { label: 'Структура дня', enabled: false },
  { label: 'Хронометраж дня', enabled: false }
];
const formatLastSeen = (value: string | null) => value ? new Intl.DateTimeFormat('ru-RU', { dateStyle: 'short', timeStyle: 'short' }).format(new Date(value)) : 'Нет данных';
const formatDuration = (seconds: number | undefined) => seconds === undefined ? 'Нет данных' : `${Math.floor(seconds / 3600)} ч ${String(Math.floor((seconds % 3600) / 60)).padStart(2, '0')} мин ${String(seconds % 60).padStart(2, '0')} с`;

function Login({ onSuccess }: { onSuccess: (user: CurrentUser) => void }) {
  const [email, setEmail] = useState(''); const [password, setPassword] = useState(''); const [error, setError] = useState(''); const [busy, setBusy] = useState(false);
  const submit = async (event: FormEvent) => {
    event.preventDefault(); setBusy(true); setError('');
    try { await login(email, password); onSuccess(await getCurrentUser()); }
    catch (e) { setError(e instanceof ApiError && e.status === 429 ? 'Слишком много попыток. Повторите позже.' : 'Неверные данные входа или учётная запись заблокирована.'); }
    finally { setBusy(false); }
  };
  return <main className="login-page"><form className="login-card" onSubmit={submit}><div className="brand"><span>●</span> WorkControl</div><h1>Вход в панель</h1><p>Общедоступной регистрации нет. Учётную запись создаёт администратор.</p><label>Электронная почта<input type="email" required value={email} onChange={e => setEmail(e.target.value)} /></label><label>Пароль<input type="password" required value={password} onChange={e => setPassword(e.target.value)} /></label>{error && <p className="error" role="alert">{error}</p>}<button disabled={busy}>{busy ? 'Проверка…' : 'Войти'}</button></form></main>;
}

function AdminPanel() {
  const [pending, setPending] = useState<PendingDevice[]>([]); const [employees, setEmployees] = useState<EmployeeOption[]>([]);
  const [code, setCode] = useState(''); const [expires, setExpires] = useState(''); const [selected, setSelected] = useState<Record<string, string>>({}); const [message, setMessage] = useState('');
  const refresh = async () => { const [devices, people] = await Promise.all([getPendingDevices(), getEmployees()]); setPending(devices); setEmployees(people); };
  useEffect(() => { void refresh().catch(() => setMessage('Не удалось загрузить заявки администратора.')); }, []);
  const makeCode = async () => { const result = await createEnrollment(); setCode(result.code); setExpires(result.expiresAtUtc); };
  const approve = async (deviceId: string) => { const employeeId = selected[deviceId]; if (!employeeId) { setMessage('Выберите сотрудника.'); return; } await approveDevice(deviceId, employeeId); setMessage('Устройство одобрено.'); await refresh(); };
  const revoke = async (deviceId: string) => { await revokeDevice(deviceId); setMessage('Устройство отозвано.'); await refresh(); };
  return <section className="admin-card"><div className="table-heading"><div><h2>Подключение агентов</h2><p className="updated">Код одноразовый; секрет после выдачи хранится только агентом в DPAPI.</p></div><button onClick={() => void makeCode()}>Создать код</button></div>{code && <div className="enrollment-code"><b>Код:</b> <code>{code}</code><span>до {new Date(expires).toLocaleTimeString('ru-RU')}</span></div>}{message && <p className="admin-message">{message}</p>}<div className="pending-list">{pending.map(device => <div key={device.deviceId}><b>{device.computerName}</b><span>ожидает одобрения</span><select aria-label={`Сотрудник для ${device.computerName}`} value={selected[device.deviceId] ?? ''} onChange={e => setSelected({ ...selected, [device.deviceId]: e.target.value })}><option value="">Выберите сотрудника</option>{employees.map(person => <option key={person.id} value={person.id}>{person.displayName} — {person.group}</option>)}</select><button onClick={() => void approve(device.deviceId)}>Одобрить</button><button className="danger" onClick={() => void revoke(device.deviceId)}>Отозвать</button></div>)}{pending.length === 0 && <p className="empty">Ожидающих устройств нет.</p>}</div></section>;
}

export default function App() {
  const [user, setUser] = useState<CurrentUser | null>(null); const [checking, setChecking] = useState(true); const [rows, setRows] = useState<DashboardRow[]>([]);
  const [state, setState] = useState<'loading' | 'api' | 'error'>('loading'); const [error, setError] = useState(''); const [filter, setFilter] = useState(''); const [onlyOnline, setOnlyOnline] = useState(false); const [lastRefresh, setLastRefresh] = useState<Date | null>(null); const [date, setDate] = useState('');
  useEffect(() => { void getCurrentUser().then(setUser).catch(() => setUser(null)).finally(() => setChecking(false)); }, []);
  const refresh = async () => { setState('loading'); try { setRows(await loadDashboard(date)); setState('api'); setLastRefresh(new Date()); } catch (e) { setRows([]); setError(e instanceof Error ? e.message : 'Ошибка API'); setState('error'); if (e instanceof ApiError && e.status === 401) setUser(null); } };
  useEffect(() => { if (!user) return; void refresh(); const timer = window.setInterval(() => void refresh(), 10_000); return () => window.clearInterval(timer); }, [user, date]);
  const visibleRows = useMemo(() => rows.filter(row => `${row.employee} ${row.group} ${row.computer}`.toLowerCase().includes(filter.toLowerCase()) && (!onlyOnline || row.status === 'На связи')), [rows, filter, onlyOnline]);
  if (checking) return <main className="login-page">Проверка сеанса…</main>;
  if (!user) return <Login onSuccess={setUser} />;
  return <div className="app-shell"><aside><div className="brand"><span>●</span> WorkControl</div><nav aria-label="Разделы отчётов">{menu.map(item => <button className={item.enabled ? 'selected' : ''} disabled={!item.enabled} key={item.label}>{item.label}{!item.enabled && <small>не реализовано</small>}</button>)}</nav><section className="groups"><b>Доступ</b><span>{user.roles.join(', ')}</span></section></aside><main><header><div><p className="eyebrow">Отчёты / Учёт времени</p><h1>Учёт рабочего времени</h1></div><div className="user">{user.email} <button onClick={() => void logout().then(() => setUser(null))}>Выйти</button></div></header>
    {user.roles.includes('ADMIN') && <><AdminPanel /><IdleExplanations /></>}
    <label>Дата истории (часовой пояс сервера): <input type="date" value={date} onChange={event => setDate(event.target.value)} /></label><button onClick={() => setDate('')}>Сегодня</button>
    <p className="footnote">Первый и последний сигналы — технические сообщения агента, в том числе с неизвестным состоянием. Они не означают время прихода, ухода или начала работы. Сообщения могут поступить позже из локальной очереди.</p>
    <section className="controls" aria-label="Фильтры отчёта"><button className={onlyOnline ? 'active-control' : ''} onClick={() => setOnlyOnline(v => !v)}>{onlyOnline ? 'Только на связи' : 'Все компьютеры'}</button><input value={filter} onChange={e => setFilter(e.target.value)} placeholder="Поиск сотрудника" aria-label="Поиск сотрудника" /></section>
    {state === 'api' && <p className="source-api"><b>Источник: защищённый API.</b> Показаны данные, разрешённые текущей роли.</p>}{state === 'loading' && <p className="source-loading">Загрузка данных API…</p>}{state === 'error' && <p className="notice" role="alert"><b>Данные не загружены.</b> {error}</p>}
    <section className="summary"><div><span>Компьютеров</span><strong>{visibleRows.length}</strong></div><div><span>На связи сейчас</span><strong>{visibleRows.filter(row => row.status === 'На связи').length}</strong></div><div><span>Период</span><strong>{date || 'Сегодня'}</strong></div></section>
    <section className="table-card"><div className="table-heading"><div><h2>Техническая сводка активности</h2>{lastRefresh && <p className="updated">Обновлено: {lastRefresh.toLocaleTimeString('ru-RU')}</p>}</div><button onClick={() => void refresh()}>Обновить</button></div><table><thead><tr><th>Сотрудник</th><th>Группа</th><th>Компьютер</th><th>Первый сигнал</th><th>Последний сигнал</th><th>Активность: оценка</th><th>Простой: оценка</th><th>Неизвестно с начала дня</th><th>Последняя связь</th><th>Активность</th><th>Статус</th><th>Хронология</th></tr></thead><tbody>{visibleRows.map((row, index) => <tr key={`${row.computer}-${index}`}><td><b>{row.employee}</b></td><td>{row.group}</td><td>{row.computer}</td><td>{formatLastSeen(row.firstSignalUtc)}</td><td>{formatLastSeen(row.lastSignalUtc)}</td><td>{formatDuration(row.activeSeconds)}</td><td>{formatDuration(row.idleSeconds)}</td><td>{formatDuration(row.unknownSeconds)}</td><td>{formatLastSeen(row.lastSeenAtUtc)}</td><td><span className={`activity ${row.activityState === 'Активен' ? 'active' : ''}`}>{row.activityState}</span></td><td><span className={`status ${row.status === 'На связи' ? 'online' : ''}`}>{row.status}</span></td><td><details><summary>Показать</summary><ActivityTimeline timeline={row.timeline} /></details></td></tr>)}</tbody></table>{visibleRows.length === 0 && state === 'api' && <p className="empty">Доступных данных пока нет.</p>}</section><p className="footnote">Оценки основаны на парных сигналах и могут отличаться от фактического времени. Неизвестное включает время до первого и после последнего сигнала. Это не табель и не оценка сотрудника.</p></main></div>;
}
