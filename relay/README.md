# Busylight relay (Cloudflare Worker)

One small Worker that sits between every desk and the client's 3CX PBX.

```
Desk PCs (3CXBusyLight.exe)                 busylight-relay (Cloudflare)               3CX v20 PBX
---------------------------                 ----------------------------               -----------
POST /rpc  busylight.getState   ------->    Worker: checks relay key, routes    
  (long poll, relay key only)               to that tenant's Durable Object
                                            PbxHub (one per PBX):               ---->  POST /connect/token
                                              - holds the single PBX token      ---->  GET  /callcontrol        (all extensions, 1/sec)
                                              - one shared poll for all desks   ---->  GET  /xapi/v1/Users      (status profiles, 1/5 sec)
```

Why this instead of each PC talking to 3CX:

- **No PBX credentials on desktops.** A desk holds only a relay key. That key can read
  "ringing / on a call / status profile" for the site's extensions and nothing else. The 3CX API key
  lives only in Cloudflare as a Worker secret.
- **One API client per PBX**, not one per desk. Adding a desk needs no 3CX change (as long as the
  extension is monitored, see step 1).
- **PBX load does not grow with desks.** 2 or 200 desks cause the same ~1 request per second.
- **Fast.** Desks long-poll: the relay answers the moment the state changes (measured locally: 10
  waiting desks all answered within 0.1 s of a change).
- **Multi-tenant.** One deployment serves every client PBX; each has its own relay key.

The relay is read-only towards 3CX: the token POST plus GET requests.

## Prerequisites

1. 3CX V20, **8SC or larger Enterprise / AI Edition** licence (needed for Integrations > API).
2. A Cloudflare account. The free plan is enough to trial one site; use **Workers Paid** for
   production (see Cost).
3. Node.js 20+ on the engineer's PC. Then, in this folder: `npm install`
4. `npx wrangler login`

## Deploy / add a client (SOP)

Order matters: 3CX API client first, then Worker config, then secrets, then desks.

### 1. Create the API client in 3CX

1. Sign in to the 3CX Web Client as **System Owner** > **Admin** > **Integrations > API** > **Add**.
2. **Client ID:** `busylightrelay`.
3. Tick **3CX Configuration API Access** (reads status profiles).
4. Tick **Enable access to the 3CX Call Control API** (reads live call state).
5. Under **"Specify additional extensions you want to monitor using the API"** select **every
   extension that will get a light** (select all users if the client may add lights later). An
   extension that is not selected shows as never on a call.
6. **Department and Role:** the lowest role that can see those users. Start low; if step 5 of this SOP
   reports "Extension N was not returned by the PBX", raise the role one step.
7. **Save**, and copy the **API key** (shown once) into the password manager.

Do not reuse this API client for anything else: 3CX keeps a single valid token per client, and a second
program using it would keep logging the relay out.

### 2. Add the tenant to `wrangler.jsonc`

```jsonc
"TENANTS": {
  "acme": { "pbxUrl": "https://acme.3cx.us", "clientId": "busylightrelay", "extensions": "*" }
}
```

`extensions` is `"*"` or a list such as `["105", "106"]` to limit which extensions desks may ask about.
Remove the `example` tenant.

### 3. Deploy

```powershell
npm test            # 18 unit tests
npx wrangler deploy
```

Note the URL it prints (`https://busylight-relay.<account>.workers.dev`), or attach a custom domain in
the Cloudflare dashboard.

### 4. Set the two secrets for the tenant

The name suffix is the tenant ID in upper case, with anything that is not a letter or digit replaced by
`_` (`acme` -> `ACME`, `acme-west` -> `ACME_WEST`).

```powershell
# Generate a relay key (PowerShell 7) and save it in the password manager:
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))

npx wrangler secret put PBX_SECRET_ACME     # paste the 3CX API key from step 1
npx wrangler secret put RELAY_KEY_ACME      # paste the relay key (24+ characters, or the tenant is ignored)
```

A tenant is live only when both secrets exist.

### 5. Verify

```powershell
$relay = 'https://busylight-relay.<account>.workers.dev'
$h = @{ Authorization = 'Bearer <relay key>' }
Invoke-RestMethod "$relay/health"
Invoke-RestMethod "$relay/rpc" -Method Post -Headers $h -ContentType 'application/json' `
  -Body '{"jsonrpc":"2.0","id":1,"method":"busylight.getState","params":{"extension":"105"}}' |
  Select-Object -ExpandProperty result
```

Expected: `call = none`, `profile = Available`, the user's name, `pbxOk = True`, `error` empty.
Then call extension 105 and run it again: `call = ringing`, then `on_call` once answered.

| Result | Meaning |
|---|---|
| HTTP 401 | Relay key wrong, shorter than 24 characters, or a secret is missing for the tenant. |
| `error: 3CX rejected the relay's API credentials` | `clientId` or `PBX_SECRET_*` wrong. |
| `error: Extension N was not returned by the PBX` | Wrong number, or the API client's role cannot see that user. |
| `call` stays `none` during a call | The extension is not in the API client's monitored extensions (step 1.5). |
| JSON-RPC error -32002 | The extension is not in the tenant's `extensions` list. |

### 6. Install the desks

See the main README. Each desk needs only the relay URL, the relay key, and its extension number.

### Rollback

- Bad deploy: `npx wrangler rollback`.
- Remove a client: delete its entry from `TENANTS`, deploy, `npx wrangler secret delete` both secrets,
  and delete the API client in 3CX.
- Leaked relay key: `npx wrangler secret put RELAY_KEY_<TENANT>` with a new key, then update the desks
  (re-run the install script with `-RelayKey`). The PBX key is not affected.

## API

JSON-RPC 2.0, `POST /rpc`, header `Authorization: Bearer <relay key>`. `GET /health` needs no key.

| Method | Params | Result |
|---|---|---|
| `busylight.getState` | `extension` (digits), optional `since` (a previous `version`), optional `waitSec` (0-25) | `{ extension, call: none/ringing/on_call/unknown, profile, displayName, version, pbxOk, error, ts }` |
| `busylight.ping` | none | `{ ok, tenant }` |

With `since` and `waitSec`, the relay holds the request until `version` differs or the time runs out.
Without them it answers immediately.

## Cost (check Cloudflare's current pricing before quoting; these limits change)

- An idle desk sends about 3 requests a minute (one 20-second long poll after another): roughly
  4,300 a day. The free plan's daily request allowance covers about 20 desks in total.
- The Durable Object is billed for the time it is awake, which is whenever at least one desk of that
  PBX is connected. One PBX around the clock fits inside the Workers Paid ($5/month) allowance;
  each further always-on PBX adds a few dollars a month. Desks that sleep overnight reduce this.

## Local development without a PBX

```powershell
node test/mock-pbx.mjs                 # fake 3CX on http://127.0.0.1:9911, extension 105
Copy-Item .dev.vars.example .dev.vars
npx wrangler dev                       # relay on http://127.0.0.1:8787
```

Point the desk app at `http://127.0.0.1:8787` with the relay key from `.dev.vars`, then change the
fake extension's state (examples are at the top of `test/mock-pbx.mjs`).

## Layout

| File | Purpose |
|---|---|
| `src/index.ts` | Worker entry: JSON-RPC, relay-key check, `PbxHub` Durable Object |
| `src/hub-core.ts` | All relay logic for one PBX (token, shared polling, long poll, fallback, backoff) |
| `src/pbx.ts` | Pure functions: 3CX payloads to call state / presence |
| `src/config.ts` | Tenant list and secret lookup |
| `test/` | Vitest unit tests with a scripted PBX, plus the mock PBX server |
