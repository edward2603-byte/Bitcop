import { afterEach, expect, it, vi } from 'vitest';
import { loadDashboard } from './dashboard';

afterEach(() => vi.unstubAllGlobals());

it('ограничивает период тремя запросами, включая чтение JSON', async () => {
  const release: (() => void)[] = []; let active = 0; let peak = 0;
  const fetcher = vi.fn(async () => {
    peak = Math.max(peak, ++active);
    return { ok: true, json: () => new Promise(resolve => release.push(() => { active--; resolve([]); })) };
  });
  vi.stubGlobal('fetch', fetcher);
  const tasks = Array.from({ length: 31 }, (_, i) => loadDashboard(`2026-01-${String(i + 1).padStart(2, '0')}`));
  await vi.waitFor(() => expect(release).toHaveLength(3));
  expect(fetcher).toHaveBeenCalledTimes(3);
  for (let n = 0; n < 31; n++) {
    await vi.waitFor(() => expect(release.length).toBeGreaterThan(0)); release.shift()!();
  }
  await Promise.all(tasks);
  expect(peak).toBe(3); expect(active).toBe(0);
  expect(fetcher.mock.calls).toHaveLength(31);
});

it('отменяет ожидающий запрос, не отправляя его на сервер', async () => {
  const release: (() => void)[] = [];
  const fetcher = vi.fn(async () => ({ ok: true, json: () => new Promise(resolve => release.push(() => resolve([]))) }));
  vi.stubGlobal('fetch', fetcher);
  const busy = [loadDashboard(), loadDashboard(), loadDashboard()];
  await vi.waitFor(() => expect(release).toHaveLength(3));
  const cancellation = new AbortController();
  const queued = loadDashboard('2026-01-01', false, { signal: cancellation.signal });
  const rejected = expect(queued).rejects.toMatchObject({ name: 'AbortError' }); cancellation.abort(); await rejected;
  release.forEach(done => done()); await Promise.all(busy);
  expect(fetcher).toHaveBeenCalledTimes(3);
});

it('по умолчанию не получает сегменты и явно запрашивает детали устройства', async () => {
  const fetcher = vi.fn().mockResolvedValue({ ok: true, json: async () => [] }); vi.stubGlobal('fetch', fetcher);
  await loadDashboard(); await loadDashboard('2026-01-01', false, { includeDetails: true, deviceId: 'test-device' });
  expect(fetcher.mock.calls[0][0]).toBe('/api/dashboard?includeDetails=false');
  expect(fetcher.mock.calls[1][0]).toBe('/api/dashboard?date=2026-01-01&includeDetails=true&deviceId=test-device');
});
