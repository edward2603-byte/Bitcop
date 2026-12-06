import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { EmployeeActions } from './EmployeeActions';
import { PendingDevicesProvider } from './PendingDevices';

afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

it('100 строк используют один запрос за цикл; скрытая панель не опрашивается', async () => {
  vi.useFakeTimers();
  const fetchMock = vi.fn().mockResolvedValue({ ok: true, json: async () => [] });
  vi.stubGlobal('fetch', fetchMock);
  const visible = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
  await act(async () => { render(<PendingDevicesProvider enabled>{Array.from({ length: 100 }, (_, id) =>
    <EmployeeActions key={id} id={String(id)} name="Тест" onChanged={() => {}} />)}</PendingDevicesProvider>); });
  expect(fetchMock).toHaveBeenCalledTimes(1);
  await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
  expect(fetchMock).toHaveBeenCalledTimes(2);
  visible.mockReturnValue('hidden'); fireEvent(document, new Event('visibilitychange'));
  await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
  expect(fetchMock).toHaveBeenCalledTimes(2);
  visible.mockReturnValue('visible');
  await act(async () => { fireEvent(document, new Event('visibilitychange')); });
  expect(fetchMock).toHaveBeenCalledTimes(3);
});

it('старый запрос не возвращает заявки после переключения контекста', async () => {
  let resolve!: (value: unknown) => void;
  const fetchMock = vi.fn().mockImplementationOnce(() => new Promise(r => { resolve = r; }))
    .mockResolvedValue({ ok: true, json: async () => [] });
  vi.stubGlobal('fetch', fetchMock);
  const { rerender } = render(<PendingDevicesProvider enabled><EmployeeActions id="1" name="Тест" onChanged={() => {}} /></PendingDevicesProvider>);
  rerender(<PendingDevicesProvider enabled={false}><EmployeeActions id="1" name="Тест" onChanged={() => {}} /></PendingDevicesProvider>);
  await act(async () => { resolve({ ok: true, json: async () => [{ deviceId: 'old', employeeId: '1', computerName: 'STALE-PC' }] }); });
  expect(screen.queryByText(/STALE-PC/)).not.toBeInTheDocument();
});
