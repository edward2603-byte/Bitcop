import { FormEvent, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { loadDashboard, type DashboardRow } from './api/dashboard';
import { ApiError, approveDevice, getCurrentUser, getEmployees, login, logout, revokeDevice, type CurrentUser, type EmployeeOption } from './api/auth';
import './styles.css';
import { DayStructure } from './components/DayStructure';
import { IdleExplanations } from './components/IdleExplanations';
import { EmployeeCreation } from './components/EmployeeCreation';
import { EmployeeActions } from './components/EmployeeActions';
import { PendingDevicesProvider, usePendingDevices } from './components/PendingDevices';

const menu = [
  { label: 'Общая информация по сотрудникам', enabled: true },
  { label: 'Продуктивность', enabled: true }, { label: 'Программы', enabled: false }, { label: 'Структура дня', enabled: true },
  { label: 'Хронометраж дня', enabled: false }
];
const formatLastSeen = (value: string | null) => value ? new Intl.DateTimeFormat('ru-RU', { dateStyle: 'short', timeStyle: 'short' }).format(new Date(value)) : 'Нет данных';
const formatDuration = (seconds: number | null | undefined) => seconds == null ? 'Нет данных' : `${Math.floor(seconds / 3600)} ч ${String(Math.floor((seconds % 3600) / 60)).padStart(2, '0')} мин ${String(seconds % 60).padStart(2, '0')} с`;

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
  const { pending, error: pendingError, refresh: refreshPending } = usePendingDevices();
  const [employees, setEmployees] = useState<EmployeeOption[]>([]);
  const [selected, setSelected] = useState<Record<string, string>>({}); const [message, setMessage] = useState('');
  const refresh = refreshPending;
  useEffect(() => { let active = true; const update = () => { void getEmployees().then(people => { if (active) setEmployees(people); }).catch(() => { if (active) setMessage('Не удалось загрузить сотрудников.'); }); }; update(); window.addEventListener('focus', update); return () => { active = false; window.removeEventListener('focus', update); }; }, []);

  const approve = async (deviceId: string) => { const employeeId = selected[deviceId]; if (!employeeId) { setMessage('Выберите сотрудника.'); return; } try { await approveDevice(deviceId, employeeId); setMessage('Устройство одобрено.'); await refresh(); } catch { setMessage('Не удалось одобрить устройство или обновить заявки. Проверьте соединение и состояние устройства.'); } };
  const revoke = async (deviceId: string) => { try { await revokeDevice(deviceId); setMessage('Устройство отозвано.'); await refresh(); } catch { setMessage('Не удалось отозвать устройство или обновить заявки. Проверьте соединение и состояние устройства.'); } };
  return <><section className="admin-card"><div className="table-heading"><div><h2>Сотрудники</h2><p className="updated">Создание сотрудника откроется в отдельном окне.</p></div><button onClick={() => window.open('/employees/new', 'workcontrol-employee', 'popup,width=850,height=850')}>Добавить сотрудника</button></div></section><section className="admin-card"><div className="table-heading"><div><h2>Старые заявки без сотрудника</h2><p className="updated">Новые подключения выполняются в строке сотрудника.</p></div></div>{(message || pendingError) && <p className="admin-message" role="status">{message || pendingError}</p>}<div className="pending-list">{pending.filter(device => !device.employeeId).map(device => <div key={device.deviceId}><b>{device.computerName}</b><span>ожидает одобрения</span><select aria-label={`Сотрудник для ${device.computerName}`} value={selected[device.deviceId] ?? ''} onChange={e => setSelected({ ...selected, [device.deviceId]: e.target.value })}><option value="">Выберите сотрудника</option>{employees.map(person => <option key={person.id} value={person.id}>{person.displayName} — {person.group}</option>)}</select><button onClick={() => void approve(device.deviceId)}>Одобрить</button><button className="danger" onClick={() => void revoke(device.deviceId)}>Отозвать</button></div>)}{pending.filter(device => !device.employeeId).length === 0 && <p className="empty">Ожидающих устройств нет.</p>}</div></section></>;
}

export default function App() {
  const [user, setUser] = useState<CurrentUser | null>(null); const [checking, setChecking] = useState(true); const [rows, setRows] = useState<DashboardRow[]>([]);
  const [state, setState] = useState<'loading' | 'api' | 'error'>('loading'); const [error, setError] = useState(''); const [filter, setFilter] = useState(''); const [onlyOnline, setOnlyOnline] = useState(false); const [lastRefresh, setLastRefresh] = useState<Date | null>(null); const [date, setDate] = useState('');
  const [archived, setArchived] = useState(false);
  const [logoutError, setLogoutError] = useState('');
  const [tab, setTab] = useState('Общая информация по сотрудникам');
  const pendingRequest = useRef<AbortController | null>(null);
  useEffect(() => { void getCurrentUser().then(setUser).catch(() => setUser(null)).finally(() => setChecking(false)); }, []);
  const refresh = useCallback(async () => {
    pendingRequest.current?.abort();
    const request = new AbortController(); pendingRequest.current = request;
    setState('loading');
    try { const result = await loadDashboard(date, archived, { signal: request.signal }); if (request.signal.aborted) return; setRows(result); setState('api'); setLastRefresh(new Date()); }
    catch (e) { if (request.signal.aborted) return; setRows([]); setError(e instanceof Error ? e.message : 'Ошибка API'); setState('error'); if (e instanceof ApiError && e.status === 401) setUser(null); }
  }, [date, archived]);
  useEffect(() => {
    if (!user || window.location.pathname.startsWith('/employees/')) return;
    void refresh();
    const visible = () => { if (document.visibilityState === 'hidden') pendingRequest.current?.abort(); else void refresh(); };
    const timer = window.setInterval(() => { if (document.visibilityState !== 'hidden' && !date && !archived && tab === 'Общая информация по сотрудникам') void refresh(); }, 30_000);
    document.addEventListener('visibilitychange', visible); window.addEventListener('focus', visible);
    return () => { window.clearInterval(timer); pendingRequest.current?.abort(); document.removeEventListener('visibilitychange', visible); window.removeEventListener('focus', visible); };
  }, [user, refresh, date, archived, tab]);
  const visibleRows = useMemo(() => rows.filter(row => `${row.employee} ${row.group} ${row.computer}`.toLowerCase().includes(filter.toLowerCase()) && (!onlyOnline || row.status === 'На связи')), [rows, filter, onlyOnline]);
  if (checking) return <main className="login-page">Проверка сеанса…</main>;
  if (!user) return <Login onSuccess={nextUser => {
    pendingRequest.current?.abort();
    setRows([]); setLastRefresh(null); setState('loading'); setError(''); setUser(nextUser);
  }} />;
  if (window.location.pathname === '/employees/new') return user.roles.includes('ADMIN') ? <main><EmployeeCreation onCreated={async () => {}} /></main> : <main>Добавление сотрудников доступно только администратору.</main>;
  const editMatch = /^\/employees\/([0-9a-f-]+)\/edit$/i.exec(window.location.pathname);
  if (editMatch) return user.roles.includes('ADMIN') ? <main><EmployeeCreation employeeId={editMatch[1]} onCreated={async () => {}} /></main> : <main>Редактирование доступно только администратору.</main>;
  return <PendingDevicesProvider key={user.id} enabled={user.roles.includes('ADMIN') && tab === 'Общая информация по сотрудникам'}><div className="app-shell"><aside><div className="brand"><span>●</span> WorkControl</div><nav aria-label="Разделы отчётов">{menu.map(item => <button className={item.label === tab ? 'selected' : ''} disabled={!item.enabled} onClick={() => { if (item.label === 'Структура дня' || item.label === 'Продуктивность') { setDate(''); setArchived(false); } setTab(item.label); }} key={item.label}>{item.label}{!item.enabled && <small>не реализовано</small>}</button>)}</nav><section className="groups"><b>Доступ</b><span>{user.roles.join(', ')}</span></section></aside><main><header><div><p className="eyebrow">Отчёты / Учёт времени</p><h1>{tab}</h1></div><div className="user">{user.email} <button onClick={() => { setLogoutError(''); void logout().then(() => setUser(null)).catch(() => setLogoutError('Не удалось выйти. Проверьте соединение и повторите попытку.')); }}>Выйти</button>{logoutError && <p role="alert">{logoutError}</p>}</div></header>
    {tab === 'Структура дня' || tab === 'Продуктивность' ? <DayStructure key={tab} rows={date || archived ? [] : rows} mode={tab === 'Продуктивность' ? 'productivity' : 'structure'} /> : <>
    {user.roles.includes('ADMIN') && <AdminPanel />}
    <label>Дата истории (часовой пояс сервера): <input type="date" value={date} onChange={event => setDate(event.target.value)} /></label><button onClick={() => setDate('')}>Сегодня</button>
    <p className="footnote">Первый и последний сигналы — технические сообщения агента, в том числе с неизвестным состоянием. Они не означают время прихода, ухода или начала работы. Сообщения могут поступить позже из локальной очереди.</p>
    <section className="controls" aria-label="Фильтры отчёта"><button className={onlyOnline ? 'active-control' : ''} onClick={() => setOnlyOnline(v => !v)}>{onlyOnline ? 'Только на связи' : 'Все компьютеры'}</button><input value={filter} onChange={e => setFilter(e.target.value)} placeholder="Поиск сотрудника" aria-label="Поиск сотрудника" />{user.roles.includes('ADMIN') && <button onClick={() => setArchived(value => !value)}>{archived ? 'Вернуться к текущим сотрудникам' : 'Показать архив сотрудников'}</button>}</section>
    {state === 'api' && <p className="source-api"><b>Источник: защищённый API.</b> Показаны данные, разрешённые текущей роли.</p>}{state === 'loading' && <p className="source-loading">Загрузка данных API…</p>}{state === 'error' && <p className="notice" role="alert"><b>Данные не загружены.</b> {error}</p>}
    <section className="summary"><div><span>Компьютеров</span><strong>{visibleRows.filter(row => row.hasDevice !== false).length}</strong></div><div><span>На связи сейчас</span><strong>{visibleRows.filter(row => row.status === 'На связи').length}</strong></div><div><span>Период</span><strong>{date || 'Сегодня'}</strong></div></section>
    <section className="table-card"><div className="table-heading"><div><h2>{archived ? 'Архив сотрудников' : 'Техническая сводка активности'}</h2>{lastRefresh && <p className="updated">Обновлено: {lastRefresh.toLocaleTimeString('ru-RU')}</p>}</div><button onClick={() => void refresh()}>Обновить</button></div><table><thead><tr><th>Сотрудник</th><th>Группа</th><th>Компьютер</th><th>Первый сигнал</th><th>Последний сигнал</th><th>Активность: оценка</th><th>Неактивность по правилу</th><th>Последняя связь</th><th>Активность</th><th>Статус</th>{user.roles.includes('ADMIN') && <th>Действия</th>}</tr></thead><tbody>{visibleRows.map((row) => <tr key={row.deviceId ?? row.employeeId ?? row.computer}><td><b>{row.employee}</b></td><td>{row.group}</td><td>{row.computer}</td><td>{formatLastSeen(row.firstSignalUtc)}</td><td>{formatLastSeen(row.lastSignalUtc)}</td><td>{formatDuration(row.activeSeconds)}</td><td>{formatDuration(row.idleSeconds == null || row.unknownSeconds == null ? null : row.idleSeconds + row.unknownSeconds)}</td><td>{formatLastSeen(row.lastSeenAtUtc)}</td><td><span className={`activity ${row.activityState === 'Активен' ? 'active' : ''}`}>{row.activityState === 'Нет данных' && row.hasDevice !== false ? 'Неактивность по правилу' : row.activityState}</span></td><td><span className={`status ${row.status === 'На связи' ? 'online' : ''}`}>{row.status}</span></td>{user.roles.includes('ADMIN') && <td>{row.employeeId && <IdleExplanations employeeId={row.employeeId} />}{row.employeeId && <EmployeeActions id={row.employeeId} name={row.employee} archived={archived} onChanged={() => void refresh()} />}</td>}</tr>)}</tbody></table>{visibleRows.length === 0 && state === 'api' && <p className="empty">Доступных данных пока нет.</p>}</section><p className="footnote">Оценки основаны на парных сигналах и могут отличаться от фактического времени. Неактивность включает периоды без сигналов по принятому правилу. Это не табель и не оценка сотрудника.</p></>}</main></div></PendingDevicesProvider>;
}
