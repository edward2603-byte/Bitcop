import { ApiError } from './auth';

export type DashboardRow = {
  employee: string;
  group: string;
  computer: string;
  hasDevice?: boolean;
  employeeId?: string | null;
  groupId?: string | null;
  deviceId?: string | null;
  lastSeenAtUtc: string | null;
  status: string;
  observedSeconds: number | null;
  activeSeconds: number | null;
  activityState: string;
  idleSeconds: number | null;
  unknownSeconds: number | null;
  firstSignalUtc: string | null;
  lastSignalUtc: string | null;
  timeline?: ActivityTimeline | null;
  schedule?: { activeSeconds: number; idleSeconds: number; unknownSeconds: number; elapsedScheduledSeconds: number } | null;
};

export type ActivityTimeline = {
  startUtc: string;
  endUtc: string;
  fullDayEndUtc?: string | null;
  segments: { startUtc: string; endUtc: string; kind: 'active' | 'idle' | 'unknown' }[];
  markers: { timeUtc: string; kind: string }[];
  referenceMarkers?: { timeUtc: string; kind: string }[] | null;
  timeZone?: string | null;
};

let activeReports = 0;
const waitingReports: (() => void)[] = [];
async function reportSlot<T>(task: () => Promise<T>, signal?: AbortSignal): Promise<T> {
  signal?.throwIfAborted();
  await new Promise<void>((resolve, reject) => {
    const abort = () => { const index = waitingReports.indexOf(start); if (index >= 0) waitingReports.splice(index, 1); reject(new DOMException('Aborted', 'AbortError')); };
    const start = () => { signal?.removeEventListener('abort', abort); activeReports++; resolve(); };
    if (activeReports < 3) start();
    else { waitingReports.push(start); signal?.addEventListener('abort', abort, { once: true }); }
  });
  try { signal?.throwIfAborted(); return await task(); }
  finally { activeReports--; waitingReports.shift()?.(); }
}

export async function loadDashboard(date?: string, archived = false, options: { signal?: AbortSignal; includeDetails?: boolean; deviceId?: string } = {}): Promise<DashboardRow[]> {
  return reportSlot(async () => {
  let response: Response;
  const query = new URLSearchParams(); if (date) query.set('date', date); if (archived) query.set('archived', 'true');
  query.set('includeDetails', String(options.includeDetails ?? false));
  if (options.deviceId) query.set('deviceId', options.deviceId);
  try { response = await fetch(`/api/dashboard?${query}`, { credentials: 'include', signal: options.signal }); }
  catch (error) { if (options.signal?.aborted) throw error; throw new ApiError(0, 'API недоступен. Демонстрационные данные не подставляются.'); }
  if (!response.ok) throw new ApiError(response.status, response.status === 401 ? 'Требуется вход' : response.status === 403 ? 'Недостаточно прав' : `Ошибка API: ${response.status}`);
  return response.json();
  }, options.signal);
}
