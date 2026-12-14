# 3CX Busy Light

A desk busy light driven by the 3CX v20 phone system itself. Because the state comes from the PBX, the
light is correct no matter where the call is taken: desk phone, web client, or the 3CX iOS/Android app.
No softphone, headset, or vendor light software is needed on the PC.

Two parts:

- **`relay/`** - the busylight relay, a Cloudflare Worker. It is the only thing that talks to 3CX and
  the only place the 3CX API key exists. One deployment serves every client PBX.
  See [relay/README.md](relay/README.md).
- **`src/`** - `3CXBusyLight.exe`, a Windows tray app on each desk. It asks the relay for its extension's
  state and drives the light. It holds no phone-system credentials.

```
Desk PC: 3CXBusyLight.exe  --(HTTPS, relay key)-->  busylight-relay (Cloudflare)  --(3CX API)-->  3CX v20 PBX
        |
        +--> USB or network busy light
```

**Download:** the current build is [`release/3CXBusyLight.exe`](release/3CXBusyLight.exe) (open it on
GitHub and click **Download raw file**). Run it; it installs itself (section 4, Option A). The SHA-256
is in `release/3CXBusyLight.exe.sha256.txt`. The committed build is **not code-signed yet** (signing needs Altec's Artifact Signing account, see
section 4), so SmartScreen may warn on a browser-downloaded copy: **More info > Run anyway**, or
right-click > Properties > **Unblock** first. Copies pushed by NinjaOne do not get the warning.
`Build-3CXBusyLight.ps1 -UpdateRelease` builds, signs and refreshes `release\`.

The app has three ways to learn the extension's state (`connection_mode`):

| Mode | Needs | Shows | Section |
|---|---|---|---|
| `sip` | The extension's SIP credentials. No API licence, no relay, no server. | On a call / not on a call | 3c |
| `relay` | 3CX API licence + the Cloudflare relay | Ringing, on a call, DND/Away, available | 3a |
| `direct` | 3CX API licence, one API client per desk | Same as relay | 3b |

**SIP mode is the default and the simplest:** the desk opens one SIP connection to the PBX and subscribes to its own
extension's busy lamp (BLF), exactly as a desk phone's BLF key does. It uses the **Flashing** color
scheme by default: flashing blue while ringing, red while on a call, otherwise off. It is new and has **not yet been proven against a live
3CX system** - run the pilot in section 3c before rolling it out.

| Extension state | Light |
|---|---|
| Ringing | Blinking blue |
| On a call (talking or dialing) | Solid red |
| Do Not Disturb / Away / custom status | Solid amber |
| Available | Solid green (or off, your choice) |
| PBX unreachable | Off (tray icon turns gray) |

A live call always wins over the status profile, and a connected call wins over a second call ringing.

The default **Flashing** scheme (`light_scheme = flashing`) flashes blue while ringing, shows solid red
on a call, and is off the rest of the time. With the **Simple** color scheme (`light_scheme = simple`) there are only two states: solid red while on
a call (talking or dialing), off the rest of the time, including while ringing.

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

**SIP mode (default). No 3CX API licence, API client, or relay is needed.**

1. A 3CX edition that lets you add an IP phone to the user (section 3c). That is where the SIP
   credentials come from.
2. **Network:** the desk PC must reach the PBX on TCP 5060 (or TLS 5061).
3. Windows 10/11 x64. No .NET install needed (the exe is self-contained).
4. A light from section 1 - or none yet: the built-in **on-screen light** proves the connection first.

Order: (1) create the SIP credentials in 3CX, (2) run the exe and test with the on-screen light,
(3) plug in the real light and select its model.

**Relay and direct modes only** (skip this for SIP):

1. **3CX licence:** the 3CX API requires **V20 with an 8SC or larger Enterprise / AI Edition licence**
   (3CX renamed Enterprise to "AI Edition" in 2026). Lower editions do not have Integrations > API.
2. **System Owner login** to the 3CX Admin Console, to create the API client.
3. **Network:** outbound HTTPS to the relay (relay mode) or to the PBX (direct mode).

Order: (1) 3CX API client, (2) relay tenant + secrets, (3) verify the relay, (4) install desks.

---

## 3. Connect to 3CX

### 3a. Relay mode

Follow [relay/README.md](relay/README.md), "Deploy / add a client". You end up with a **relay URL** and
a **relay key** for the client site. Every desk at that site uses the same two values plus its own
extension number. Nothing else in this section applies.

### 3b. Direct mode (single desk or trial, no relay)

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

### 3c. SIP mode (no API, no relay)

How it works: the app sends a SIP `SUBSCRIBE` for the extension's dialog state (the same BLF mechanism
desk phones use) and the PBX pushes a `NOTIFY` whenever a call starts or ends. The app does **not
register**, so it is not another phone on the extension: it never rings, cannot be called, and does not
show up as a registered device.

**Status: built and tested against a simulated PBX only.** Pilot it on one desk before promising it to a
client. The pilot answers the open questions listed at the end of this section.

1. Sign in to the 3CX **Admin Console** > **Users** > open the user > **IP Phone** tab.
2. Get the extension's **Authentication ID** and **Password**. In 3CX v20 these belong to the
   **extension**, not to a phone: every phone on the user shares one pair, and a user with no phone
   still has one (confirmed in the 3CX API on build 20.0.10). **You do not need to add a device for
   the light.**
   - If the user already has a phone listed on this tab, open it; the credentials are shown there.
   - If the user has no phone: add one temporarily to make the console show the credentials. There is
     no generic SIP profile in current v20 (the `genericphone` template is retired), so pick any
     listed model, for example a Yealink T4x. The model only decides the provisioning file and does
     not change the credentials. Copy the Authentication ID and Password from the pop-up, then delete
     the entry again. **Not yet confirmed:** what the console asks for a MAC address here and whether
     it pushes that MAC to the vendor's redirect service (RPS); choose local/manual provisioning if
     offered, and ask a senior engineer before inventing a MAC.
   Copy both values to the password manager under the client. (From v20 Update 10 the 4SC Free and
   SMB editions reportedly cannot add IP phones.)
3. If the desk PC is **not on the same LAN as the PBX** (any hosted 3CX, remote worker): on the user's
   **Options** tab make sure the user is **not** restricted to the LAN ("Disallow use of extension
   outside the LAN" / `AllowLanOnly`). Some users have this ticked, and SIP mode cannot connect for
   them until it is cleared. Also confirm the PBX firewall allows SIP TCP 5060 (or TLS 5061) from the
   client's public IP.
4. On the desk, open **Settings...** > **Connection**:
   - **Connect through:** `SIP busy lamp (BLF)`
   - **Extension number:** the user's extension
   - **SIP server:** the PBX FQDN, for example `mycompany.3cx.us`
   - **SBC address:** blank, unless the site has a 3CX SBC (see "Through an SBC" below)
   - **Transport:** `tcp`, or `tls` if the PBX has a valid certificate and 5061 is open
   - **SIP auth ID / SIP password:** from step 2
   - **Credentials ext.:** leave blank
5. On the **Busy Light** tab confirm **Colors** is `Flashing` (the default).
6. Click **Test Connection**. Expected: `Subscribed to extension 105 over SIP (TCP). Right now: not on a call.`
7. **Save.**

**Why SIP mode cannot show DND or Away.** A sidecar / BLF key on a 3CX desk phone shows idle, ringing
and busy only. 3CX sends the status profile (Available, Away, DND) to its own apps over HTTPS, not to
SIP devices; 3CX support has said so repeatedly and users still report it on v20 Update 7 ("the BLF key
will not turn red when a coworker is in DND"). The Web Client and the 3CX app's BLF panel do show DND,
which is probably what you remember seeing. Registering does not change this. If a client needs DND or
Away on the light, use relay or direct mode (3CX API) for that client.

**Through an SBC.** If the site has a 3CX SBC (Windows, Raspberry Pi or SBC appliance), send the light
through it like the desk phones. The desk then talks only to the SBC on the LAN, the SBC carries it
to the PBX inside its existing tunnel, no SIP port has to be opened from the site to the PBX, and the
"block WAN / LAN only" restrictions can stay on.

- **SIP server:** still the PBX FQDN (the SBC uses it to route the request).
- **SBC address:** the SBC's LAN IP, for example `192.168.1.50` (add `:port` if it is not 5060).
- **Transport:** `udp` (selected automatically when you fill in the SBC address). A 3CX SBC listens
  for local phones on UDP 5060 by default; use `tcp` only if the site's phones are set to SIP/TCP.
- Test Connection then reads `Subscribed to extension 105 over SIP (UDP through the SBC at ...)`.
- Windows Firewall: no inbound rule is needed; replies come back on the socket the app opened.

**Not yet confirmed on a live SBC:** that the SBC forwards a BLF subscription from a device it did not
provision. If Test Connection times out, check the SBC is reachable (`Test-NetConnection` does not test
UDP; check the SBC's log for the request instead) and send the app log to the developer. Over UDP a
dead SBC is noticed only when the app next renews (up to 4 minutes), not instantly as with TCP.

**Do not guess the password.** 3CX blacklists an IP address after repeated failed SIP logins, which
would take every phone at that site offline. The app protects against this: after a rejected login it
waits 5 minutes before trying again. If Test Connection says the credentials were rejected, fix them
before clicking it again, and check **Admin Console > Security > IP Blacklist** if phones at the site
stop registering.

Pilot checklist (the things not yet confirmed on a real 3CX):

| Check | Pass |
|---|---|
| Test Connection succeeds without the app registering | "Subscribed to extension..." and no new device under the user's registered phones |
| Call answered on the desk phone | Red within 1 second, off at hang-up |
| Call answered on the **3CX mobile app** with the PC's softphone closed | Same |
| Outbound call | Red from dialing |
| Leave it running over lunch, then make a call | Still works (subscription renewals and NAT keep-alive) |
| Sleep the PC, wake it | Light is correct again within about 10 seconds |

**Registration fallback.** If the PBX refuses a subscription from a client that has not registered
(any refusal other than "extension not found"), the app reconnects once, registers with the same
credentials, and subscribes again. This is automatic (`sip_register = auto`). Test Connection then adds
"The PBX required a registration..." to its result, and the log shows `SIP: subscribe-only was refused`
followed by `SIP: registered as extension ...`. Side effects of being registered:

- The light appears as one more registered device on the extension in the 3CX console. It registers
  with the same credentials as the user's desk phone, so **check that the desk phone stays registered**
  while the light is running.
- 3CX offers it every incoming call. The app declines each one immediately (SIP 480), so it never rings
  or answers and the user's real phones keep ringing. **Verify on the pilot** that calls still ring the
  desk phone and mobile app normally, and that the user does not show as "busy" or get a missed-call
  entry because of the light. If either happens, set **Registration** to `Never register` and use relay
  mode for that client.

Set **Registration** to `Never register` to forbid the fallback, or `Always register` to skip the
subscribe-only attempt.

Rollback: switch **Connect through** back to relay or direct and uninstall. The SIP password stays
valid because it is the extension's own. To revoke it, change or regenerate the extension's SIP
password in 3CX; provisioned desk phones pick up the new one when they re-provision, manually
configured ones must be updated by hand.

---

## 4. Install

### Build (once, on an engineer's PC)

```powershell
winget install Microsoft.DotNet.SDK.8
.\Build-3CXBusyLight.ps1        # runs the unit tests, then writes .\dist\3CXBusyLight.exe
```

**Code signing (Azure Artifact Signing).** Order of operations:

1. In Azure, create an **Artifact Signing account** (formerly Trusted Signing; about $9.99/month),
   complete **identity validation** for Altec (this can take days; start it first), and create a
   **Public Trust certificate profile**.
2. Give the engineer who builds the **certificate profile signer** role on that account (the role is
   named "Artifact Signing Certificate Profile Signer"; older tenants show "Trusted Signing ...").
3. On the build PC, once:
   ```powershell
   winget install -e --id Microsoft.Azure.ArtifactSigningClientTools   # SignTool + signing dlib
   winget install -e --id Microsoft.AzureCLI
   az login
   ```
4. Fill in `signing.config.json`: `Endpoint` (must match the account's region, for example
   `https://eus.codesigning.azure.net/`), `CodeSigningAccountName`, `CertificateProfileName`. The file
   holds no secrets and can be committed.
5. Build:
   ```powershell
   .\Build-3CXBusyLight.ps1 -Sign                  # fails rather than produce an unsigned exe
   .\Build-3CXBusyLight.ps1 -Sign -UpdateRelease   # also refreshes release\ ready to commit
   ```

Verify: the script ends with `Signed and verified.`; in Explorer the exe's Properties > **Digital
Signatures** tab shows Altec. Exit codes: `4` signing not configured or tools not found, `5` signing or
verification failed (usually not signed in, missing role, or wrong `Endpoint` region).

A signature does **not** clear SmartScreen on day one: Microsoft builds reputation per publisher over
weeks of clean installs. Until then, deploy through NinjaOne or unblock the file. The signing step has
been syntax-checked only; it has not been run against a real signing account yet.

### Option A: run the exe (standard)

1. Copy `3CXBusyLight.exe` to the PC (Downloads is fine) and double-click it **as the user** (not as
   admin).
2. It asks **"Install 3CX Busy Light for this Windows user?"** Click **Yes**. It copies itself to
   `%LOCALAPPDATA%\Programs\3CXBusyLight`, adds itself to Windows startup and to **Settings > Apps >
   Installed apps**, then opens the Settings window. (**No** runs it once from where it is, without
   installing.)
3. On the **Connection** tab the mode is already **SIP busy lamp (BLF)**. Enter the extension number,
   SIP server, SIP auth ID and SIP password (section 3c) and click **Test Connection**. Expected: green
   text, `Subscribed to extension ...`.
4. On the **Busy Light** tab leave **Busy light** on **On-screen light (demo / test)** for now and click
   **Test Light**. Expected: a round light appears in the bottom-right corner of the screen, flashes blue,
   turns red, then goes dark. Click **Save**, then place a test call: the on-screen light turns red while the
   extension is on a call. This proves the connection with no hardware involved.
5. Plug in the real light, open **Settings...** again, choose its make/model on the **Busy Light** tab
   and click **Test Light**. Expected: the light flashes blue, turns red, then goes off.
6. Click **Save**. The downloaded copy can now be deleted.

To change settings later: **right-click the tray icon > Settings...**, double-click the tray icon, or
just run `3CXBusyLight.exe` again (from the Start menu search, or any copy) - if it is already running
it opens Settings instead of starting twice.

To upgrade: run the new exe and click **Yes** to replace the installed version. Settings are kept.

### Option B: scripted (NinjaOne or command line)

For mass deployment only; a single desk does not need PowerShell. The exe can also install itself
silently: `3CXBusyLight.exe --install --set sip_server=mycompany.3cx.us --set extension_number=105 ...`
(exit `0` ok, `2` bad argument, `3` settings rejected, `4` copy failed).

Run `Install-3CXBusyLight.ps1` **as the logged-on user** (NinjaOne: *Run As = Current Logged on User*).
It must not run as SYSTEM: the API key is encrypted for the user's Windows account.

```powershell
.\Install-3CXBusyLight.ps1 -RelayUrl https://busylight-relay.<account>.workers.dev `
    -RelayKey '<key from password manager>' -Extension 105 -DeviceModel luxafor_flag
```

SIP mode:

```powershell
.\Install-3CXBusyLight.ps1 -ConnectionMode sip -SipServer mycompany.3cx.us -SipAuthId '<auth id>' `
    -SipPassword '<password from password manager>' -Extension 105 -LightScheme flashing -DeviceModel luxafor_flag
```

Each value resolves as: CLI parameter, then NinjaOne script variable (`busylightRelayUrl`,
`busylightRelayKey`, `busylightExtension`, `busylightDeviceModel`, `busylightWebhookHost`,
`busylightSourcePath`; for direct mode `busylightConnectionMode`, `busylightPbxUrl`,
`busylightClientId`, `busylightApiKey`; for SIP mode `busylightSipServer`, `busylightSipTransport`,
`busylightSipAuthId`, `busylightSipPassword`, `busylightSipFromExtension`, `busylightSipProxy`, `busylightSipRegister`; and `busylightLightScheme`),
then default. Blank values are left unchanged, so
re-running with only `-SourcePath` upgrades the exe and keeps the configuration.

Exit codes: `0` ok, `1` unexpected error, `2` exe not found, `3` settings rejected, `4` copy failed,
`10` ran as SYSTEM.

### Verify

- Tray icon is green (or the configured Available color); hover shows `105 (Available)`.
- Call the extension from a mobile: light blinks blue, then red when answered **on the 3CX mobile app**.
- Set the user to Do Not Disturb in the 3CX app: amber within about 5 seconds.
- SIP mode with the default Flashing scheme: tray icon is dark when idle, flashes while ringing, red while on a call. Use the pilot
  checklist in section 3c.
- Right-click the tray icon > **Connection Status...**: the banner must read **Connection: GOOD**, and
  "Last message from phone system" must update when a call starts or ends.
- `%LOCALAPPDATA%\3CXBusyLight\logs\busylight.log` shows `State: Available -> Ringing` lines.

### Rollback / uninstall

**Settings > Apps > Installed apps > 3CX Busy Light > Uninstall.** It asks whether to delete the
settings and logs as well. Scripted equivalents:

```powershell
& "$env:LOCALAPPDATA\Programs\3CXBusyLight\3CXBusyLight.exe" --uninstall --quiet                # keep settings
& "$env:LOCALAPPDATA\Programs\3CXBusyLight\3CXBusyLight.exe" --uninstall --quiet --remove-data  # delete settings and logs
.\Install-3CXBusyLight.ps1 -Uninstall [-RemoveData]                                              # same result
```

SIP mode: the extension's SIP password is still valid afterwards; see Rollback in section 3c if it
must be revoked.

Direct mode only: also delete that desk's API client in 3CX (**Integrations > API**) so the key stops
working. In relay mode nothing changes on the PBX when a desk is removed.

---

## 5. Tray menu

| Item | What it does |
|---|---|
| `Status: 105 (On Call)` | Current extension and state. Hover for the last error, if any. Click it to open Connection Status. |
| Connection Status... | A window that says **Connection: GOOD** (green), **Connecting...** (amber) or **PROBLEM** (red), refreshed every second. Below it: current state, when the phone system last confirmed it, last state change, and in SIP mode the link, SBC route, busy-lamp subscription and its next renewal, registration, and time of the last message from the PBX. **Copy Details** puts it all on the clipboard for a ticket (no passwords or keys are included). |
| Test Light (Cycle Colors) | Shows each state for 2 seconds, then returns to live state. |
| Settings... | Opens the configuration window (replaces "Open config.yaml": settings live in SQLite, not a text file). Monitoring pauses while it is open. Double-clicking the icon, or running the exe again, does the same. |
| Open Log Folder | Opens `%LOCALAPPDATA%\3CXBusyLight\logs`. |
| Reconnect Now | Starts the connection over and re-reads the state immediately. |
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
| `connection_mode` | `sip` | `sip`, `relay` or `direct` |
| `sip_server` | | SIP mode: PBX host, optionally `host:port`. Default port 5060 (tcp) / 5061 (tls). |
| `sip_transport` | `tcp` | SIP mode: `tcp`, `tls` or `udp` (use `udp` through a 3CX SBC). |
| `sip_proxy` | | SIP mode: LAN address of a 3CX SBC / outbound proxy, `host` or `host:port`. Blank = straight to the PBX. |
| `sip_auth_id` | | SIP mode: SIP authentication ID from section 3c |
| `sip_password` | | SIP mode: SIP password. Encrypted like `relay_key`. |
| `sip_register` | `auto` | SIP mode: `auto` (register only if the PBX refuses subscribe-only), `never`, `always`. See section 3c. |
| `sip_from_extension` | | SIP mode: extension the credentials belong to, if not the watched extension. Blank = same. |
| `light_scheme` | `flashing` | `flashing` = `color_ringing` flashing while ringing, `color_on_call` on a call, off otherwise. `simple` = the same without ringing. `full` = a color per state (use with relay or direct). |
| `relay_url` | | Relay mode: `https://busylight-relay.<account>.workers.dev`. Must be https. |
| `relay_key` | | Relay mode: the site's relay key. Stored encrypted with Windows DPAPI for the current user; a copied database cannot be decrypted on another PC or account. |
| `extension_number` | | Extension to watch |
| `pbx_url` | | Direct mode: `https://mycompany.3cx.us` |
| `client_id` | | Direct mode: API client ID from section 3b |
| `client_secret` | | Direct mode: API key. Encrypted like `relay_key`. |
| `poll_interval_sec` | `1.5` | Direct mode: call-state poll. With the WebSocket connected this relaxes to 5 s automatically. |
| `presence_poll_interval_sec` | `5` | Direct mode: status-profile poll |
| `call_source` | `auto` | Direct mode: `auto` (Call Control, fall back to ActiveCalls), `callcontrol`, or `xapi` |
| `use_websocket` | `true` | Direct mode: listen for Call Control events for instant updates |
| `available_profiles` | `Available` | Profile names that count as available. Everything else is amber. 3CX names: `Available`, `Away`, `Out of office` (shown as Do Not Disturb), `Custom 1`, `Custom 2`. |
| `device_model` / `driver_type` | `screen` / `screen` | Chosen light and its driver (`screen` = on-screen demo light, `luxafor_usb`, `kuando_usb`, `blynclight_usb`, `blink1_usb`, `http_webhook`, `none`) |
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

Relay mode:

```
3CX v20 PBX                 busylight-relay (Cloudflare Worker)          3CXBusyLight.exe (tray, per user)              Light
-----------                 -----------------------------------          ---------------------------------              -----
POST /connect/token  <----  PbxHub, one per PBX:                         RelayClient: POST /rpc busylight.getState
GET  /callcontrol    <----    one token, one shared poll,      <-------    (long poll: answered when the state changes)
GET  /xapi/v1/Users  <----    answers every desk                         -> StateMapper -> BusyLightEngine -> BusyLightDriver --> USB / HTTP
```

Direct mode replaces the relay with `ThreeCxClient` inside the app (token, `/xapi/v1/Users`,
`/callcontrol/{ext}/participants` or `/xapi/v1/ActiveCalls`, plus the Call Control WebSocket as a
"poll now" signal).

Resilience, by design:

- **State is always re-read, never assumed.** The relay polls the PBX every second and desks long-poll
  the relay, so a missed event can never leave a light stuck.
- **Network or relay drop:** retries with backoff (up to 30 s). After 3 failed attempts the light goes
  to the "unreachable" color instead of showing stale state, and recovers on its own.
- **PBX down:** the relay reports "unknown" rather than the last known state, and backs off its own
  polling until the PBX returns.
- **Sleep/wake:** light off on suspend; token and connections are rebuilt a few seconds after resume.
- **USB unplug/replug:** the driver reopens the device and the current color is re-sent within 10 s.
- **Token expiry / PBX restart:** the token is renewed 90 s early, and immediately on any HTTP 401.
- **Logs:** `%LOCALAPPDATA%\3CXBusyLight\logs\busylight.log`, rotated at 1 MB, 5 files kept. Each
  distinct problem is logged once, not on every poll.

Project layout:

```
3CXBusyLight/
  relay/                     Cloudflare Worker relay (TypeScript). See relay/README.md
  src/BusyLight.Core/        Portable logic (no UI): unit-tested
    Config/                  SQLite store, setting definitions, typed settings
    Pbx/                     Relay client; direct-mode 3CX client, token provider, WebSocket listener; state mapping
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

Tests: `dotnet test` (82 tests, including a simulated SIP PBX) for the app and `npm test` in `relay/` (18 tests). Both sides cover
Available, Ringing, active mobile-app call and DND/Away with mocked 3CX responses, plus the ActiveCalls
fallback, token refresh, long polling, PBX outage, each USB packet format, USB unplug recovery and the
webhook presets.

---

## 8. Troubleshooting

| Symptom | Check |
|---|---|
| "The relay rejected the relay key" | Wrong key on the desk, or the tenant's `RELAY_KEY_*` secret was changed. |
| "Cannot reach the relay" / "did not answer like a busylight relay" | Relay URL typo, or a web filter is blocking it. Open `<relay url>/health` in a browser on that PC. |
| "The relay cannot reach the phone system right now" | The problem is between the relay and 3CX, not on this PC. Run the verify step in relay/README.md. |
| SIP: "rejected the SIP authentication ID or password" | Wrong auth ID (it is not the extension number) or password, or the extension's SIP password was changed. The app waits 5 minutes before retrying on purpose; fix the values first. |
| SIP: "SIP 403" / "SIP 489" / other SIP status | The PBX refused the subscription even after the registration fallback (or Registration is set to Never). See the end of section 3c. |
| No real light yet, or unsure the light is the problem | Set **Busy light** to **On-screen light**. If the on-screen light follows calls, the connection is good and the fault is the hardware or model selection. |
| SIP: cannot connect / no answer in time | With an SBC: wrong SBC address, SBC service stopped, or transport mismatch (try `udp`, then `tcp`). Without: TCP 5060 (or 5061 for tls) blocked between the desk and the PBX, remote SIP blocked for the user, or the PC's public IP is on the 3CX IP blacklist. |
| SIP: light never shows amber/green | Expected. SIP mode knows call state only. Use relay or direct mode for DND/Away. |
| "3CX rejected the API credentials" | Direct mode: Client ID / API key typo, or the API client was deleted. |
| "Extension N was not returned by the PBX" | Wrong number, or the API client's role/department cannot see that user. Raise the role one step. |
| Light never goes red/blue but status changes work | The extension is not in the API client's "additional extensions to monitor" in 3CX. |
| Direct mode: Test Connection says "XAPI ActiveCalls polling" | Call Control is not ticked, or the extension is not monitored. Fix in 3CX, then Reconnect Now. |
| Direct mode: log shows "token acquired" every few seconds | Two PCs are sharing one Client ID. Use the relay, or one API client per PC. |
| "... not found on USB" | Cable/port; wrong model selected; or a new hardware revision with a different USB ID (send VID/PID from Device Manager). |
| Kuando light turns itself off after ~30 s | The app is not running or is paused in Settings; the Kuando needs a keep-alive from the PC. |
| Direct mode: light is right but slow (2-5 s) | WebSocket not connected (see log). Polling still works; check that a proxy/firewall allows WebSockets to the PBX. |
| Light stays amber | The user's status is not `Available`. Add other profile names to `available_profiles` if they should count as available. |

Set `log_level` to `debug` on the Advanced tab for more detail.

---

## 9. Security notes

- **Relay mode keeps PBX credentials off desktops.** The 3CX API key exists only as a Worker secret. A
  desk holds a relay key that can read call state and status profile for that site and nothing else;
  it cannot place calls, read caller numbers, or change anything.
- Relay keys and (in direct mode) API keys are encrypted at rest on the desk (DPAPI, current user) and
  are never written to the log. The app refuses a non-https relay URL.
- 3CX has no read-only API scope: an API client's power comes from the role you assign. Use the lowest
  role that works, and one dedicated API client for the relay.
- **SIP mode puts a calling-capable credential on the desk.** See section 10. Prefer `tls` transport when
  the desk is not on the PBX's LAN; with `tcp` the digest exchange and call state cross the internet
  unencrypted (the password itself is never sent, only a hash).
- Passing `-RelayKey` or `-SipPassword` on a command line exposes it briefly to local process listings; in NinjaOne use a
  secure script variable.

## 10. Choosing between SIP and the API

| | SIP mode | Relay / direct (API) |
|---|---|---|
| 3CX licence | Any edition that can add an IP phone | 8SC+ Enterprise / AI Edition |
| Extra infrastructure | None | Relay: one Cloudflare Worker. Direct: none. |
| States | On a call / not on a call | Ringing, on a call, DND/Away, available |
| Credential on the desk | The extension's SIP password. **It can register and place calls as that extension if stolen** (toll-fraud risk). | Relay: a read-only relay key. Direct: an API key. |
| Network | Desk to PBX on TCP 5060 / TLS 5061 | Desk to HTTPS only |
| Proven on live 3CX | Not yet (pilot first) | API calls verified read-only; relay not yet deployed |

Mitigations for the SIP credential: it is encrypted with DPAPI for the Windows user, and on the
3CX side the extension's outbound rules still apply. It cannot be revoked separately from the user's
phones, because 3CX v20 has one SIP credential per extension. For sites where that risk is not acceptable, use
relay mode.
