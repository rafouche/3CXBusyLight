import type { TenantConfig } from "./hub-core";

export interface Tenant {
  id: string;
  config: TenantConfig;
  pbxSecret: string;
  relayKey: string;
}

/** "altec-main" -> "ALTEC_MAIN": the suffix of that tenant's two secret names. */
export function secretSuffix(tenantId: string): string {
  return tenantId.toUpperCase().replace(/[^A-Z0-9]/g, "_");
}

/**
 * Reads the TENANTS variable (wrangler.jsonc) and each tenant's secrets (wrangler secret put).
 * A tenant with a missing secret or bad settings is skipped, never half-loaded.
 */
export function loadTenants(env: Record<string, unknown>): Map<string, Tenant> {
  const tenants = new Map<string, Tenant>();
  let raw = env.TENANTS;
  if (typeof raw === "string") {
    try {
      raw = JSON.parse(raw);
    } catch {
      return tenants;
    }
  }
  if (!raw || typeof raw !== "object") return tenants;

  for (const [id, value] of Object.entries(raw as Record<string, Partial<TenantConfig>>)) {
    const pbxSecret = env[`PBX_SECRET_${secretSuffix(id)}`];
    const relayKey = env[`RELAY_KEY_${secretSuffix(id)}`];
    if (typeof pbxSecret !== "string" || !pbxSecret) continue;
    if (typeof relayKey !== "string" || relayKey.length < 24) continue; // refuse weak relay keys

    let pbxUrl: URL;
    try {
      pbxUrl = new URL(String(value?.pbxUrl ?? ""));
    } catch {
      continue;
    }
    if (pbxUrl.protocol !== "https:" && pbxUrl.protocol !== "http:") continue;
    if (!value?.clientId) continue;

    const extensions =
      Array.isArray(value.extensions) ? value.extensions.map(String) : ("*" as const);
    tenants.set(id, {
      id,
      config: { pbxUrl: pbxUrl.origin, clientId: String(value.clientId), extensions },
      pbxSecret,
      relayKey,
    });
  }
  return tenants;
}

export function extensionAllowed(config: TenantConfig, extension: string): boolean {
  return config.extensions === "*" || config.extensions.includes(extension);
}
