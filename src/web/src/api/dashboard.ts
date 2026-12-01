import { ApiError } from './auth';

export type DashboardRow = {
  employee: string;
  group: string;
  computer: string;
  lastSeenAtUtc: string | null;
  status: string;
  observedSeconds: number;
  activeSeconds: number;
  activityState: string;
  idleSeconds: number;
  unknownSeconds: number;
  firstSignalUtc: string | null;
  lastSignalUtc: string | null;
  timeline?: ActivityTimeline;
  schedule?: { activeSeconds: number; idleSeconds: number; unknownSeconds: number; elapsedScheduledSeconds: number } | null;
};

export type ActivityTimeline = {
  startUtc: string;
  endUtc: string;
  segments: { startUtc: string; endUtc: string; kind: 'active' | 'idle' | 'unknown' }[];
  markers: { timeUtc: string; kind: string }[];
  referenceMarkers?: { timeUtc: string; kind: string }[] | null;
  timeZone?: string | null;
};

export async function loadDashboard(date?: string): Promise<DashboardRow[]> {
  let response: Response;
  try { response = await fetch(`/api/dashboard${date ? `?date=${encodeURIComponent(date)}` : ''}`, { credentials: 'include' }); }
  catch { throw new ApiError(0, 'API недоступен. Демонстрационные данные не подставляются.'); }
  if (!response.ok) throw new ApiError(response.status, response.status === 401 ? 'Требуется вход' : response.status === 403 ? 'Недостаточно прав' : `Ошибка API: ${response.status}`);
  return response.json();
}
