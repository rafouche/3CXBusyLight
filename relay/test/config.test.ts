import { describe, expect, it } from "vitest";
import { extensionAllowed, loadTenants, secretSuffix } from "../src/config";
import { callsFromActiveCalls, callsFromCallControl, tokenExpiry } from "../src/pbx";

const KEY = "k".repeat(32);

describe("tenant configuration", () => {
  it("loads a tenant only when both of its secrets are present", () => {
    const TENANTS = {
      "acme-main": { pbxUrl: "https://acme.3cx.us/some/path", clientId: "busylightrelay", extensions: ["105", 106] },
      incomplete: { pbxUrl: "https://other.3cx.us", clientId: "x" },
    };
    const tenants = loadTenants({ TENANTS, PBX_SECRET_ACME_MAIN: "pbx-key", RELAY_KEY_ACME_MAIN: KEY });

    expect([...tenants.keys()]).toEqual(["acme-main"]);
    const acme = tenants.get("acme-main")!;
    expect(acme.config.pbxUrl).toBe("https://acme.3cx.us");
    expect(extensionAllowed(acme.config, "106")).toBe(true);
    expect(extensionAllowed(acme.config, "107")).toBe(false);
    expect(secretSuffix("acme-main")).toBe("ACME_MAIN");
  });

  it("accepts TENANTS as a JSON string and rejects weak relay keys and bad URLs", () => {
    const TENANTS = JSON.stringify({ a: { pbxUrl: "https://a.3cx.us", clientId: "c" }, b: { pbxUrl: "ftp://b", clientId: "c" } });
    expect(loadTenants({ TENANTS, PBX_SECRET_A: "p", RELAY_KEY_A: "short" }).size).toBe(0);
    const ok = loadTenants({ TENANTS, PBX_SECRET_A: "p", RELAY_KEY_A: KEY, PBX_SECRET_B: "p", RELAY_KEY_B: KEY });
    expect([...ok.keys()]).toEqual(["a"]);
    expect(extensionAllowed(ok.get("a")!.config, "999")).toBe(true); // extensions defaults to "*"
  });
});

describe("payload helpers", () => {
  it("tolerate malformed bodies", () => {
    expect(callsFromCallControl(null).size).toBe(0);
    expect(callsFromCallControl([{ dn: "105" }]).size).toBe(0);
    expect(callsFromActiveCalls({}).size).toBe(0);
  });

  it("token expiry: JWT exp first, then expires_in as minutes or seconds", () => {
    const now = Date.UTC(2026, 11, 11, 9, 0, 0);
    const exp = Math.floor(now / 1000) + 45 * 60;
    const jwt = `${btoa('{"alg":"ES256"}')}.${btoa(JSON.stringify({ exp }))}.sig`;
    expect(tokenExpiry(jwt, 60, now)).toBe(exp * 1000);
    expect(tokenExpiry("opaque", 60, now)).toBe(now + 3_600_000);
    expect(tokenExpiry("opaque", 3600, now)).toBe(now + 3_600_000);
  });
});
