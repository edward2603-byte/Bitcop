import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { DayStructure } from './DayStructure';
import type { DashboardRow } from '../api/dashboard';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const row: DashboardRow = { employee: 'Тестовый сотрудник', group: 'Группа', employeeId: 'person-1', groupId: 'group-1', computer: 'PC', status: 'На связи', lastSeenAtUtc: null, firstSignalUtc: '2026-12-01T04:00:00Z', lastSignalUtc: '2026-12-01T08:23:00Z', activityState: 'Активен', observedSeconds: 15780, activeSeconds: 15780, idleSeconds: 0, unknownSeconds: 60 };
it('не заменяет ошибку нового периода поздним ответом предыдущего запроса', async () => {
  let release!: (value: { ok: boolean; json: () => Promise<DashboardRow[]> }) => void;
  const fetcher = vi.fn(() => new Promise(resolve => { release = resolve; }));
  vi.stubGlobal('fetch', fetcher);
  render(<DayStructure rows={[row]} />);
  fireEvent.change(screen.getByLabelText('С'), { target: { value: '2026-12-01' } });
  fireEvent.change(screen.getByLabelText('По'), { target: { value: '2026-12-01' } });
  fireEvent.click(screen.getByText('Показать период'));
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(1));
  fireEvent.change(screen.getByLabelText('По'), { target: { value: '2026-11-30' } });
  fireEvent.click(screen.getByText('Показать период'));
  expect(screen.getByRole('status')).toHaveTextContent('Укажите корректный период');
  await act(async () => release({ ok: true, json: async () => [row] }));
  expect(screen.getByRole('status')).toHaveTextContent('Укажите корректный период');
  expect(screen.queryByText('Тестовый сотрудник — PC')).not.toBeInTheDocument();
});
it('рассчитывает активность относительно восьми часов и отдельно указывает неизвестный период', () => {
  render(<DayStructure mode="productivity" rows={[row]} />);
  expect(screen.getByText(/54,8% от 8 ч/)).toBeInTheDocument();
  expect(screen.getByText(/Неактивность по правилу: 0 ч 01 мин/)).toBeInTheDocument();
  expect(screen.getByText(/не подтверждённое отработанное время/)).toBeInTheDocument();
});
it('даёт выбрать нескольких сотрудников и фильтрует по идентификатору', () => {
  render(<DayStructure rows={[row, { ...row, employeeId: 'person-2', employee: 'Второй сотрудник', computer: 'PC2' }]} />);
  fireEvent.click(screen.getByText('Сотрудники (все)'));
  fireEvent.click(screen.getByLabelText('Второй сотрудник'));
  expect(screen.queryByText('Тестовый сотрудник — PC')).not.toBeInTheDocument();
  expect(screen.getByText('Второй сотрудник — PC2')).toBeInTheDocument();
});

it('загружает детали только при раскрытии и отменяет запрос при закрытии', async () => {
  const signals: AbortSignal[] = [];
  const fetcher = vi.fn((_url: string, init: RequestInit) => {
    signals.push(init.signal as AbortSignal);
    return new Promise((_resolve, reject) => init.signal!.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError'))));
  });
  vi.stubGlobal('fetch', fetcher);
  render(<DayStructure rows={[{ ...row, deviceId: 'device-1' }]} />);
  expect(fetcher).not.toHaveBeenCalled();
  const details = screen.getByText('Показать хронологию').closest('details')!;
  details.open = true; fireEvent(details, new Event('toggle'));
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(1));
  expect(String(fetcher.mock.calls[0][0])).toContain('includeDetails=true&deviceId=device-1');
  details.open = false; fireEvent(details, new Event('toggle'));
  await waitFor(() => expect(signals[0].aborted).toBe(true));
  expect(screen.queryByText('Не удалось обновить хронологию.')).not.toBeInTheDocument();
});
