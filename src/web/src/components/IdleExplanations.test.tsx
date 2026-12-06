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

it('переходит к ответам за пределами первой страницы и сохраняет раскрытие', async () => {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const offset = new URL(String(input), 'http://localhost').searchParams.get('offset');
    return { ok: true, headers: new Headers(offset === '0' ? { 'X-Next-Offset': '100' } : {}),
      json: async () => [{ eventId: offset, text: offset === '0' ? 'Первый ответ' : 'Старый ответ' }] };
  });
  vi.stubGlobal('fetch', fetchMock);
  const { container } = render(<IdleExplanations employeeId="employee-1" />);
  fireEvent.click(screen.getByText('Пояснения неактивности'));
  expect(await screen.findByText('Первый ответ')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: 'Следующие' }));
  expect(await screen.findByText('Старый ответ')).toBeInTheDocument();
  expect(container.querySelector('details')?.open).toBe(true);
  expect(screen.getByRole('button', { name: 'Следующие' })).toBeDisabled();
  fireEvent.click(screen.getByRole('button', { name: 'Предыдущие' }));
  expect(await screen.findByText('Первый ответ')).toBeInTheDocument();
  expect(fetchMock.mock.calls.map(([url]) => String(url))).toEqual([
    '/api/admin/idle-explanations?employeeId=employee-1&limit=100&offset=0',
    '/api/admin/idle-explanations?employeeId=employee-1&limit=100&offset=100',
    '/api/admin/idle-explanations?employeeId=employee-1&limit=100&offset=0'
  ]);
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
