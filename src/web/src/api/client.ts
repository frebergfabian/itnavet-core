// Tunn klient mot /api/v1. Sessionen bärs av en HttpOnly-cookie som JavaScript inte kan
// läsa. CSRF-token hålls endast i minnet (aldrig i localStorage) och hämtas på nytt när
// identiteten ändras.

export interface Problem {
  status: number;
  title?: string;
  detail?: string;
  correlationId?: string;
  errors?: Record<string, string[]>;
}

export class ApiError extends Error {
  constructor(public readonly problem: Problem) {
    super(problem.detail ?? problem.title ?? `HTTP ${problem.status}`);
  }
}

export class NetworkError extends Error {}

let csrfToken: string | null = null;
let onUnauthorized: (() => void) | null = null;

export function setUnauthorizedHandler(handler: () => void) {
  onUnauthorized = handler;
}

export function resetCsrf() {
  csrfToken = null;
}

async function ensureCsrf(): Promise<string> {
  if (csrfToken) return csrfToken;
  const body = await request<{ token: string }>("GET", "/api/v1/auth/csrf");
  csrfToken = body.token;
  return csrfToken;
}

async function request<T>(method: string, url: string, body?: unknown, retry = true): Promise<T> {
  const headers: Record<string, string> = { Accept: "application/json" };
  if (body !== undefined) headers["Content-Type"] = "application/json";
  if (method !== "GET") headers["X-CSRF-TOKEN"] = await ensureCsrf();

  let response: Response;
  try {
    response = await fetch(url, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      credentials: "same-origin",
      cache: "no-store",
    });
  } catch {
    throw new NetworkError("offline");
  }

  if (response.status === 204) return undefined as T;

  const isJson = response.headers.get("Content-Type")?.includes("json") ?? false;
  const payload: unknown = isJson ? await response.json() : undefined;

  if (!response.ok) {
    const problem = { status: response.status, ...(payload as object) } as Problem;
    // En utgången CSRF-token (t.ex. efter inloggning) hämtas om en gång.
    if (response.status === 400 && retry && problem.title?.includes("CSRF")) {
      csrfToken = null;
      return request<T>(method, url, body, false);
    }
    if (response.status === 401 && !url.startsWith("/api/v1/auth/")) onUnauthorized?.();
    throw new ApiError(problem);
  }

  return payload as T;
}

export const api = {
  get: <T>(url: string) => request<T>("GET", url),
  post: <T>(url: string, body: unknown = {}) => request<T>("POST", url, body),
  delete: <T>(url: string) => request<T>("DELETE", url),
};

export interface Me {
  id: string;
  userName: string;
  displayName: string;
  mfaEnabled: boolean;
  remainingRecoveryCodes: number;
  permissions: string[];
  sessionExpiresAt: string;
  idleTimeoutMinutes: number;
}

export interface SessionInfo {
  id: string;
  current: boolean;
  createdAt: string;
  lastSeenAt: string;
  expiresAt: string;
  authMethods: string;
  ipAddress: string | null;
  userAgent: string | null;
}

export interface AuditRecord {
  eventId: string;
  occurredAt: string;
  actorKind: string;
  actorUserId: string | null;
  actorUserName: string | null;
  technicalIdentity: string | null;
  operation: string;
  resourceType: string | null;
  resourceId: string | null;
  outcome: string;
  correlationId: string | null;
  ipAddress: string | null;
  details: string | null;
}

export interface SystemStatus {
  version: string;
  environment: string;
  status: string;
  bootstrapCompleted: boolean;
  checks: { name: string; status: string; description: string | null }[];
  checkedAt: string;
}
