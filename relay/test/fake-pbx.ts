import type { HubIo, TenantConfig } from "../src/hub-core";
import { HubCore } from "../src/hub-core";

/** A scripted 3CX v20 PBX plus a manual clock, so long polls run instantly and deterministically. */
export class FakePbx implements HubIo {
  time = Date.UTC(2026, 11, 11, 15, 0, 0);
  requests: string[] = [];
  tokenRequests = 0;
  tokenForm = "";
  tokenCounter = 0;
  rejectToken: string | undefined;
  offline = false;
  callControlStatus = 200;
  /** GET /callcontrol body. */
  dnStates: unknown[] = [];
  /** GET /xapi/v1/ActiveCalls value array. */
  activeCalls: unknown[] = [];
  users: Record<string, { first: string; last: string; profile: string }> = {
    "105": { first: "Jane", last: "Doe", profile: "Available" },
    "106": { first: "Sam", last: "Lee", profile: "Available" },
  };
  /** Runs each time the hub sleeps; tests use it to change PBX state "while a desk is waiting". */
  onSleep: (() => void) | undefined;

  now = (): number => this.time;

  sleep = async (ms: number): Promise<void> => {
    this.time += ms;
    this.onSleep?.();
  };

  fetch = async (url: string, init?: RequestInit): Promise<Response> => {
    if (this.offline) throw new TypeError("fetch failed");
    const { pathname, searchParams } = new URL(url);
    this.requests.push(`${init?.method ?? "GET"} ${pathname}`);

    if (pathname === "/connect/token") {
      this.tokenRequests++;
      this.tokenForm = String(init?.body ?? "");
      return Response.json({ token_type: "Bearer", expires_in: 60, access_token: `token-${++this.tokenCounter}`, refresh_token: null });
    }

    const bearer = new Headers(init?.headers).get("Authorization")?.replace("Bearer ", "");
    if (!bearer || bearer === this.rejectToken) return new Response("", { status: 401 });

    if (pathname === "/callcontrol") {
      return this.callControlStatus === 200
        ? Response.json(this.dnStates)
        : new Response("", { status: this.callControlStatus });
    }
    if (pathname === "/xapi/v1/ActiveCalls") return Response.json({ value: this.activeCalls });
    if (pathname === "/xapi/v1/Users") {
      const filter = searchParams.get("$filter") ?? "";
      const wanted = [...filter.matchAll(/Number eq '(\d+)'/g)].map((m) => m[1]!);
      const value = wanted
        .filter((n) => this.users[n])
        .map((n) => ({ Number: n, FirstName: this.users[n]!.first, LastName: this.users[n]!.last, CurrentProfileName: this.users[n]!.profile }));
      return Response.json({ value });
    }
    return new Response("", { status: 404 });
  };

  hub(config: Partial<TenantConfig> = {}): HubCore {
    return new HubCore(
      { pbxUrl: "https://pbx.example.com", clientId: "busylightrelay", extensions: "*", ...config },
      "pbx-api-key",
      this,
    );
  }

  count(path: string): number {
    return this.requests.filter((r) => r.endsWith(" " + path)).length;
  }
}

export const DESK_PHONE = "sip:105@192.168.10.45:5060";
export const MOBILE_APP = "sip:105@127.0.0.1:5483;rinstance=a1b2c3-android";

/** One Call Control DN state with one call leg per (status, device) pair. */
export function dn(number: string, ...legs: Array<[status: string, device: string]>): unknown {
  return {
    dn: number,
    type: "Wextension",
    devices: [{ dn: number, device_id: DESK_PHONE, user_agent: "Yealink" }],
    participants: legs.map(([status, device], i) => ({
      id: 20 + i, status, dn: number, party_caller_name: "ACME Supply", party_dn: "10000",
      party_caller_id: "+14175550123", device_id: device, party_dn_type: "Wexternalline",
      direct_control: false, callid: 812, legid: i + 1,
    })),
  };
}
