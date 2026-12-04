import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { IdleExplanations } from './IdleExplanations';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it('показывает ответ после загрузки отдельной сводки', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '1', occurredAtUtc: '2026-12-01T10:00:00Z', employee: 'Тест', computer: 'PC', text: 'Работал с документами' }] }));
  render(<IdleExplanations employeeId="employee-1" />);
  fireEvent.click(screen.getByText('Пояснения неактивности'));
  expect(await screen.findByText('Работал с документами')).toBeInTheDocument();
});

it('показывает текст как текст, не создавая HTML', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '2', occurredAtUtc: '2026-12-01T10:00:00Z', employee: 'Тест', computer: 'PC', text: '<img src=x onerror=alert(1)>', status: 'answered' }] }));
  const { container } = render(<IdleExplanations employeeId="employee-1" />);
  fireEvent.click(screen.getByText('Пояснения неактивности'));
  expect(await screen.findByText('<img src=x onerror=alert(1)>')).toBeInTheDocument();
  expect(container.querySelector('img')).toBeNull();
});

it('указывает отсутствие ответа и неизвестные границы', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '3', occurredAtUtc: '2026-12-01T10:00:00Z', employee: 'Тест', computer: 'PC', text: null, status: 'dismissed' }] }));
  render(<IdleExplanations employeeId="employee-1" />);
  fireEvent.click(screen.getByText('Пояснения неактивности'));
  expect(await screen.findByText('Без ответа')).toBeInTheDocument();
  expect(screen.getByText('Границы периода не определены')).toBeInTheDocument();
});

it('показывает только часы и минуты периода без даты и слова примерно', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => [{ eventId: '4', text: 'Совещание', startUtc: '2026-12-01T10:15:00Z', endUtc: '2026-12-01T10:20:00Z', approximate: true }] }));
  render(<IdleExplanations employeeId="employee-1" />);
  fireEvent.click(screen.getByText('Пояснения неактивности'));
  expect(await screen.findByText('Совещание')).toBeInTheDocument();
  const start = new Date('2026-12-01T10:15:00Z').toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
  const end = new Date('2026-12-01T10:20:00Z').toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
  expect(screen.getByText(`${start}–${end}`)).toBeInTheDocument();
  expect(screen.getByText(`${start}–${end}`).parentElement).toBe(screen.getByText('Совещание').parentElement);
  expect(screen.queryByText(/Примерно/)).not.toBeInTheDocument();
});
