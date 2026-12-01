import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { IdleExplanations } from './IdleExplanations';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('показывает ответ после загрузки отдельной сводки', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '1', occurredAtUtc: '2026-12-01T10:00:00Z', employee: 'Тест', computer: 'PC', text: 'Работал с документами' }] }));
  render(<IdleExplanations />);
  fireEvent.click(screen.getByRole('button', { name: 'Загрузить сводку' }));
  expect(await screen.findByText('Работал с документами')).toBeInTheDocument();
});

it('показывает текст как текст, не создавая HTML', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '2', occurredAtUtc: '2026-12-01T10:00:00Z', employee: 'Тест', computer: 'PC', text: '<img src=x onerror=alert(1)>', status: 'answered' }] }));
  const { container } = render(<IdleExplanations />);
  fireEvent.click(screen.getByRole('button', { name: 'Загрузить сводку' }));
  expect(await screen.findByText('<img src=x onerror=alert(1)>')).toBeInTheDocument();
  expect(container.querySelector('img')).toBeNull();
});

it('указывает отсутствие ответа и неизвестные границы', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '3', occurredAtUtc: '2026-12-01T10:00:00Z', employee: 'Тест', computer: 'PC', text: null, status: 'dismissed' }] }));
  render(<IdleExplanations />);
  fireEvent.click(screen.getByRole('button', { name: 'Загрузить сводку' }));
  expect(await screen.findByText('Без ответа')).toBeInTheDocument();
  expect(screen.getByText('Границы периода не определены')).toBeInTheDocument();
});
