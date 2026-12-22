// Calls to testclient-relay (dev only). The dev server forwards /relay to it (vite.config.ts), so the session
// cookie is same-origin, HttpOnly and never visible to this code.
import type { Tenant, User } from "../data/types";

export class RelayError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    message: string,
  ) {
    super(message);
  }
}

const unreachable = new RelayError(
  0,
  "RELAY_UNREACHABLE",
  "Cannot reach the sign-in service. Start it with: docker compose --profile dev up -d testclient-relay",
);

interface SessionBody {
  tenant: string;
  tenantName: string;
  userCode: string;
  name: string;
  role: string;
  portalRole: string | null;
}

async function call<T>(path: string, init?: RequestInit): Promise<T> {
  let response: Response;
  try {
    response = await fetch(path, { cache: "no-store", ...init });
  } catch {
    throw unreachable;
  }

  if (response.status === 204) {
    return undefined as T;
  }

  const body: unknown = await response.json().catch(() => null);
  if (!response.ok) {
    const error = (body as { error?: { code?: string; message?: string } } | null)?.error;
    // The dev server answers 502/504 itself when the relay is not running.
    if (!error && response.status >= 502) {
      throw unreachable;
    }
    throw new RelayError(response.status, error?.code ?? "RELAY_ERROR", error?.message ?? "The sign-in service failed.");
  }
  return body as T;
}

function toUser(body: SessionBody): User {
  return {
    userCode: body.userCode,
    name: body.name,
    role: body.role,
    portalRole: body.portalRole,
    tenant: body.tenant,
    tenantName: body.tenantName,
  };
}

/** The companies (tenants) whose users can sign in. */
export async function loadTenants(): Promise<Tenant[]> {
  const config = await call<{ tenants: { key: string; displayName: string; canSignIn?: boolean }[] }>("/relay/config");
  return config.tenants.filter((t) => t.canSignIn === true).map((t) => ({ key: t.key, name: t.displayName }));
}

/** The signed-in user, or null. */
export async function readSession(): Promise<User | null> {
  try {
    return toUser(await call<SessionBody>("/relay/session"));
  } catch (error) {
    if (error instanceof RelayError && error.status === 401) {
      return null;
    }
    throw error;
  }
}

export async function signIn(tenant: string, email: string, password: string): Promise<User> {
  return toUser(
    await call<SessionBody>("/relay/login", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ tenant, email, password }),
    }),
  );
}

export async function signOut(): Promise<void> {
  await call<void>("/relay/logout", { method: "POST" });
}
