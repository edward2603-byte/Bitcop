export class ApiError extends Error {
  constructor(public status: number, message: string) { super(message); }
}

export type CurrentUser = { id: string; email: string; roles: string[] };
export type PendingDevice = { deviceId: string; computerName: string; status: string; createdAtUtc: string; employeeId: string | null };
export type EmployeeDevice = { deviceId: string; computerName: string; status: string; lastSeenAtUtc: string | null };
export type EmployeeOption = { id: string; displayName: string; group: string };
export type WorkGroupOption = { id: string; name: string };
export type EmployeeInput = { lastName: string; firstName: string; middleName: string; department: string; group: string; jobTitle: string; phone: string; email: string };
export type DepartmentOption = { name: string; groups: string[] };

async function request(path: string, init?: RequestInit) {
  const response = await fetch(path, { credentials: 'include', ...init });
  if (!response.ok) throw new ApiError(response.status, response.status === 401 ? 'Требуется вход' : response.status === 403 ? 'Недостаточно прав' : `Ошибка API: ${response.status}`);
  return response;
}

async function csrfToken() {
  const response = await request('/api/auth/csrf');
  return (await response.json() as { token: string }).token;
}

export async function postWithCsrf(path: string, body?: unknown) {
  const token = await csrfToken();
  return request(path, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
}

export async function login(email: string, password: string) { await postWithCsrf('/api/auth/login', { email, password }); }
export async function logout() { await postWithCsrf('/api/auth/logout'); }
export async function getCurrentUser(): Promise<CurrentUser> { return request('/api/auth/me').then(r => r.json()); }
export async function createEnrollment(): Promise<{ code: string; expiresAtUtc: string }> { return postWithCsrf('/api/admin/enrollments').then(r => r.json()); }
export async function getPendingDevices(signal?: AbortSignal): Promise<PendingDevice[]> { return request('/api/admin/devices/pending', { signal }).then(r => r.json()); }
export async function getEmployees(): Promise<EmployeeOption[]> { return request('/api/admin/employees').then(r => r.json()); }
export async function getWorkGroups(): Promise<WorkGroupOption[]> { return request('/api/admin/work-groups').then(r => r.json()); }
export async function getOrganizationStructure(): Promise<DepartmentOption[]> { return request('/api/admin/organization-structure').then(r => r.json()); }
export async function createEmployee(employee: EmployeeInput): Promise<EmployeeOption> { return postWithCsrf('/api/admin/employees', employee).then(r => r.json()); }
export async function getEmployee(id: string): Promise<EmployeeInput> { return request(`/api/admin/employees/${id}`).then(r => r.json()); }
export async function updateEmployee(id: string, employee: EmployeeInput): Promise<EmployeeOption> { return postWithCsrf(`/api/admin/employees/${id}`, employee).then(r => r.json()); }
export async function archiveEmployee(id: string) { await postWithCsrf(`/api/admin/employees/${id}/archive`); }
export async function deleteEmployee(id: string) { await postWithCsrf(`/api/admin/employees/${id}/delete`, { confirmation: 'DELETE' }); }
export async function getEmployeeDevices(id: string): Promise<EmployeeDevice[]> { return request(`/api/admin/employees/${id}/devices`).then(r => r.json()); }
export async function createEmployeeEnrollment(id: string): Promise<{ code: string; expiresAtUtc: string }> { return postWithCsrf(`/api/admin/employees/${id}/enrollment`).then(r => r.json()); }
export async function approveDevice(deviceId: string, employeeId: string) { await postWithCsrf(`/api/admin/devices/${deviceId}/approve`, { employeeId }); }
export async function revokeDevice(deviceId: string) { await postWithCsrf(`/api/admin/devices/${deviceId}/revoke`); }
