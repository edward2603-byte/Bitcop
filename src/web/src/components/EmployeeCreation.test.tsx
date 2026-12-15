import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { EmployeeCreation } from './EmployeeCreation';

const response = (data: unknown) => ({ ok: true, status: 200, json: async () => data }) as Response;
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

it('передаёт отдельные поля и сохраняет сотрудника', async () => {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const path = String(input);
    if (path === '/api/admin/organization-structure') return response([{ name: 'Проектный отдел', groups: ['Группа 1'] }]);
    if (path === '/api/auth/csrf') return response({ token: 'test-csrf' });
    if (path === '/api/admin/employees' && init?.method === 'POST') return response({ id: 'person-1', displayName: 'Тестов Тест Тестович', group: 'Группа 1' });
    throw new Error('unexpected request');
  });
  vi.stubGlobal('fetch', fetchMock);
  const onCreated = vi.fn().mockResolvedValue(undefined);
  render(<EmployeeCreation onCreated={onCreated} />);
  fireEvent.change(screen.getByLabelText('Фамилия *'), { target: { value: ' Тестов ' } });
  fireEvent.change(screen.getByLabelText('Имя *'), { target: { value: 'Тест' } });
  fireEvent.change(screen.getByLabelText('Отчество *'), { target: { value: 'Тестович' } });
  fireEvent.change(screen.getByLabelText('Подразделение *'), { target: { value: 'Проектный отдел' } });
  fireEvent.change(screen.getByLabelText('Группа *'), { target: { value: 'Группа 1' } });
  fireEvent.change(screen.getByLabelText('Должность *'), { target: { value: 'Специалист' } });
  fireEvent.change(screen.getByLabelText('Телефон'), { target: { value: '+70000000000' } });
  fireEvent.change(screen.getByLabelText('Почта'), { target: { value: 'test@example.test' } });
  fireEvent.click(screen.getByRole('button', { name: 'Добавить сотрудника' }));
  expect(await screen.findByText(/Сотрудник добавлен/)).toBeInTheDocument();
  await waitFor(() => expect(onCreated).toHaveBeenCalledOnce());
  const call = fetchMock.mock.calls.find(([path]) => path === '/api/admin/employees');
  expect(JSON.parse(String(call?.[1]?.body))).toEqual({ lastName: 'Тестов', firstName: 'Тест', middleName: 'Тестович', department: 'Проектный отдел', group: 'Группа 1', jobTitle: 'Специалист', phone: '+70000000000', email: 'test@example.test' });
  expect(call?.[1]?.headers).toMatchObject({ 'X-CSRF-TOKEN': 'test-csrf' });
});

it('после редактирования сообщает о сохранении даже при ошибке обновления списка', async () => {
  const employee = { lastName: 'Тестов', firstName: 'Тест', middleName: 'Тестович', department: 'Отдел', group: 'Группа', jobTitle: 'Специалист', phone: '', email: '' };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const path = String(input);
    if (path === '/api/admin/organization-structure') return response([]);
    if (path === '/api/auth/csrf') return response({ token: 'test-csrf' });
    if (path === '/api/admin/employees/person-1' && !init?.method) return response(employee);
    if (path === '/api/admin/employees/person-1' && init?.method === 'POST') return response({ id: 'person-1' });
    throw new Error('unexpected request');
  }));
  render(<EmployeeCreation employeeId="person-1" onCreated={vi.fn().mockRejectedValue(new Error('offline'))} />);
  await screen.findByDisplayValue('Тестов');
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить изменения' }));
  expect(await screen.findByText('Изменения сохранены. Не удалось обновить справочник; обновите страницу.')).toBeInTheDocument();
});

it.each(['network', 'server'])('при ошибке %s не утверждает, что запись не сохранена', async failure => {
  const employee = { lastName: 'Тестов', firstName: 'Тест', middleName: 'Тестович', department: 'Отдел', group: 'Группа', jobTitle: 'Специалист', phone: '', email: '' };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const path = String(input);
    if (path === '/api/admin/organization-structure') return response([]);
    if (path === '/api/auth/csrf') return response({ token: 'test-csrf' });
    if (path === '/api/admin/employees/person-1' && !init?.method) return response(employee);
    if (path === '/api/admin/employees/person-1' && init?.method === 'POST') {
      if (failure === 'network') throw new TypeError('network failure');
      return { ok: false, status: 500 } as Response;
    }
    throw new Error('unexpected request');
  }));
  render(<EmployeeCreation employeeId="person-1" onCreated={vi.fn()} />);
  await screen.findByDisplayValue('Тестов');
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить изменения' }));
  expect(await screen.findByText(/Не удалось подтвердить сохранение/)).toHaveTextContent('Проверьте данные сотрудника перед повторной попыткой.');
});
