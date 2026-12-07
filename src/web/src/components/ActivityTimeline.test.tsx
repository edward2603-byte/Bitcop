import { fireEvent, render, screen } from '@testing-library/react';
import { expect, it } from 'vitest';
import { ActivityTimeline } from './ActivityTimeline';

it('показывает оценки, неизвестное время и отметки без догадок о причине', () => {
  render(<ActivityTimeline timeline={{ startUtc: '2026-12-01T00:00:00Z', endUtc: '2026-12-01T00:02:00Z', segments: [
    { startUtc: '2026-12-01T00:00:00Z', endUtc: '2026-12-01T00:01:00Z', kind: 'unknown' },
    { startUtc: '2026-12-01T00:01:00Z', endUtc: '2026-12-01T00:02:00Z', kind: 'active' }
  ], markers: [{ timeUtc: '2026-12-01T00:01:00Z', kind: 'system.lock' }, { timeUtc: '2026-12-01T00:01:10Z', kind: 'delivery.unavailable' }, { timeUtc: '2026-12-01T00:01:20Z', kind: 'delivery.restored' }] }} />);
  expect(screen.getByRole('img', { name: /Шкала/ })).toBeInTheDocument();
  expect(screen.getByLabelText('Часовая шкала').children).toHaveLength(24);
  expect(screen.getByTitle(/Неактивность по правилу \(сигналов нет\):/)).toHaveStyle({ width: `${100 / 1440}%` });
  expect(screen.getByTitle(/Неактивность по правилу \(сигналов нет\):/)).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: '12×' }));
  expect(screen.getByRole('img', { name: /Шкала/ }).parentElement).toHaveStyle({ width: '1200%' });
  fireEvent.click(screen.getByText('Интервалы подробно (2)'));
  expect(screen.getAllByText(/0 ч 1 мин 0 с/)).toHaveLength(2);
  fireEvent.click(screen.getByText('Отметки событий (1)'));
  expect(screen.getByText(/Блокировка Windows/)).toBeInTheDocument();
  expect(screen.queryByTitle(/Доставка/)).not.toBeInTheDocument();
  expect(screen.queryByText(/Доставка событий недоступна/)).not.toBeInTheDocument();
  expect(screen.getByText(/Отсутствие отметки не доказывает/)).toBeInTheDocument();
});

it.each([
  ['2026-03-08T05:00:00Z', '2026-03-09T04:00:00Z', 23],
  ['2026-11-01T04:00:00Z', '2026-11-02T05:00:00Z', 25]
] as const)('масштабирует сутки перевода часов: %s — %s', (start, end, hours) => {
  const view = render(<ActivityTimeline timeline={{ startUtc: start, endUtc: end, fullDayEndUtc: end,
    segments: [{ startUtc: start, endUtc: end, kind: 'active' }], markers: [] }} />);
  expect(view.container.querySelector('[aria-label="Часовая шкала"]')!.children).toHaveLength(hours);
  expect(view.container.querySelector('.timeline-active')).toHaveStyle({ width: '100%' });
});

it('не закрашивает оставшуюся часть текущих сокращённых суток', () => {
  const view = render(<ActivityTimeline timeline={{ startUtc: '2026-03-08T05:00:00Z', endUtc: '2026-03-08T13:00:00Z',
    fullDayEndUtc: '2026-03-09T04:00:00Z', segments: [{ startUtc: '2026-03-08T05:00:00Z', endUtc: '2026-03-08T13:00:00Z', kind: 'active' }], markers: [] }} />);
  expect(view.container.querySelector('[aria-label="Часовая шкала"]')!.children).toHaveLength(23);
  expect(view.container.querySelector('.timeline-active')).toHaveStyle({ width: `${100 * 8 / 23}%` });
});

it('поддерживает ответ прежнего сервера без границы суток', () => {
  const view = render(<ActivityTimeline timeline={{ startUtc: '2026-01-01T00:00:00Z', endUtc: '2026-01-01T08:00:00Z',
    segments: [{ startUtc: '2026-01-01T00:00:00Z', endUtc: '2026-01-01T08:00:00Z', kind: 'active' }], markers: [] }} />);
  expect(view.container.querySelector('[aria-label="Часовая шкала"]')!.children).toHaveLength(24);
});
