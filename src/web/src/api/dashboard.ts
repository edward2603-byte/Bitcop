import { ApiError } from './auth';

export type DashboardRow = {
  employee: string;
  group: string;
  computer: string;
  hasDevice?: boolean;
  employeeId?: string | null;
  groupId?: string | null;
  lastSeenAtUtc: string | null;
  status: string;
  observedSeconds: number | null;
  activeSeconds: number | null;
  activityState: string;
  idleSeconds: number | null;
  unknownSeconds: number | null;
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

export async function loadDashboard(date?: string, archived = false): Promise<DashboardRow[]> {
  let response: Response;
  const query = new URLSearchParams(); if (date) query.set('date', date); if (archived) query.set('archived', 'true');
  try { response = await fetch(`/api/dashboard${query.size ? `?${query}` : ''}`, { credentials: 'include' }); }
  catch { throw new ApiError(0, 'API недоступен. Демонстрационные данные не подставляются.'); }
  if (!response.ok) throw new ApiError(response.status, response.status === 401 ? 'Требуется вход' : response.status === 403 ? 'Недостаточно прав' : `Ошибка API: ${response.status}`);
  return response.json();
}
