namespace BusyLight.Core.Config;

public sealed record SettingDefinition(string Key, string Default, string Description, bool IsSensitive = false);

/// <summary>
/// Every setting the app understands, with its default and a plain-language description.
/// On first run these rows are written to the settings table, so the database itself is the
/// commented template: open config.db in any SQLite browser and read the description column.
/// </summary>
public static class SettingDefinitions
{
    public const string ConnectionMode = "connection_mode";
    public const string RelayUrl = "relay_url";
    public const string RelayKey = "relay_key";
    public const string SipServer = "sip_server";
    public const string SipTransport = "sip_transport";
    public const string SipAuthId = "sip_auth_id";
    public const string SipPassword = "sip_password";
    public const string SipFromExtension = "sip_from_extension";
    public const string SipRegister = "sip_register";
    public const string SipProxy = "sip_proxy";
    public const string PbxUrl = "pbx_url";
    public const string ClientId = "client_id";
    public const string ClientKey = "client_secret";
    public const string ExtensionNumber = "extension_number";
    public const string PollIntervalSec = "poll_interval_sec";
    public const string PresencePollIntervalSec = "presence_poll_interval_sec";
    public const string CallSource = "call_source";
    public const string UseWebSocket = "use_websocket";
    public const string AvailableProfiles = "available_profiles";
    public const string DeviceModel = "device_model";
    public const string DriverType = "driver_type";
    public const string BrightnessPercent = "brightness_percent";
    public const string LightScheme = "light_scheme";
    public const string ColorRinging = "color_ringing";
    public const string RingingBlink = "ringing_blink";
    public const string ColorOnCall = "color_on_call";
    public const string ColorAway = "color_away";
    public const string ColorAvailable = "color_available";
    public const string ColorUnknown = "color_unknown";
    public const string BlinkIntervalMs = "blink_interval_ms";
    public const string WebhookPreset = "webhook_preset";
    public const string WebhookHost = "webhook_host";
    public const string WebhookUserId = "webhook_user_id";
    public const string WebhookTemplates = "webhook_templates";
    public const string WebhookTimeoutMs = "webhook_timeout_ms";
    public const string LogLevel = "log_level";

    public static readonly IReadOnlyList<SettingDefinition> All = new[]
    {
        new SettingDefinition(ConnectionMode, "sip",
            "sip = subscribe to the extension's busy-lamp (BLF) state over SIP; no API or relay, call state only. relay = ask the central busylight relay. direct = this PC calls the 3CX API itself."),
        new SettingDefinition(SipServer, "",
            "sip mode: PBX host name, optionally with a port, for example mycompany.3cx.us or mycompany.3cx.us:5061. Default port is 5060 (tcp) or 5061 (tls)."),
        new SettingDefinition(SipTransport, "tcp",
            "sip mode: tcp, tls or udp. Use udp through a 3CX SBC (its default for local phones)."),
        new SettingDefinition(SipProxy, "",
            "sip mode: address of a 3CX SBC (or other SIP outbound proxy) on the local network, for example 192.168.1.50 or 192.168.1.50:5060. The app connects to it instead of straight to the PBX; sip_server stays the PBX name. Blank = connect straight to the PBX."),
        new SettingDefinition(SipAuthId, "",
            "sip mode: the extension's SIP Authentication ID (3CX Admin Console > Users > the user > IP Phone / phone provisioning). Not the extension number."),
        new SettingDefinition(SipPassword, "",
            "sip mode: the extension's SIP authentication password. Stored encrypted for the current Windows user (DPAPI).", IsSensitive: true),
        new SettingDefinition(SipRegister, "auto",
            "sip mode: auto = subscribe without registering, and register only if the PBX refuses that. never = never register. always = always register first. When registered the app declines every incoming call, so it never rings."),
        new SettingDefinition(SipFromExtension, "",
            "sip mode: extension the SIP credentials belong to, if different from extension_number (a shared monitoring extension). Blank = same extension."),
        new SettingDefinition(RelayUrl, "",
            "relay mode: address of the busylight relay, for example https://busylight-relay.example.workers.dev"),
        new SettingDefinition(RelayKey, "",
            "relay mode: the relay key for this client site. Stored encrypted for the current Windows user (DPAPI).", IsSensitive: true),
        new SettingDefinition(ExtensionNumber, "",
            "The 3CX extension number to watch, for example 105."),
        new SettingDefinition(PbxUrl, "",
            "direct mode: base URL of the 3CX v20 PBX, for example https://mycompany.3cx.us (include :5001 only if the PBX uses a custom HTTPS port)."),
        new SettingDefinition(ClientId, "",
            "direct mode: Client ID of the API integration created in the 3CX Admin Console under Integrations > API."),
        new SettingDefinition(ClientKey, "",
            "direct mode: API key shown once when the API integration is created. Stored encrypted for the current Windows user (DPAPI).", IsSensitive: true),
        new SettingDefinition(PollIntervalSec, "1.5",
            "direct mode: seconds between call-state polls. 1 to 2 is recommended. Minimum 0.5. (The relay pushes changes, so this is not used in relay mode.)"),
        new SettingDefinition(PresencePollIntervalSec, "5",
            "direct mode: seconds between status-profile (Available/Away/DND) polls."),
        new SettingDefinition(CallSource, "auto",
            "direct mode: where call state comes from: auto (Call Control API, falling back to XAPI ActiveCalls), callcontrol, or xapi."),
        new SettingDefinition(UseWebSocket, "true",
            "direct mode: true = also listen on the Call Control WebSocket so changes show instantly; polling continues as a safety net."),
        new SettingDefinition(AvailableProfiles, "Available",
            "Comma-separated 3CX status profile names that count as Available. Any other profile (Away, Out of office, Custom 1, Custom 2) shows the Away/DND color."),
        new SettingDefinition(DeviceModel, "screen",
            "Busy light make/model chosen in Settings. Informational; driver_type decides which driver is loaded."),
        new SettingDefinition(DriverType, "screen",
            "Light driver: screen (on-screen demo light, no hardware), luxafor_usb, kuando_usb, blynclight_usb, blink1_usb, http_webhook, or none (tray icon only)."),
        new SettingDefinition(BrightnessPercent, "100",
            "Light brightness, 1 to 100."),
        new SettingDefinition(LightScheme, "flashing",
            "flashing = color_ringing flashing while ringing, color_on_call while on a call, off the rest of the time. simple = the same without ringing. full = a color for each state (ringing, on a call, away, available)."),
        new SettingDefinition(ColorRinging, "0000FF",
            "Color while the extension is ringing. RRGGBB hex, or off."),
        new SettingDefinition(RingingBlink, "true",
            "true = blink while ringing, false = solid."),
        new SettingDefinition(ColorOnCall, "FF0000",
            "Color while on a call (talking or dialing). RRGGBB hex, or off."),
        new SettingDefinition(ColorAway, "FF9000",
            "Color for Do Not Disturb / Away / custom status. RRGGBB hex, or off."),
        new SettingDefinition(ColorAvailable, "00FF00",
            "Color when available. RRGGBB hex, or off to keep the light dark when idle."),
        new SettingDefinition(ColorUnknown, "off",
            "Color when the PBX cannot be reached. RRGGBB hex, or off."),
        new SettingDefinition(BlinkIntervalMs, "500",
            "Blink half-period in milliseconds (time on, then time off)."),
        new SettingDefinition(WebhookPreset, "shelly_rgb",
            "http_webhook only: which built-in request set was loaded (shelly_rgb, wled, luxafor_webhook, custom). Informational."),
        new SettingDefinition(WebhookHost, "",
            "http_webhook only: IP address or host name of the light, substituted for {host} in the request templates."),
        new SettingDefinition(WebhookUserId, "",
            "http_webhook only: value substituted for {user_id} (for example the Luxafor Webhook ID)."),
        new SettingDefinition(WebhookTemplates, "",
            "http_webhook only: the requests sent for each state. See README, section 'HTTP webhook templates'."),
        new SettingDefinition(WebhookTimeoutMs, "3000",
            "http_webhook only: request timeout in milliseconds."),
        new SettingDefinition(LogLevel, "info",
            "Log detail: debug, info, warn, or error."),
    };

    public static SettingDefinition? Find(string key) =>
        All.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}
