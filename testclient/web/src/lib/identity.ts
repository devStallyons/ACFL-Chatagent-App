import type { Identity, RelayConfig, TenantOption } from "./types";

export const ROLES = [
  "ADMIN",
  "SH",
  "BM",
  "ZM",
  "ZSM",
  "ASM",
  "ABM",
  "SO",
  "TSE",
  "MDD",
  "SMD",
  "DEALER",
] as const;

/** BR-API-E03-04. */
const USER_CODE = /^[A-Za-z0-9._:/-]{1,64}$/;

export const PRESET_NAME_MAX = 40;

const PRESETS_KEY = "colorfly.testclient.presets";

/** A saved identity. It holds the tenant key only: the browser never knows an identifier or secret. */
export interface Preset extends Identity {
  name: string;
}

export function isUserCode(value: string): boolean {
  return USER_CODE.test(value);
}

/** Threads belong to one USER_CODE of one tenant, so a change of this key starts a new thread. */
export function threadOwner(identity: Identity): string {
  return `${identity.tenant}|${identity.userCode}|${identity.role}`;
}

export function loadPresets(): Preset[] {
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(PRESETS_KEY) ?? "[]");
    return Array.isArray(stored) ? stored.filter(isPreset) : [];
  } catch {
    return [];
  }
}

export function savePresets(presets: Preset[]): void {
  try {
    localStorage.setItem(PRESETS_KEY, JSON.stringify(presets));
  } catch {
    // Storage can be off (private window). The presets then last until the page is closed.
  }
}

function isPreset(value: unknown): value is Preset {
  const preset = value as Partial<Record<keyof Preset, unknown>> | null;
  return (
    typeof preset === "object" &&
    preset !== null &&
    typeof preset.name === "string" &&
    typeof preset.tenant === "string" &&
    typeof preset.userCode === "string" &&
    isUserCode(preset.userCode) &&
    ROLES.some((role) => role === preset.role) &&
    typeof preset.client === "string"
  );
}

export function isAllowed(config: RelayConfig, identity: Identity): boolean {
  const tenant = config.tenants.find((option) => option.key === identity.tenant);
  if (!tenant || !isUserCode(identity.userCode)) {
    return false;
  }

  return (
    config.environment === "Development" ||
    (tenant.allowedIdentities ?? []).some(
      (allowed) => allowed.userCode === identity.userCode && allowed.role === identity.role,
    )
  );
}

/** The first identity of the tenant; without a list (Development) a synthetic one. */
export function defaultIdentity(tenant: TenantOption, client: string): Identity {
  const first = tenant.allowedIdentities?.[0];
  return {
    tenant: tenant.key,
    userCode: first?.userCode ?? "ASM-T01",
    role: first?.role ?? "ASM",
    client,
  };
}

/** First allowed preset with a role: the tenant's list, then saved presets, then in dev a synthetic code. */
export function identityForRole(
  role: string,
  current: Identity,
  config: RelayConfig,
  presets: Preset[],
): Identity | null {
  const tenant = config.tenants.find((option) => option.key === current.tenant);
  const listed = tenant?.allowedIdentities?.find((allowed) => allowed.role === role);
  const userCode =
    listed?.userCode ??
    presets.find((preset) => preset.role === role && isAllowed(config, { ...preset, tenant: current.tenant }))
      ?.userCode ??
    (config.environment === "Development" ? (role === "DEALER" ? "DLR-T001" : `${role}-T01`) : null);
  return userCode ? { ...current, userCode, role } : null;
}
