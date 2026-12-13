import { describe, expect, it } from "vitest";
import { DESK_PHONE, FakePbx, MOBILE_APP, dn } from "./fake-pbx";

describe("extension state from mocked 3CX responses", () => {
  it("Available: no call legs, profile Available", async () => {
    const pbx = new FakePbx();
    const state = await pbx.hub().getState("105");
    expect(state).toMatchObject({ extension: "105", call: "none", profile: "Available", displayName: "Jane Doe", pbxOk: true, error: null });
  });

  it("Ringing: inbound call alerting on desk phone and mobile app", async () => {
    const pbx = new FakePbx();
    pbx.dnStates = [dn("105", ["Ringing", DESK_PHONE], ["Ringing", MOBILE_APP])];
    expect((await pbx.hub().getState("105")).call).toBe("ringing");
  });

  it("Active mobile call: answered on the 3CX mobile app", async () => {
    const pbx = new FakePbx();
    pbx.dnStates = [dn("105", ["Connected", MOBILE_APP])];
    expect((await pbx.hub().getState("105")).call).toBe("on_call");
  });

  it("Dialing out counts as on a call; a connected leg beats a second call ringing", async () => {
    const pbx = new FakePbx();
    pbx.dnStates = [dn("105", ["Dialing", MOBILE_APP]), dn("106", ["Ringing", DESK_PHONE], ["Connected", MOBILE_APP])];
    const hub = pbx.hub();
    expect((await hub.getState("105")).call).toBe("on_call");
    expect((await hub.getState("106")).call).toBe("on_call");
  });

  it("DND: profile 'Out of office' is passed through with no call", async () => {
    const pbx = new FakePbx();
    pbx.users["105"]!.profile = "Out of office";
    expect(await pbx.hub().getState("105")).toMatchObject({ call: "none", profile: "Out of office" });
  });

  it("unknown extension gives a clear error, not a fake Available", async () => {
    const pbx = new FakePbx();
    const state = await pbx.hub().getState("999");
    expect(state.pbxOk).toBe(true);
    expect(state.error).toContain("Extension 999 was not returned");
  });
});

describe("ActiveCalls fallback when Call Control is not granted", () => {
  it("maps ringing, talking and dialing, and ignores look-alike numbers", async () => {
    const pbx = new FakePbx();
    pbx.callControlStatus = 403;
    pbx.activeCalls = [
      { Id: 1, Caller: "10000 Main Trunk (+14175550123)", Callee: "105 Jane Doe", Status: "Routing" },
      { Id: 2, Caller: "106 Sam Lee", Callee: "10000 Main Trunk (4175550199)", Status: "Routing" },
      { Id: 3, Caller: "1050 Bob Roe", Callee: "205 Al Poe", Status: "Talking" },
    ];
    const hub = pbx.hub();
    expect((await hub.getState("105")).call).toBe("ringing");
    expect((await hub.getState("106")).call).toBe("on_call");

    // The decision is remembered: later polls go straight to ActiveCalls...
    const before = pbx.count("/callcontrol");
    pbx.time += 5_000;
    await hub.getState("105");
    expect(pbx.count("/callcontrol")).toBe(before);

    // ...and Call Control is tried again after ten minutes.
    pbx.callControlStatus = 200;
    pbx.time += 10 * 60_000;
    await hub.getState("105");
    expect(pbx.count("/callcontrol")).toBe(before + 1);
  });
});

describe("one PBX connection shared by every desk", () => {
  it("many desks asking at once cause one token and one call-state request", async () => {
    const pbx = new FakePbx();
    const hub = pbx.hub();
    const states = await Promise.all(Array.from({ length: 20 }, (_, i) => hub.getState(i % 2 ? "105" : "106")));

    expect(states.every((s) => s.pbxOk && s.profile === "Available")).toBe(true);
    expect(pbx.tokenRequests).toBe(1);
    expect(pbx.count("/callcontrol")).toBe(1);
    expect(pbx.tokenForm).toBe("client_id=busylightrelay&client_secret=pbx-api-key&grant_type=client_credentials");
  });

  it("call state is cached for about a second; presence for five", async () => {
    const pbx = new FakePbx();
    const hub = pbx.hub();
    await hub.getState("105");
    pbx.time += 500;
    await hub.getState("105");
    expect(pbx.count("/callcontrol")).toBe(1);

    pbx.time += 1_000;
    await hub.getState("105");
    expect(pbx.count("/callcontrol")).toBe(2);
    expect(pbx.count("/xapi/v1/Users")).toBe(1);

    pbx.time += 5_000;
    await hub.getState("105");
    expect(pbx.count("/xapi/v1/Users")).toBe(2);
  });

  it("token is reused for most of its hour, then renewed; a 401 renews it immediately", async () => {
    const pbx = new FakePbx();
    const hub = pbx.hub();
    await hub.getState("105");
    pbx.time += 30 * 60_000;
    await hub.getState("105");
    expect(pbx.tokenRequests).toBe(1);

    pbx.time += 29 * 60_000; // inside the 90-second renewal margin of a 60-minute token
    await hub.getState("105");
    expect(pbx.tokenRequests).toBe(2);

    pbx.rejectToken = "token-2"; // PBX restarted
    pbx.time += 2_000;
    expect((await hub.getState("105")).pbxOk).toBe(true);
    expect(pbx.tokenRequests).toBe(3);
  });
});

describe("long poll", () => {
  it("returns as soon as the state changes", async () => {
    const pbx = new FakePbx();
    const hub = pbx.hub();
    const first = await hub.getState("105");
    const started = pbx.time;

    let sleeps = 0;
    pbx.onSleep = () => {
      if (++sleeps === 3) pbx.dnStates = [dn("105", ["Ringing", MOBILE_APP])];
    };
    const next = await hub.getState("105", first.version, 20);

    expect(next.call).toBe("ringing");
    expect(next.version).not.toBe(first.version);
    expect(pbx.time - started).toBe(3_000);
  });

  it("returns the unchanged state when the wait runs out, and never waits past 25 s", async () => {
    const pbx = new FakePbx();
    const hub = pbx.hub();
    const first = await hub.getState("105");
    const started = pbx.time;
    const next = await hub.getState("105", first.version, 600);
    expect(next.version).toBe(first.version);
    expect(pbx.time - started).toBe(25_000);
  });

  it("a status-profile change also ends the wait", async () => {
    const pbx = new FakePbx();
    const hub = pbx.hub();
    const first = await hub.getState("105");
    pbx.onSleep = () => { pbx.users["105"]!.profile = "Away"; };
    const next = await hub.getState("105", first.version, 20);
    expect(next.profile).toBe("Away");
  });
});

describe("PBX outage", () => {
  it("reports unknown instead of stale state, backs off, and recovers", async () => {
    const pbx = new FakePbx();
    pbx.dnStates = [dn("105", ["Connected", MOBILE_APP])];
    const hub = pbx.hub();
    const live = await hub.getState("105");
    expect(live.call).toBe("on_call");

    pbx.offline = true;
    pbx.time += 1_000;
    const down = await hub.getState("105", live.version, 20); // returns at once: the state changed
    expect(down).toMatchObject({ call: "unknown", pbxOk: false });
    expect(down.error).toBeTruthy();

    // While down, the PBX is retried every 5 s, not every second.
    for (let i = 0; i < 5; i++) { pbx.time += 1_000; await hub.getState("105"); }
    const attempts = pbx.requests.length;
    for (let i = 0; i < 4; i++) { pbx.time += 1_000; await hub.getState("105"); }
    expect(pbx.requests.length).toBe(attempts);

    pbx.offline = false;
    pbx.time += 5_000;
    expect(await hub.getState("105")).toMatchObject({ call: "on_call", pbxOk: true, error: null });
  });
});
