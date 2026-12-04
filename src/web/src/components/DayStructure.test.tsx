import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it } from 'vitest';
import { DayStructure } from './DayStructure';
import type { DashboardRow } from '../api/dashboard';

afterEach(cleanup);
const row: DashboardRow = { employee: 'Тестовый сотрудник', group: 'Группа', employeeId: 'person-1', groupId: 'group-1', computer: 'PC', status: 'На связи', lastSeenAtUtc: null, firstSignalUtc: '2026-12-01T04:00:00Z', lastSignalUtc: '2026-12-01T08:23:00Z', activityState: 'Активен', observedSeconds: 15780, activeSeconds: 15780, idleSeconds: 0, unknownSeconds: 60 };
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
