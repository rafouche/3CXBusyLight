// A tiny stand-in for a 3CX v20 PBX, for trying the relay and the desk app without a real phone system.
//
//   node test/mock-pbx.mjs            listens on http://127.0.0.1:9911
//
// Change what extension 105 is doing (PowerShell):
//   Invoke-RestMethod -Method Post http://127.0.0.1:9911/_set -Body '{"call":"ringing"}'
//   Invoke-RestMethod -Method Post http://127.0.0.1:9911/_set -Body '{"call":"connected"}'
//   Invoke-RestMethod -Method Post http://127.0.0.1:9911/_set -Body '{"call":"none","profile":"Out of office"}'
// GET /_stats shows how many requests the relay has made.
import { createServer } from "node:http";

const state = { call: "none", profile: "Available" };
const stats = { token: 0, callcontrol: 0, users: 0 };

function send(res, status, body) {
  res.writeHead(status, { "Content-Type": "application/json" });
  res.end(JSON.stringify(body));
}

createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  let body = "";
  for await (const chunk of req) body += chunk;

  if (url.pathname === "/_set") {
    Object.assign(state, JSON.parse(body || "{}"));
    return send(res, 200, state);
  }
  if (url.pathname === "/_stats") return send(res, 200, stats);

  if (url.pathname === "/connect/token") {
    stats.token++;
    return send(res, 200, { token_type: "Bearer", expires_in: 60, access_token: "mock-token", refresh_token: null });
  }
  if (req.headers.authorization !== "Bearer mock-token") return send(res, 401, {});

  if (url.pathname === "/callcontrol") {
    stats.callcontrol++;
    const status = { ringing: "Ringing", connected: "Connected", dialing: "Dialing" }[state.call];
    const participants = status
      ? [{ id: 23, status, dn: "105", party_caller_id: "+14175550123", device_id: "sip:105@127.0.0.1:5483;rinstance=mobile", callid: 812, legid: 1 }]
      : [];
    return send(res, 200, [{ dn: "105", type: "Wextension", devices: [], participants }]);
  }
  if (url.pathname === "/xapi/v1/Users") {
    stats.users++;
    const wanted = (url.searchParams.get("$filter") ?? "").includes("'105'");
    return send(res, 200, { value: wanted ? [{ Number: "105", FirstName: "Jane", LastName: "Doe", CurrentProfileName: state.profile }] : [] });
  }
  send(res, 404, {});
}).listen(9911, "127.0.0.1", () => console.log("Mock 3CX PBX on http://127.0.0.1:9911 (extension 105)"));
