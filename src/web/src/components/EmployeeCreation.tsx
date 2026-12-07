import { FormEvent, useEffect, useState } from 'react';
import { ApiError, createEmployee, getEmployee, updateEmployee, getOrganizationStructure, type DepartmentOption, type EmployeeInput } from '../api/auth';

const initial: EmployeeInput = { lastName: '', firstName: '', middleName: '', department: '', group: '', jobTitle: '', phone: '', email: '' };

export function EmployeeCreation({ onCreated, employeeId }: { onCreated: () => Promise<void>; employeeId?: string }) {
  const [values, setValues] = useState(initial);
  const [departments, setDepartments] = useState<DepartmentOption[]>([]);
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState(false);
  const [loading, setLoading] = useState(!!employeeId);
  useEffect(() => { if (!employeeId) return; void getEmployee(employeeId).then(setValues).catch(() => setMessage('Не удалось загрузить сотрудника.')).finally(() => setLoading(false)); }, [employeeId]);
  useEffect(() => { void getOrganizationStructure().then(setDepartments).catch(() => setMessage('Не удалось загрузить список подразделений. Новые названия можно ввести вручную.')); }, []);
  const set = (field: keyof EmployeeInput, value: string) => setValues(prev => ({ ...prev, [field]: value }));
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    const clean = Object.fromEntries(Object.entries(values).map(([key, value]) => [key, value.trim()])) as EmployeeInput;
    if ([clean.lastName, clean.firstName, clean.middleName, ...(employeeId ? [] : [clean.department]), clean.group, clean.jobTitle].some(value => !value)) { setMessage('Заполните все обязательные поля.'); return; }
    setBusy(true); setMessage('');
    try {
      if (employeeId) await updateEmployee(employeeId, clean); else await createEmployee(clean);
      if (!employeeId) setValues(initial);
      setMessage(employeeId ? 'Изменения сохранены.' : 'Сотрудник добавлен. Компьютер подключается отдельно.');
      try { await onCreated(); setDepartments(await getOrganizationStructure()); } catch { setMessage(`${employeeId ? 'Изменения сохранены.' : 'Сотрудник добавлен.'} Не удалось обновить справочник; обновите страницу.`); }
    } catch (error) { setMessage(error instanceof ApiError && error.status >= 500 ? 'Ошибка сервера. Данные не сохранены; обратитесь к администратору.' : error instanceof ApiError && error.status === 401 ? 'Сеанс завершён. Войдите в панель заново.' : error instanceof ApiError && error.status === 403 ? 'Недостаточно прав или истёк защитный токен.' : error instanceof ApiError && error.status === 409 ? (employeeId ? 'Изменение подразделения и группы сотрудника не предусмотрено.' : 'Необходимо настроить одну организацию перед добавлением.') : 'Не удалось сохранить сотрудника. Проверьте данные, почту и соединение.'); }
    finally { setBusy(false); }
  };
  const groupOptions = departments.find(item => item.name.toLocaleLowerCase() === values.department.trim().toLocaleLowerCase())?.groups ?? [];
  return <section className="admin-card"><div className="table-heading"><div><h2>{employeeId ? 'Редактировать сотрудника' : 'Добавить сотрудника'}</h2><p className="updated">{employeeId ? 'Подразделение и группа после создания не изменяются.' : 'Поля со звёздочкой обязательны. Новые подразделения и группы будут созданы при сохранении. Учётная запись не создаётся.'}</p></div></div>
    <form className="employee-form" onSubmit={submit}>
      <label>Фамилия *<input value={values.lastName} onChange={event => set('lastName', event.target.value)} maxLength={80} required /></label>
      <label>Имя *<input value={values.firstName} onChange={event => set('firstName', event.target.value)} maxLength={80} required /></label>
      <label>Отчество *<input value={values.middleName} onChange={event => set('middleName', event.target.value)} maxLength={80} required /></label>
      <label>Подразделение *<input list="employee-departments" value={values.department} onChange={event => set('department', event.target.value)} maxLength={256} disabled={!!employeeId} required={!employeeId} /></label>
      <datalist id="employee-departments">{departments.map(item => <option value={item.name} key={item.name} />)}</datalist>
      <label>Группа *<input list="employee-groups" value={values.group} onChange={event => set('group', event.target.value)} maxLength={256} disabled={!!employeeId} required /></label>
      <datalist id="employee-groups">{groupOptions.map(group => <option value={group} key={group} />)}</datalist>
      <label>Должность *<input value={values.jobTitle} onChange={event => set('jobTitle', event.target.value)} maxLength={256} required /></label>
      <label>Телефон<input type="tel" value={values.phone} onChange={event => set('phone', event.target.value)} maxLength={64} /></label>
      <label>Почта<input type="email" value={values.email} onChange={event => set('email', event.target.value)} maxLength={256} /></label>
      <button disabled={busy || loading}>{busy ? 'Сохранение…' : employeeId ? 'Сохранить изменения' : 'Добавить сотрудника'}</button>
    </form>
    {message && <p role="status" className="admin-message">{message}</p>}
  </section>;
}
