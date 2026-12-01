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
