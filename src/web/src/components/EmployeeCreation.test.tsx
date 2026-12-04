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
