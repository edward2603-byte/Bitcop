import { fireEvent, render, screen } from '@testing-library/react';
import { expect, it } from 'vitest';
import { ActivityTimeline } from './ActivityTimeline';

it('показывает оценки, неизвестное время и отметки без догадок о причине', () => {
  render(<ActivityTimeline timeline={{ startUtc: '2026-12-01T00:00:00Z', endUtc: '2026-12-01T00:02:00Z', segments: [
    { startUtc: '2026-12-01T00:00:00Z', endUtc: '2026-12-01T00:01:00Z', kind: 'unknown' },
    { startUtc: '2026-12-01T00:01:00Z', endUtc: '2026-12-01T00:02:00Z', kind: 'active' }
  ], markers: [{ timeUtc: '2026-12-01T00:01:00Z', kind: 'system.lock' }] }} />);
  expect(screen.getByRole('img', { name: /Шкала/ })).toBeInTheDocument();
  expect(screen.getByTitle(/Неизвестно:/)).toBeInTheDocument();
  fireEvent.click(screen.getByText('Отметки событий (1)'));
  expect(screen.getByText(/Блокировка Windows/)).toBeInTheDocument();
  expect(screen.getByText(/Отсутствие отметки не доказывает/)).toBeInTheDocument();
});
