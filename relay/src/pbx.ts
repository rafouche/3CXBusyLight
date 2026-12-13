// Pure helpers that turn 3CX v20 API payloads into per-extension state. No I/O in this file.

export type CallState = "none" | "ringing" | "on_call";

export interface Presence {
  profile: string;
  displayName: string;
}

// Statuses that mean "not answered yet" in XAPI ActiveCalls. Anything else on a matching call counts
// as on-call: for a busy light it is safer to show red than to miss a call in an unexpected state.
const PRE_ANSWER = new Set(["routing", "ringing", "dialing", "initiating"]);

function raise(map: Map<string, CallState>, dn: string, state: CallState): void {
  if (!dn) return;
  if (state === "on_call" || map.get(dn) !== "on_call") map.set(dn, state);
}

/**
 * Call Control API: body of GET /callcontrol, an array of DN states
 * [{ dn, type, devices, participants: [{ status: "Ringing" | "Dialing" | "Connected", ... }] }].
 * Each participant is one call leg on that extension, whatever device it is on (desk phone, web
 * client, mobile app). Extensions with no legs are simply absent from the result.
 */
export function callsFromCallControl(body: unknown): Map<string, CallState> {
  const calls = new Map<string, CallState>();
  if (!Array.isArray(body)) return calls;
  for (const entry of body) {
    const dn = String(entry?.dn ?? "");
    const participants: unknown[] = Array.isArray(entry?.participants) ? entry.participants : [];
    for (const participant of participants) {
      const status = String((participant as { status?: unknown })?.status ?? "").toLowerCase();
      raise(calls, dn, status === "ringing" ? "ringing" : "on_call");
    }
  }
  return calls;
}

/** Leading DN number of an ActiveCalls display string such as "105 Jane Doe" or "10000 Trunk (+1417...)". */
export function leadingNumber(text: unknown): string {
  const match = /^\s*(\d+)/.exec(String(text ?? ""));
  return match?.[1] ?? "";
}

/** XAPI fallback: body of GET /xapi/v1/ActiveCalls ({ value: [{ Caller, Callee, Status }] }). */
export function callsFromActiveCalls(body: unknown): Map<string, CallState> {
  const calls = new Map<string, CallState>();
  const value = (body as { value?: unknown })?.value;
  if (!Array.isArray(value)) return calls;
  for (const call of value) {
    const caller = leadingNumber(call?.Caller);
    const callee = leadingNumber(call?.Callee);
    const preAnswer = PRE_ANSWER.has(String(call?.Status ?? "").toLowerCase());
    raise(calls, caller, "on_call"); // talking, or the one dialing
    if (callee !== caller) raise(calls, callee, preAnswer ? "ringing" : "on_call");
  }
  return calls;
}

/** XAPI: body of GET /xapi/v1/Users?$select=Number,FirstName,LastName,CurrentProfileName. */
export function presenceFromUsers(body: unknown): Map<string, Presence> {
  const presence = new Map<string, Presence>();
  const value = (body as { value?: unknown })?.value;
  if (!Array.isArray(value)) return presence;
  for (const user of value) {
    const number = String(user?.Number ?? "");
    if (!number) continue;
    presence.set(number, {
      profile: String(user?.CurrentProfileName ?? ""),
      displayName: `${user?.FirstName ?? ""} ${user?.LastName ?? ""}`.trim(),
    });
  }
  return presence;
}

/**
 * When a token stops being valid (epoch ms). Prefers the JWT "exp" claim. Falls back to expires_in,
 * which 3CX documents as 3600 (seconds) but some builds return as 60 (minutes): values under 300 are
 * therefore read as minutes.
 */
export function tokenExpiry(token: string, expiresIn: number, now: number): number {
  try {
    const payload = token.split(".")[1];
    if (payload) {
      const json = JSON.parse(atob(payload.replace(/-/g, "+").replace(/_/g, "/")));
      if (typeof json.exp === "number" && json.exp * 1000 > now) return json.exp * 1000;
    }
  } catch {
    // Not a readable JWT; fall through to expires_in.
  }
  if (!(expiresIn > 0)) return now + 10 * 60_000;
  return now + (expiresIn < 300 ? expiresIn * 60_000 : expiresIn * 1000);
}
