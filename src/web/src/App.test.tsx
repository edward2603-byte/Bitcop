import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import App from './App';

const response = (status: number, data?: unknown) => ({ ok: status >= 200 && status < 300, status, json: async () => data }) as Response;

describe('защищённая панель WorkControl', () => {
  afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

  it('показывает вход при отсутствии cookie', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(response(401)));
    render(<App />);
    expect(await screen.findByRole('heading', { name: 'Вход в панель' })).toBeInTheDocument();
    expect(screen.getByText(/Общедоступной регистрации нет/)).toBeInTheDocument();
  });

  it('показывает только реальные данные защищённого API', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input);
      if (path.endsWith('/api/auth/me')) return response(200, { id: '1', email: 'user@test.local', roles: ['MAIN_USER'] });
      if (path.endsWith('/api/dashboard')) return response(200, [{ employee: 'Тестовый Пользователь', group: 'Проектный отдел', computer: 'TEST-PC', lastSeenAtUtc: '2026-11-24T06:00:00Z', status: 'Нет связи', observedSeconds: 60, activeSeconds: 60, idleSeconds: 0, unknownSeconds: 3600, firstSignalUtc: '2026-11-24T06:00:00Z', lastSignalUtc: '2026-11-24T06:00:30Z', activityState: 'Нет данных' }]);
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
      if (path.endsWith('/api/dashboard')) return response(200, [{ employee: 'Новый сотрудник', group: 'Группа', computer: 'Компьютер не подключён', hasDevice: false, lastSeenAtUtc: null, status: 'Компьютер не подключён', observedSeconds: null, activeSeconds: null, idleSeconds: null, unknownSeconds: null, firstSignalUtc: null, lastSignalUtc: null, activityState: 'Нет данных', timeline: null }]);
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
      if (path.endsWith('/api/admin/devices/pending') || path.endsWith('/api/admin/employees') || path.endsWith('/api/dashboard')) return response(200, []);
      return response(404);
    }));
    const open = vi.fn(); vi.stubGlobal('open', open);
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Добавить сотрудника' }));
    expect(open).toHaveBeenCalledWith('/employees/new', 'workcontrol-employee', 'popup,width=850,height=850');
  });
});
