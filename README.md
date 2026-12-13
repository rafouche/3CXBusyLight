# 3CX Busy Light

A small Windows tray app that watches one 3CX v20 extension **on the PBX itself** and drives a desk
busy light in real time. Because the state comes from the phone system, the light is correct no matter
where the call is taken: desk phone, web client, or the 3CX iOS/Android app. No softphone, headset, or
vendor light software is needed on the PC.

| Extension state | Light |
|---|---|
| Ringing | Blinking blue |
| On a call (talking or dialing) | Solid red |
| Do Not Disturb / Away / custom status | Solid amber |
| Available | Solid green (or off, your choice) |
| PBX unreachable | Off (tray icon turns gray) |

A live call always wins over the status profile, and a connected call wins over a second call ringing.

---

## 1. Recommended hardware

Any of these work. Pick the model on the **Busy Light** tab in Settings (or with `-DeviceModel` in the
install script). Prices are approximate US street prices, December 2026.

| Light | Price | Setting (`device_model`) | Why you would pick it |
|---|---|---|---|
| **Luxafor Flag 2 / Flag** (USB) | ~$40 | `luxafor_flag` | **Default recommendation.** Cheapest, clips to a monitor, firmware strobe for ringing. |
| **Kuando Busylight UC Omega** (USB) | ~$55 | `kuando_omega` | Brightest, visible from every side. Best for open offices and cubicle walls. |
| Kuando Busylight UC Alpha (USB) | ~$54 | `kuando_alpha` | Smaller Kuando. Same protocol. |
| Embrava Blynclight / Plus / Mini (USB) | ~$55-70 | `embrava_blynclight` | Common in Teams/Plantronics shops; reuse what a client already owns. |
| ThingM blink(1) mk3 (USB) | ~$30 | `blink1` | Tiny USB-stick light. Open hardware. |
| Luxafor Orb / Colorblind Flag / Bluetooth dongle | $37-118 | `luxafor_other` | Same USB protocol as the Flag. |
| **Shelly Plus RGBW PM + LED strip** (network) | ~$25 + strip | `shelly_rgb` | Door sign or over-door light: the light can be anywhere on the LAN, not at the PC. |
| **WLED controller** (network) | ~$15-30 | `wled` | Same idea as Shelly, with a built-in blink effect. |
| Luxafor Webhook API (cloud) | - | `luxafor_webhook` | Only when the Luxafor is plugged into a *different* PC that runs the Luxafor app. |
| Custom HTTP webhook | - | `custom_http` | Home Assistant, Node-RED, or anything with a REST API. |
| No light | - | `none` | Tray icon only. Use it to prove the 3CX side before hardware arrives. |

Standard to stock: **Luxafor Flag 2** for normal desks, **Kuando UC Omega** where the light must be seen
from across a room, **Shelly/WLED** for door signs.

**Verification status (read this before a client rollout):** the USB packets are built from the vendors'
published protocol documents and are covered by unit tests, but **no physical light has been tested with
this build yet**. Bench-test one of each model you intend to deploy (Settings > Busy Light > Test Light)
before rollout. Known open item: the Luxafor Flag 2 (USB-C) is assumed to use the same USB ID
(`04D8:F372`) as the original Flag; if Test Light reports "not found", send the device's VID/PID from
Device Manager and it is a one-line addition in `UsbDrivers.cs`.

---

## 2. Prerequisites and order of operations

1. **3CX licence:** the 3CX API requires **V20 with an 8SC or larger Enterprise / AI Edition licence**
   (3CX renamed Enterprise to "AI Edition" in 2026). Lower editions do not have Integrations > API.
   Check the licence before promising this to a client.
2. **System Owner login** to the 3CX Admin Console, to create the API client (section 3).
3. **Network:** the PC must reach the PBX on HTTPS (443, or 5001 on older self-hosted installs).
4. **A light** from section 1.
5. Windows 10/11 x64. No .NET install needed (the exe is self-contained).

Do the 3CX API client first; you cannot finish app setup without the Client ID and API key.

---

## 3. Create the API client in 3CX (Admin Console)

Create **one API client per desk/PC**. 3CX keeps only one valid token per client ID, so two PCs sharing
a client would keep invalidating each other's token.

1. Sign in to the 3CX Web Client as a **System Owner** and open **Admin**.
2. Go to **Integrations > API** and click **Add**.
3. **Client ID:** enter a unique name, for example `busylight105`. (3CX also creates a route point
   with this DN name; that is normal.)
4. Tick **3CX Configuration API Access** (also called XAPI). Used to read the status profile
   (Available / Away / Do Not Disturb).
5. Tick **Enable access to the 3CX Call Control API**. Used for live call state.
   Leave the optional DID field empty.
6. Under **"Specify additional extensions you want to monitor using the API"**, select the extension
   this light is for (for example 105). *If you skip this, call state silently falls back to slower
   ActiveCalls polling.*
7. **Department and Role:** choose the department the user belongs to and the lowest role that can see
   that user. Start with **User** or **Receptionist**; if Test Connection reports "Extension was not
   returned by the PBX", raise the role one step (Group Administrator, then System Administrator).
   An API client cannot read users whose role is higher than its own.
8. Click **Save**. 3CX shows the **API key once**. Copy it now, straight into the password manager
   entry for this client. If you lose it, delete the API client and create a new one.

What the app does with this access: `POST /connect/token`, then **GET only** on
`/xapi/v1/Users`, `/callcontrol/{ext}/participants` (or `/xapi/v1/ActiveCalls` as fallback) and the
`/callcontrol/ws` WebSocket. It never changes anything on the PBX.

---

## 4. Install

### Build (once, on an engineer's PC)

```powershell
winget install Microsoft.DotNet.SDK.8
.\Build-3CXBusyLight.ps1        # runs the unit tests, then writes .\dist\3CXBusyLight.exe
```

### Option A: by hand

1. Copy `3CXBusyLight.exe` to the PC and run it **as the user** (not as admin).
2. The Settings window opens on first run. Fill in the **3CX Phone System** tab and click
   **Test Connection**. Expected: green text with the extension's name, status, and
   "Call state via Call Control API (fast)".
3. On the **Busy Light** tab choose the make/model and click **Test Light**. Expected: blue blink,
   red, amber, green, then off.
4. Click **Save**. "Start with Windows" is ticked by default.

### Option B: scripted (NinjaOne or command line)

Run `Install-3CXBusyLight.ps1` **as the logged-on user** (NinjaOne: *Run As = Current Logged on User*).
It must not run as SYSTEM: the API key is encrypted for the user's Windows account.

```powershell
.\Install-3CXBusyLight.ps1 -PbxUrl https://mycompany.3cx.us -ClientId busylight105 `
    -ApiKey '<key from password manager>' -Extension 105 -DeviceModel luxafor_flag
```

Each value resolves as: CLI parameter, then NinjaOne script variable (`busylightPbxUrl`,
`busylightClientId`, `busylightApiKey`, `busylightExtension`, `busylightDeviceModel`,
`busylightWebhookHost`, `busylightSourcePath`), then default. Blank values are left unchanged, so
re-running with only `-SourcePath` upgrades the exe and keeps the configuration.

Exit codes: `0` ok, `1` unexpected error, `2` exe not found, `3` settings rejected, `4` copy failed,
`10` ran as SYSTEM.

### Verify

- Tray icon is green (or the configured Available color); hover shows `105 (Available)`.
- Call the extension from a mobile: light blinks blue, then red when answered **on the 3CX mobile app**.
- Set the user to Do Not Disturb in the 3CX app: amber within about 5 seconds.
- `%LOCALAPPDATA%\3CXBusyLight\logs\busylight.log` shows `State: Available -> Ringing` lines and
  "Call Control WebSocket connected".

### Rollback / uninstall

```powershell
.\Install-3CXBusyLight.ps1 -Uninstall              # removes the program and autostart entry
.\Install-3CXBusyLight.ps1 -Uninstall -RemoveData  # also deletes settings and logs
```

Then delete the API client in 3CX (**Integrations > API**) so the key stops working.

---

## 5. Tray menu

| Item | What it does |
|---|---|
| `Status: 105 (On Call)` | Current extension and state. Hover for the last error, if any. |
| Test Light (Cycle Colors) | Shows each state for 2 seconds, then returns to live state. |
| Settings... | Opens the configuration window (replaces "Open config.yaml": settings live in SQLite, not a text file). Monitoring pauses while it is open. Double-clicking the icon does the same. |
| Open Log Folder | Opens `%LOCALAPPDATA%\3CXBusyLight\logs`. |
| Reconnect Now | Drops the token, retries Call Control, re-polls immediately. |
| Start with Windows | Toggles the per-user autostart entry. |
| Quit | Switches the light off and exits. |

---

## 6. Configuration reference

Settings are stored in `%LOCALAPPDATA%\3CXBusyLight\config.db` (SQLite), table `settings`
(`key`, `value`, `description`, `is_sensitive`, `updated_utc`). The database is created on first run with
every key, its default, and a description, so it is self-documenting in any SQLite browser. Normal changes
go through **Settings...**; scripted changes use `3CXBusyLight.exe --set key=value [--set key=value ...]`
(exits `0` ok, `2` unknown key or bad syntax, `3` write failed), then **Reconnect Now** or restart the app.

| Key | Default | Meaning |
|---|---|---|
| `pbx_url` | | `https://mycompany.3cx.us` |
| `client_id` | | API client ID from section 3 |
| `client_secret` | | API key. Stored encrypted with Windows DPAPI for the current user; a copied database cannot be decrypted on another PC or account. |
| `extension_number` | | Extension to watch |
| `poll_interval_sec` | `1.5` | Call-state poll. With the WebSocket connected this relaxes to 5 s automatically. |
| `presence_poll_interval_sec` | `5` | Status-profile poll |
| `call_source` | `auto` | `auto` (Call Control, fall back to ActiveCalls), `callcontrol`, or `xapi` |
| `use_websocket` | `true` | Listen for Call Control events for instant updates |
| `available_profiles` | `Available` | Profile names that count as available. Everything else is amber. 3CX names: `Available`, `Away`, `Out of office` (shown as Do Not Disturb), `Custom 1`, `Custom 2`. |
| `device_model` / `driver_type` | `luxafor_flag` / `luxafor_usb` | Chosen light and its driver (`luxafor_usb`, `kuando_usb`, `blynclight_usb`, `blink1_usb`, `http_webhook`, `none`) |
| `brightness_percent` | `100` | 1-100 |
| `color_ringing`, `color_on_call`, `color_away`, `color_available`, `color_unknown` | `0000FF`, `FF0000`, `FF9000`, `00FF00`, `off` | `RRGGBB` or `off` |
| `ringing_blink` | `true` | Blink while ringing |
| `blink_interval_ms` | `500` | Blink half-period |
| `webhook_host`, `webhook_user_id`, `webhook_templates`, `webhook_timeout_ms`, `webhook_preset` | | Network lights, see below |
| `log_level` | `info` | `debug`, `info`, `warn`, `error` |

### HTTP webhook templates

For network lights, `webhook_templates` holds one request per state. Choosing Shelly, WLED, or Luxafor
Webhook in Settings loads a working set; edit it in the box on the Busy Light tab.

```
[default]
POST http://{host}/json/state
{"on":true,"bri":{bri255},"seg":[{"fx":0,"col":[[{r},{g},{b}]]}]}

[ringing]
POST http://{host}/json/state
@native_blink
{"on":true,"bri":{bri255},"seg":[{"fx":1,"sx":128,"col":[[{r},{g},{b}],[0,0,0]]}]}

[off]
POST http://{host}/json/state
{"on":false}
```

- Sections: `[ringing]`, `[on_call]`, `[away]`, `[available]`, `[off]`; `[default]` covers any state
  without its own section.
- Line 1 is `METHOD URL` (GET with query parameters works too). Optional `Header: value` lines follow,
  then the body.
- `@native_blink` means the device blinks by itself for that request. Without it, the app blinks by
  alternating the request with `[off]`.
- Placeholders: `{host}` `{user_id}` `{state}` `{r}` `{g}` `{b}` `{hex}` `{brightness}` (0-100) `{bri255}`.

Shelly notes: a Shelly Plus RGBW PM must be in the **rgb** profile for `RGB.Set`
(`http://<ip>/rpc/Shelly.SetProfile?name="rgb"`; this reboots it and clears its schedules). In the
`rgbw` profile change the method in the template to `RGBW.Set`. Give the light a DHCP reservation.

---

## 7. How it works

```
3CX v20 PBX                          3CXBusyLight.exe (tray, per user)                 Light
-----------                          ---------------------------------                 -----
POST /connect/token        <-------  TokenProvider (renews before expiry, on 401)
GET  /xapi/v1/Users        <-------  ThreeCxClient  -- status profile  --+
GET  /callcontrol/{ext}/participants <--          -- call legs      --+--> StateMapper --> BusyLightEngine --> BusyLightDriver
     (fallback /xapi/v1/ActiveCalls)                                   |                                      |- LuxaforDriver (USB HID)
WSS  /callcontrol/ws       ------->  CallControlSocket ("poll now")  --+                                      |- KuandoDriver / BlynclightDriver / Blink1Driver
                                                                                                              `- HttpWebhookDriver (Shelly, WLED, ...)
```

Resilience, by design:

- **Polling is the source of truth; the WebSocket only says "poll now".** A dropped or missed event can
  never leave the light stuck.
- **Network drop:** retries with backoff (up to 30 s). After 3 failed polls the light goes to the
  "unreachable" color instead of showing stale state, and recovers on its own.
- **Sleep/wake:** light off on suspend; token and connections are rebuilt a few seconds after resume.
- **USB unplug/replug:** the driver reopens the device and the current color is re-sent within 10 s.
- **Token expiry / PBX restart:** token is renewed 90 s early, and immediately on any HTTP 401.
- **Logs:** `%LOCALAPPDATA%\3CXBusyLight\logs\busylight.log`, rotated at 1 MB, 5 files kept. Each
  distinct problem is logged once, not on every poll.

Project layout:

```
3CXBusyLight/
  src/BusyLight.Core/        Portable logic (no UI): unit-tested
    Config/                  SQLite store, setting definitions, typed settings
    Pbx/                     Token provider, 3CX client, state mapping, WebSocket listener
    Drivers/                 BusyLightDriver base, USB drivers, HTTP webhook driver, model catalog
    Engine/                  Monitoring loop
    Logging/                 Rotating file log
  src/BusyLight.App/         WinForms tray app, Settings window, DPAPI, autostart
  tests/BusyLight.Tests/     xUnit tests with mocked 3CX responses and fake USB ports
  Build-3CXBusyLight.ps1     Test + publish single-file exe
  Install-3CXBusyLight.ps1   Per-user install / preconfigure / uninstall
```

Adding a new USB light: subclass `HidBusyLightDriver` in `UsbDrivers.cs` (USB IDs + `BuildReport`), add a
`case` in `DriverCatalog.Create`, and add a row to `DriverCatalog.Models`.

Tests: `dotnet test` (50 tests). They cover Available, Ringing, active mobile-app call, DND/Away,
the ActiveCalls fallback, token refresh, each USB packet format, USB unplug recovery, the webhook
presets, and an end-to-end engine run including a network outage.

---

## 8. Troubleshooting

| Symptom | Check |
|---|---|
| "3CX rejected the API credentials" | Client ID / API key typo, or the API client was deleted. Create a new client (section 3). |
| "Extension N was not returned by the PBX" | Wrong number, or the API client's role/department cannot see that user. Raise the role one step. |
| Test Connection says "XAPI ActiveCalls polling" | Call Control is not ticked, or the extension is not in "additional extensions to monitor". Fix in 3CX, then Reconnect Now. |
| Log shows repeated "token acquired" every few seconds | Two PCs are sharing one Client ID. Create one API client per PC. |
| "... not found on USB" | Cable/port; wrong model selected; or a new hardware revision with a different USB ID (send VID/PID from Device Manager). |
| Kuando light turns itself off after ~30 s | The app is not running or is paused in Settings; the Kuando needs a keep-alive from the PC. |
| Light is right but slow (2-5 s) | WebSocket not connected (see log). Polling still works; check that a proxy/firewall allows WebSockets to the PBX. |
| Light stays amber | The user's status is not `Available`. Add other profile names to `available_profiles` if they should count as available. |

Set `log_level` to `debug` on the Advanced tab for more detail.

---

## 9. Security notes

- The API key is encrypted at rest (DPAPI, current user) and never written to the log.
- The app is read-only against the PBX, but the **API client itself** is not limited to read-only by
  3CX: its power comes from the role you assign. Always use the lowest role that works, one client per
  desk, and delete the client when a PC is retired.
- Passing `-ApiKey` on a command line exposes it briefly to local process listings; in NinjaOne use a
  secure script variable.
