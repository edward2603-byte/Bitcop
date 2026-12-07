import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import App from './App';

const response = (status: number, data?: unknown) => ({ ok: status >= 200 && status < 300, status, json: async () => data }) as Response;

describe('защищённая панель WorkControl', () => {
  afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

  it('останавливает автообновление скрытой вкладки и не опрашивает прошлые даты', async () => {
    let queries = 0;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).endsWith('/api/auth/me')) return response(200, { id: '1', email: 'user@test.local', roles: ['MAIN_USER'] });
      queries++; return response(200, []);
    }));
    render(<App />); await screen.findByText(/Источник: защищённый API/);
    vi.useFakeTimers();
    const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden');
    fireEvent(document, new Event('visibilitychange')); const before = queries;
    await act(async () => { await vi.advanceTimersByTimeAsync(90_000); });
    expect(queries).toBe(before);
    visibility.mockReturnValue('visible');
    await act(async () => { fireEvent(document, new Event('visibilitychange')); });
    expect(queries).toBe(before + 1);
    await act(async () => { fireEvent.change(screen.getByLabelText('Дата истории (часовой пояс сервера):'), { target: { value: '2026-01-01' } }); });
    const historical = queries;
    await act(async () => { await vi.advanceTimersByTimeAsync(90_000); });
    expect(queries).toBe(historical);
  });

  it('показывает вход при отсутствии cookie', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(response(401)));
    render(<App />);
    expect(await screen.findByRole('heading', { name: 'Вход в панель' })).toBeInTheDocument();
    expect(screen.getByText(/Общедоступной регистрации нет/)).toBeInTheDocument();
  });

  it('не показывает сводку предыдущего пользователя после нового входа', async () => {
    let signedIn = 0;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path === '/api/auth/me') return response(200, { id: String(++signedIn), email: 'user@test.local', roles: ['MAIN_USER'] });
      if (path === '/api/auth/csrf') return response(200, { token: 'synthetic' });
      if (path === '/api/auth/logout' || path === '/api/auth/login') return response(204);
      if (path.startsWith('/api/dashboard?')) return signedIn === 1
        ? response(200, [{ employeeId: 'old', employee: 'Сотрудник предыдущей сессии', group: 'Тест', computer: 'PC', hasDevice: false }])
        : new Promise<Response>(() => {});
      return response(404);
    }));
    render(<App />);
    await screen.findByText('Сотрудник предыдущей сессии');
    fireEvent.click(screen.getByRole('button', { name: 'Выйти' }));
    await screen.findByRole('heading', { name: 'Вход в панель' });
    fireEvent.change(screen.getByLabelText('Электронная почта'), { target: { value: 'next@test.local' } });
    fireEvent.change(screen.getByLabelText('Пароль'), { target: { value: 'synthetic' } });
    fireEvent.click(screen.getByRole('button', { name: 'Войти' }));
    await screen.findByRole('heading', { name: 'Общая информация по сотрудникам' });
    expect(screen.queryByText('Сотрудник предыдущей сессии')).not.toBeInTheDocument();
  });

  it('показывает только реальные данные защищённого API', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path.endsWith('/api/auth/me')) return response(200, { id: '1', email: 'user@test.local', roles: ['MAIN_USER'] });
      if (path.startsWith('/api/dashboard?')) return response(200, [{ employee: 'Тестовый Пользователь', group: 'Проектный отдел', computer: 'TEST-PC', lastSeenAtUtc: '2026-11-24T06:00:00Z', status: 'Нет связи', observedSeconds: 60, activeSeconds: 60, idleSeconds: 0, unknownSeconds: 3600, firstSignalUtc: '2026-11-24T06:00:00Z', lastSignalUtc: '2026-11-24T06:00:30Z', activityState: 'Нет данных' }]);
      return response(404);
    }));
    render(<App />);
    expect(await screen.findByText(/Источник: защищённый API/)).toBeInTheDocument();
    const row = screen.getByText('Тестовый Пользователь').closest('tr');
    expect(row).not.toBeNull(); expect(within(row!).getByText('Нет связи')).toBeInTheDocument(); expect(within(row!).getByText('Неактивность по правилу')).toBeInTheDocument();
    expect(screen.getByRole('columnheader', { name: 'Неактивность по правилу' })).toBeInTheDocument();
    expect(screen.getByText(/Они не означают время прихода, ухода или начала работы/)).toBeInTheDocument();
    expect(within(row!).getByText('1 ч 00 мин 00 с')).toBeInTheDocument();
    expect(screen.queryByText(/ДЕМОНСТРАЦИОННЫЕ ДАННЫЕ/)).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Табели' })).not.toBeInTheDocument();
  });

  it('не подставляет демо-строку при отказе API', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => String(input).endsWith('/api/auth/me')
      ? response(200, { id: '1', email: 'user@test.local', roles: ['MAIN_USER'] })
      : Promise.reject(new Error('offline'))));
    render(<App />);
    expect(await screen.findByText(/Данные не загружены/)).toBeInTheDocument();
    expect(screen.getByText(/Демонстрационные данные не подставляются/)).toBeInTheDocument();
    expect(screen.queryByText('DEMO-PC')).not.toBeInTheDocument();
  });

  it('показывает сотрудника без компьютера без вымышленных показателей', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path.endsWith('/api/auth/me')) return response(200, { id: '1', email: 'user@test.local', roles: ['MAIN_USER'] });
      if (path.startsWith('/api/dashboard?')) return response(200, [{ employee: 'Новый сотрудник', group: 'Группа', computer: 'Компьютер не подключён', hasDevice: false, lastSeenAtUtc: null, status: 'Компьютер не подключён', observedSeconds: null, activeSeconds: null, idleSeconds: null, unknownSeconds: null, firstSignalUtc: null, lastSignalUtc: null, activityState: 'Нет данных', timeline: null }]);
      return response(404);
    }));
    render(<App />);
    const row = (await screen.findByText('Новый сотрудник')).closest('tr')!;
    expect(within(row).getAllByText('Компьютер не подключён')).toHaveLength(2);
    expect(within(row).queryByText('0 ч 00 мин 00 с')).not.toBeInTheDocument();
    expect(within(row).queryByText('Показать')).not.toBeInTheDocument();
    expect(screen.getByText('Компьютеров').nextElementSibling).toHaveTextContent('0');
  });

  it('открывает добавление сотрудника в отдельном окне администратора', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path.endsWith('/api/auth/me')) return response(200, { id: '1', email: 'admin@test.local', roles: ['ADMIN'] });
      if (path.endsWith('/api/admin/devices/pending') || path.endsWith('/api/admin/employees') || path.startsWith('/api/dashboard?')) return response(200, []);
      return response(404);
    }));
    const open = vi.fn(); vi.stubGlobal('open', open);
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Добавить сотрудника' }));
    expect(open).toHaveBeenCalledWith('/employees/new', 'workcontrol-employee', 'popup,width=850,height=850');
  });

  it('показывает ошибку отзыва устройства при отказе сервера', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path === '/api/auth/me') return response(200, { id: '1', email: 'admin@test.local', roles: ['ADMIN'] });
      if (path === '/api/auth/csrf') return response(200, { token: 'synthetic' });
      if (path === '/api/admin/devices/pending') return response(200, [{ deviceId: 'device-1', employeeId: null, computerName: 'TEST-PC' }]);
      if (path === '/api/admin/devices/device-1/revoke') return response(500);
      if (path === '/api/admin/employees' || path.startsWith('/api/dashboard?')) return response(200, []);
      return response(404);
    }));
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Отозвать' }));
    expect(await screen.findByText(/Не удалось отозвать устройство/)).toBeInTheDocument();
    expect(screen.queryByText('Устройство отозвано.')).not.toBeInTheDocument();
  });

  it('показывает ошибку выхода и сохраняет текущий экран при отказе сервера', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path === '/api/auth/me') return response(200, { id: '1', email: 'user@test.local', roles: ['MAIN_USER'] });
      if (path === '/api/auth/csrf') return response(200, { token: 'synthetic' });
      if (path === '/api/auth/logout') return response(500);
      if (path.startsWith('/api/dashboard?')) return response(200, []);
      return response(404);
    }));
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Выйти' }));
    expect(await screen.findByText(/Не удалось выйти/)).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Вход в панель' })).not.toBeInTheDocument();
  });
});
