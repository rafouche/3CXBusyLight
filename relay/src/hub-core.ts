import {
  callsFromActiveCalls,
  callsFromCallControl,
  presenceFromUsers,
  tokenExpiry,
  type CallState,
  type Presence,
} from "./pbx";

export interface TenantConfig {
  pbxUrl: string;
  clientId: string;
  extensions: "*" | string[];
}

/** What a desk client receives for busylight.getState. */
export interface StateResult {
  extension: string;
  /** "unknown" when the PBX could not be reached. */
  call: CallState | "unknown";
  /** 3CX status profile name, e.g. "Available", "Away", "Out of office". */
  profile: string | null;
  displayName: string | null;
  /** Opaque. Send it back as "since" to wait for the next change. */
  version: string;
  pbxOk: boolean;
  error: string | null;
  ts: string;
}

export interface HubIo {
  fetch(url: string, init?: RequestInit): Promise<Response>;
  now(): number;
  sleep(ms: number): Promise<void>;
}

class PbxHttpError extends Error {
  constructor(public readonly status: number, path: string) {
    super(`3CX returned HTTP ${status} for ${path}.`);
  }
}

const CALLS_TTL_MS = 900; // the whole tenant shares one call-state poll per second
const PRESENCE_TTL_MS = 5_000;
const WAIT_STEP_MS = 1_000;
const MAX_WAIT_SEC = 25;
const INTEREST_TTL_MS = 120_000; // stop polling presence for extensions nobody asked about lately
const TOKEN_RENEW_MARGIN_MS = 90_000;
const CALL_CONTROL_RETRY_MS = 10 * 60_000;
const USERS_PER_REQUEST = 15;
const PBX_TIMEOUT_MS = 8_000;

/**
 * All relay logic for one PBX, free of Cloudflare APIs so it can be unit-tested in plain Node.
 *
 * One instance serves every desk of a tenant. It is the only holder of the PBX token (3CX keeps a
 * single valid token per API client) and the only poller: two PBX requests cover any number of desks.
 * Read-only: it sends the token POST and GET requests, nothing else.
 */
export class HubCore {
  private token: { value: string; expiresAt: number } | undefined;
  private calls = new Map<string, CallState>();
  private presence = new Map<string, { value: Presence | null; at: number }>();
  private interest = new Map<string, number>();
  private inflight: Promise<void> | undefined;
  private lastAttempt = -Infinity;
  private failures = 0;
  private error: string | undefined;
  private callControlBlockedAt: number | undefined;

  constructor(
    private readonly config: TenantConfig,
    private readonly pbxSecret: string,
    private readonly io: HubIo,
  ) {}

  /**
   * Current state of an extension. With "since" (the version from a previous answer) the call waits,
   * up to waitSec, until the state differs: a long poll, so desks see changes within about a second
   * while sending only a few requests a minute.
   */
  async getState(extension: string, since?: string, waitSec = 0): Promise<StateResult> {
    const wait = Math.min(Math.max(waitSec, 0), MAX_WAIT_SEC) * 1000;
    const deadline = this.io.now() + wait;
    for (;;) {
      this.interest.set(extension, this.io.now());
      await this.refresh();
      // If this call joined a refresh that began before it arrived, its extension was not part of it.
      if (!this.presence.has(extension) && this.error === undefined) await this.refresh();
      const state = this.snapshot(extension);
      const remaining = deadline - this.io.now();
      if (!since || state.version !== since || remaining <= 0) return state;
      await this.io.sleep(Math.min(WAIT_STEP_MS, remaining));
    }
  }

  private snapshot(extension: string): StateResult {
    const presence = this.presence.get(extension)?.value;
    const pbxOk = this.error === undefined;
    const call: StateResult["call"] = pbxOk ? this.calls.get(extension) ?? "none" : "unknown";
    let error: string | null = this.error ?? null;
    if (pbxOk && presence === null) {
      error =
        `Extension ${extension} was not returned by the PBX. Check the number, and that the relay's ` +
        "API client role/department can see this user.";
    }
    return {
      extension,
      call,
      profile: presence?.profile ?? null,
      displayName: presence?.displayName ?? null,
      version: `${call}|${presence?.profile ?? ""}|${error ? "e" : "ok"}`,
      pbxOk,
      error,
      ts: new Date(this.io.now()).toISOString(),
    };
  }

  /** Brings the cache up to date. Concurrent callers share one refresh (and so one PBX round trip). */
  private refresh(): Promise<void> {
    this.inflight ??= this.doRefresh().finally(() => {
      this.inflight = undefined;
    });
    return this.inflight;
  }

  private async doRefresh(): Promise<void> {
    const now = this.io.now();
    // While the PBX is failing, back off to one attempt every 5 s instead of every second.
    const backingOff = this.failures >= 3;
    const callsDue = now - this.lastAttempt >= (backingOff ? 5_000 : CALLS_TTL_MS);

    for (const [extension, last] of this.interest) {
      if (now - last > INTEREST_TTL_MS) {
        this.interest.delete(extension);
        this.presence.delete(extension);
      }
    }
    // An extension asked about for the first time is looked up at once, so its first answer already
    // carries the real status profile; known ones are refreshed on the normal schedule.
    const stale = [...this.interest.keys()].filter((extension) => {
      const cached = this.presence.get(extension);
      return !cached || (callsDue && now - cached.at >= PRESENCE_TTL_MS);
    });
    if (!callsDue && (stale.length === 0 || backingOff)) return;

    try {
      if (callsDue) {
        this.lastAttempt = now;
        this.calls = await this.fetchCalls();
      }
      for (let i = 0; i < stale.length; i += USERS_PER_REQUEST) {
        await this.fetchPresence(stale.slice(i, i + USERS_PER_REQUEST));
      }
      this.error = undefined;
      this.failures = 0;
    } catch (err) {
      this.failures++;
      this.error = describe(err);
    }
  }

  private async fetchCalls(): Promise<Map<string, CallState>> {
    const blocked =
      this.callControlBlockedAt !== undefined &&
      this.io.now() - this.callControlBlockedAt < CALL_CONTROL_RETRY_MS;
    if (!blocked) {
      try {
        const calls = callsFromCallControl(await this.pbxGet("/callcontrol"));
        this.callControlBlockedAt = undefined;
        return calls;
      } catch (err) {
        // Call Control not enabled for the API client: use the slower ActiveCalls view and re-check later.
        if (!(err instanceof PbxHttpError) || ![400, 403, 404, 405, 422].includes(err.status)) throw err;
        this.callControlBlockedAt = this.io.now();
      }
    }
    return callsFromActiveCalls(await this.pbxGet("/xapi/v1/ActiveCalls"));
  }

  private async fetchPresence(extensions: string[]): Promise<void> {
    const filter = extensions.map((extension) => `Number eq '${extension}'`).join(" or ");
    const path =
      `/xapi/v1/Users?$filter=${encodeURIComponent(filter)}` +
      "&$select=Number,FirstName,LastName,CurrentProfileName";
    const found = presenceFromUsers(await this.pbxGet(path));
    const at = this.io.now();
    // null = asked for and not returned (wrong number, or not visible to the API client's role).
    for (const extension of extensions) this.presence.set(extension, { value: found.get(extension) ?? null, at });
  }

  private async pbxGet(pathAndQuery: string): Promise<unknown> {
    let response = await this.send(pathAndQuery, await this.getToken());
    if (response.status === 401) {
      // Token revoked early (PBX restart, or something else used the same Client ID). Renew once.
      this.token = undefined;
      response = await this.send(pathAndQuery, await this.getToken());
    }
    if (!response.ok) throw new PbxHttpError(response.status, pathAndQuery.split("?")[0] ?? pathAndQuery);
    return response.json();
  }

  private send(pathAndQuery: string, token: string): Promise<Response> {
    return this.io.fetch(this.config.pbxUrl + pathAndQuery, {
      headers: { Authorization: `Bearer ${token}`, Accept: "application/json" },
      signal: AbortSignal.timeout(PBX_TIMEOUT_MS),
    });
  }

  private async getToken(): Promise<string> {
    const now = this.io.now();
    if (this.token && now < this.token.expiresAt - TOKEN_RENEW_MARGIN_MS) return this.token.value;

    const response = await this.io.fetch(this.config.pbxUrl + "/connect/token", {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded", Accept: "application/json" },
      body: new URLSearchParams({
        client_id: this.config.clientId,
        client_secret: this.pbxSecret,
        grant_type: "client_credentials",
      }).toString(),
      signal: AbortSignal.timeout(PBX_TIMEOUT_MS),
    });
    if (!response.ok) {
      throw new Error(`3CX rejected the relay's API credentials (HTTP ${response.status}).`);
    }
    const body = (await response.json()) as { access_token?: string; expires_in?: number };
    if (!body.access_token) throw new Error("3CX token response did not contain an access_token.");
    this.token = {
      value: body.access_token,
      expiresAt: tokenExpiry(body.access_token, Number(body.expires_in ?? 0), now),
    };
    return this.token.value;
  }
}

function describe(err: unknown): string {
  if (err instanceof Error) {
    if (err.name === "TimeoutError" || err.name === "AbortError") return "The PBX did not answer in time.";
    return err.message;
  }
  return "Unknown error talking to the PBX.";
}
