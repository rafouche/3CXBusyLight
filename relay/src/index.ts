import { DurableObject } from "cloudflare:workers";
import { extensionAllowed, loadTenants, type Tenant } from "./config";
import { HubCore, type StateResult } from "./hub-core";

export interface Env {
  PBX_HUB: DurableObjectNamespace<PbxHub>;
  [name: string]: unknown;
}

/**
 * One instance per tenant (PBX). Being a single instance is the point: it is the one place that holds
 * the PBX token and polls the PBX, however many desks are waiting on it.
 */
export class PbxHub extends DurableObject<Env> {
  private core: HubCore | undefined;

  async getState(tenantId: string, extension: string, since: string | undefined, waitSec: number): Promise<StateResult> {
    if (!this.core) {
      const tenant = loadTenants(this.env).get(tenantId);
      if (!tenant) throw new Error(`Tenant ${tenantId} is not configured.`);
      this.core = new HubCore(tenant.config, tenant.pbxSecret, {
        fetch: (url, init) => fetch(url, init),
        now: () => Date.now(),
        sleep: (ms) => scheduler.wait(ms),
      });
    }
    return this.core.getState(extension, since, waitSec);
  }
}

// JSON-RPC 2.0 over POST /rpc. The Worker itself keeps no state between requests.
const RPC = {
  parseError: -32700,
  invalidRequest: -32600,
  methodNotFound: -32601,
  invalidParams: -32602,
  internal: -32603,
  unauthorized: -32001,
  forbidden: -32002,
} as const;

function reply(id: unknown, body: { result: unknown } | { error: { code: number; message: string } }, status = 200): Response {
  return Response.json({ jsonrpc: "2.0", id: id ?? null, ...body }, {
    status,
    headers: { "Cache-Control": "no-store" },
  });
}

async function sha256(text: string): Promise<Uint8Array> {
  return new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));
}

/** Finds the tenant whose relay key was presented. Compares digests in constant time. */
async function authenticate(request: Request, tenants: Map<string, Tenant>): Promise<Tenant | undefined> {
  const header = request.headers.get("Authorization") ?? "";
  if (!header.startsWith("Bearer ")) return undefined;
  const presented = await sha256(header.slice(7).trim());
  let match: Tenant | undefined;
  for (const tenant of tenants.values()) {
    const expected = await sha256(tenant.relayKey);
    let diff = 0;
    for (let i = 0; i < expected.length; i++) diff |= expected[i]! ^ presented[i]!;
    if (diff === 0) match = tenant;
  }
  return match;
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    if (url.pathname === "/health" && request.method === "GET") {
      return Response.json({ ok: true, service: "busylight-relay" });
    }
    if (url.pathname !== "/rpc" || request.method !== "POST") {
      return new Response("Not found", { status: 404 });
    }

    const tenant = await authenticate(request, loadTenants(env));
    if (!tenant) {
      return reply(null, { error: { code: RPC.unauthorized, message: "Relay key missing or not recognised." } }, 401);
    }

    let call: { jsonrpc?: unknown; id?: unknown; method?: unknown; params?: Record<string, unknown> };
    try {
      call = await request.json();
    } catch {
      return reply(null, { error: { code: RPC.parseError, message: "Body is not valid JSON." } });
    }
    if (!call || typeof call !== "object" || Array.isArray(call) || call.jsonrpc !== "2.0" || typeof call.method !== "string") {
      return reply(null, { error: { code: RPC.invalidRequest, message: "Expected one JSON-RPC 2.0 request object." } });
    }

    if (call.method === "busylight.ping") {
      return reply(call.id, { result: { ok: true, tenant: tenant.id } });
    }
    if (call.method !== "busylight.getState") {
      return reply(call.id, { error: { code: RPC.methodNotFound, message: `Unknown method ${call.method}.` } });
    }

    const params = call.params ?? {};
    const extension = String(params.extension ?? "");
    if (!/^\d{1,10}$/.test(extension)) {
      return reply(call.id, { error: { code: RPC.invalidParams, message: "params.extension must be an extension number." } });
    }
    if (!extensionAllowed(tenant.config, extension)) {
      return reply(call.id, { error: { code: RPC.forbidden, message: `Extension ${extension} is not enabled on the relay for this tenant.` } });
    }
    const since = typeof params.since === "string" && params.since.length <= 200 ? params.since : undefined;
    const waitSec = Number.isFinite(Number(params.waitSec)) ? Number(params.waitSec) : 0;

    try {
      const hub = env.PBX_HUB.get(env.PBX_HUB.idFromName(tenant.id));
      return reply(call.id, { result: await hub.getState(tenant.id, extension, since, waitSec) });
    } catch (err) {
      console.error("getState failed", tenant.id, err instanceof Error ? err.message : err);
      return reply(call.id, { error: { code: RPC.internal, message: "Relay error. See the Worker logs." } });
    }
  },
} satisfies ExportedHandler<Env>;
