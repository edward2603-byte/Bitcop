import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { EmployeeActions } from './EmployeeActions';
import { PendingDevicesProvider } from './PendingDevices';

const response = (data?: unknown) => ({ ok: true, status: 200, json: async () => data }) as Response;
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('создаёт код и не удаляет сотрудника без подтверждения', async () => {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const path = String(input);
    if (path === '/api/admin/devices/pending') return response([]);
    if (path === '/api/auth/csrf') return response({ token: 'csrf' });
    if (path.endsWith('/enrollment')) return response({ code: 'TEST-CODE', expiresAtUtc: '2026-12-02T10:00:00Z' });
    if (path.endsWith('/archive')) return response();
    throw new Error('unexpected request');
  });
  vi.stubGlobal('fetch', fetchMock); const prompt = vi.fn().mockReturnValue(null); vi.stubGlobal('prompt', prompt);
  render(<PendingDevicesProvider enabled><EmployeeActions id="person-id" name="Сотрудник" onChanged={() => {}} /></PendingDevicesProvider>);
  fireEvent.click(screen.getByText('Подключить агента'));
  expect(await screen.findByText('TEST-CODE')).toBeInTheDocument();
  expect(fetchMock).toHaveBeenCalledWith('/api/admin/employees/person-id/enrollment', expect.objectContaining({ method: 'POST' }));
  fireEvent.click(screen.getByText('Удалить'));
  await waitFor(() => expect(prompt).toHaveBeenCalledOnce());
  expect(fetchMock.mock.calls.some(([path]) => String(path).endsWith('/delete'))).toBe(false);
});
