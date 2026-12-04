import { useEffect, useState } from 'react';
import { approveDevice, deleteEmployee, createEmployeeEnrollment, getEmployeeDevices, getPendingDevices, revokeDevice, type EmployeeDevice, type PendingDevice } from '../api/auth';

export function EmployeeActions({ id, name, onChanged, archived = false }: { id: string; name: string; onChanged: () => void; archived?: boolean }) {
  const [code, setCode] = useState<{ code: string; expiresAtUtc: string } | null>(null);
  const [pending, setPending] = useState<PendingDevice[]>([]);
  const [devices, setDevices] = useState<EmployeeDevice[] | null>(null);
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState(false);
  const refresh = async () => setPending((await getPendingDevices()).filter(device => device.employeeId === id));
  useEffect(() => { const update = () => { void refresh().catch(() => setMessage('Не удалось загрузить заявки.')); }; update(); const timer = window.setInterval(update, 10000); return () => window.clearInterval(timer); }, [id]);
  const run = async (action: () => Promise<void>) => { setBusy(true); setMessage(''); try { await action(); } catch { setMessage('Не удалось выполнить действие. Проверьте соединение и права.'); } finally { setBusy(false); } };
  return <div className="employee-actions">
    {!archived && <button disabled={busy} onClick={() => window.open(`/employees/${id}/edit`, `workcontrol-employee-${id}`, 'popup,width=850,height=850')}>Редактировать</button>}
    <button disabled={busy} onClick={() => { if (window.prompt(`Удалить сотрудника «${name}», его устройства, историю и пояснения из рабочей базы? Это необратимо. Резервные копии и локальные очереди останутся. Для подтверждения введите DELETE.`) === 'DELETE') void run(async () => { await deleteEmployee(id); onChanged(); }); }}>Удалить</button>
    {!archived && <button disabled={busy} onClick={() => void run(async () => { setCode(await createEmployeeEnrollment(id)); await refresh(); })}>Подключить агента</button>}
    <button disabled={busy} onClick={() => void run(async () => setDevices(await getEmployeeDevices(id)))}>Устройства</button>
    {devices && <div>{devices.length === 0 && <p>Устройств нет.</p>}{devices.map(device => <p key={device.deviceId}>{device.computerName} — {device.status} {device.status !== 'Revoked' && <button disabled={busy} onClick={() => { if (window.confirm(`Отозвать устройство «${device.computerName}»? Неотправленные события не поступят; история на сервере сохранится.`)) void run(async () => { await revokeDevice(device.deviceId); setDevices(await getEmployeeDevices(id)); await refresh(); onChanged(); }); }}>Отозвать</button>}</p>)}</div>}
    {code && <p>Одноразовый код для этого сотрудника: <code>{code.code}</code> до {new Date(code.expiresAtUtc).toLocaleTimeString('ru-RU')}</p>}
    {pending.map(device => <p key={device.deviceId}>{device.computerName}: ожидает одобрения <button disabled={busy} onClick={() => void run(async () => { await approveDevice(device.deviceId, id); await refresh(); onChanged(); })}>Одобрить</button> <button disabled={busy} onClick={() => void run(async () => { await revokeDevice(device.deviceId); await refresh(); })}>Отклонить</button></p>)}
    {message && <p role="alert">{message}</p>}
  </div>;
}
