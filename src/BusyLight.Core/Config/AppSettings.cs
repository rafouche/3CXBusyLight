using System.Globalization;
using static BusyLight.Core.Config.SettingDefinitions;

namespace BusyLight.Core.Config;

/// <summary>Typed, validated snapshot of the settings table.</summary>
public sealed class AppSettings
{
    /// <summary>sip, relay or direct.</summary>
    public string ConnectionMode { get; set; } = "sip";
    /// <summary>flashing (flash while ringing, lit on a call, otherwise off), simple (lit on a call only) or full.</summary>
    public string LightScheme { get; set; } = "flashing";
    public string SipServer { get; set; } = "";
    public string SipTransport { get; set; } = "tcp";
    public string SipAuthId { get; set; } = "";
    public string SipPassword { get; set; } = "";
    public string SipFromExtension { get; set; } = "";
    public string SipRegister { get; set; } = "auto";
    /// <summary>Optional SBC / outbound proxy on the LAN, host or host:port.</summary>
    public string SipProxy { get; set; } = "";
    public string RelayUrl { get; set; } = "";
    public string RelayKey { get; set; } = "";
    public string PbxUrl { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientKey { get; set; } = "";
    public string ExtensionNumber { get; set; } = "";
    public double PollIntervalSec { get; set; } = 1.5;
    public double PresencePollIntervalSec { get; set; } = 5;
    /// <summary>auto, callcontrol or xapi.</summary>
    public string CallSource { get; set; } = "auto";
    public bool UseWebSocket { get; set; } = true;
    public IReadOnlyList<string> AvailableProfiles { get; set; } = new[] { "Available" };
    public string DeviceModel { get; set; } = "screen";
    public string DriverType { get; set; } = "screen";
    public int BrightnessPercent { get; set; } = 100;
    public RgbColor ColorRinging { get; set; } = new(0, 0, 255);
    public bool RingingBlink { get; set; } = true;
    public RgbColor ColorOnCall { get; set; } = new(255, 0, 0);
    public RgbColor ColorAway { get; set; } = new(255, 0x90, 0);
    public RgbColor ColorAvailable { get; set; } = new(0, 255, 0);
    public RgbColor ColorUnknown { get; set; } = RgbColor.Black;
    public int BlinkIntervalMs { get; set; } = 500;
    public string WebhookPreset { get; set; } = "shelly_rgb";
    public string WebhookHost { get; set; } = "";
    public string WebhookUserId { get; set; } = "";
    public string WebhookTemplates { get; set; } = "";
    public int WebhookTimeoutMs { get; set; } = 3000;
    public string LogLevel { get; set; } = "info";

    /// <summary>pbx_url normalised to scheme://host[:port] with no trailing slash.</summary>
    public Uri? PbxBaseUri
    {
        get
        {
            var text = PbxUrl.Trim();
            if (text.Length == 0) return null;
            if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
            return new Uri(uri.GetLeftPart(UriPartial.Authority));
        }
    }

    /// <summary>
    /// relay_url normalised to scheme://host[:port]. Must be https so the relay key is never sent in
    /// clear text; plain http is accepted only for a relay on this same PC (development).
    /// </summary>
    public Uri? RelayBaseUri
    {
        get
        {
            var text = RelayUrl.Trim();
            if (text.Length == 0) return null;
            if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) return null;
            return new Uri(uri.GetLeftPart(UriPartial.Authority));
        }
    }

    /// <summary>sip_server split into host and port (default 5060 for tcp, 5061 for tls). Null when not valid.</summary>
    public (string Host, int Port)? SipEndpoint => ParseSipHost(SipServer);

    /// <summary>sip_proxy (the SBC) split into host and port. Null when blank or not valid.</summary>
    public (string Host, int Port)? SipProxyEndpoint => ParseSipHost(SipProxy);

    private (string Host, int Port)? ParseSipHost(string value)
    {
        {
            var text = value.Trim();
            if (text.StartsWith("sip:", StringComparison.OrdinalIgnoreCase)) text = text[4..];
            if (text.Length == 0 || text.Contains('/') || text.Contains(' ') || text.Contains('@')) return null;
            var port = SipTransport == "tls" ? 5061 : 5060;
            var colon = text.LastIndexOf(':');
            if (colon > 0)
            {
                if (!int.TryParse(text[(colon + 1)..], out port) || port is < 1 or > 65535) return null;
                text = text[..colon];
            }
            return Uri.CheckHostName(text) == UriHostNameType.Unknown ? null : (text, port);
        }
    }

    public static AppSettings Load(ConfigStore store)
    {
        var s = new AppSettings
        {
            LightScheme = store.Get(SettingDefinitions.LightScheme).Trim().ToLowerInvariant() switch { "full" => "full", "simple" => "simple", _ => "flashing" },
            SipServer = store.Get(SettingDefinitions.SipServer).Trim(),
            SipTransport = store.Get(SettingDefinitions.SipTransport).Trim().ToLowerInvariant(),
            SipAuthId = store.Get(SettingDefinitions.SipAuthId).Trim(),
            SipPassword = store.Get(SettingDefinitions.SipPassword),
            SipFromExtension = store.Get(SettingDefinitions.SipFromExtension).Trim(),
            SipProxy = store.Get(SettingDefinitions.SipProxy).Trim(),
            SipRegister = store.Get(SettingDefinitions.SipRegister).Trim().ToLowerInvariant() switch { "never" => "never", "always" => "always", _ => "auto" },
            ConnectionMode = store.Get(SettingDefinitions.ConnectionMode).Trim().ToLowerInvariant(),
            RelayUrl = store.Get(SettingDefinitions.RelayUrl).Trim(),
            RelayKey = store.Get(SettingDefinitions.RelayKey).Trim(),
            PbxUrl = store.Get(SettingDefinitions.PbxUrl).Trim(),
            ClientId = store.Get(SettingDefinitions.ClientId).Trim(),
            ClientKey = store.Get(SettingDefinitions.ClientKey),
            ExtensionNumber = store.Get(SettingDefinitions.ExtensionNumber).Trim(),
            CallSource = store.Get(SettingDefinitions.CallSource).Trim().ToLowerInvariant(),
            DeviceModel = store.Get(SettingDefinitions.DeviceModel).Trim(),
            DriverType = store.Get(SettingDefinitions.DriverType).Trim().ToLowerInvariant(),
            WebhookPreset = store.Get(SettingDefinitions.WebhookPreset).Trim(),
            WebhookHost = store.Get(SettingDefinitions.WebhookHost).Trim(),
            WebhookUserId = store.Get(SettingDefinitions.WebhookUserId).Trim(),
            WebhookTemplates = store.Get(SettingDefinitions.WebhookTemplates),
            LogLevel = store.Get(SettingDefinitions.LogLevel).Trim().ToLowerInvariant(),
        };

        s.PollIntervalSec = Math.Clamp(ParseDouble(store.Get(SettingDefinitions.PollIntervalSec), 1.5), 0.5, 60);
        s.PresencePollIntervalSec = Math.Clamp(ParseDouble(store.Get(SettingDefinitions.PresencePollIntervalSec), 5), 1, 300);
        s.UseWebSocket = ParseBool(store.Get(SettingDefinitions.UseWebSocket), true);
        s.RingingBlink = ParseBool(store.Get(SettingDefinitions.RingingBlink), true);
        s.BrightnessPercent = Math.Clamp(ParseInt(store.Get(SettingDefinitions.BrightnessPercent), 100), 1, 100);
        s.BlinkIntervalMs = Math.Clamp(ParseInt(store.Get(SettingDefinitions.BlinkIntervalMs), 500), 100, 5000);
        s.WebhookTimeoutMs = Math.Clamp(ParseInt(store.Get(SettingDefinitions.WebhookTimeoutMs), 3000), 250, 30000);

        var profiles = store.Get(SettingDefinitions.AvailableProfiles)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        s.AvailableProfiles = profiles.Length > 0 ? profiles : new[] { "Available" };

        s.ColorRinging = ParseColor(store.Get(SettingDefinitions.ColorRinging), s.ColorRinging);
        s.ColorOnCall = ParseColor(store.Get(SettingDefinitions.ColorOnCall), s.ColorOnCall);
        s.ColorAway = ParseColor(store.Get(SettingDefinitions.ColorAway), s.ColorAway);
        s.ColorAvailable = ParseColor(store.Get(SettingDefinitions.ColorAvailable), s.ColorAvailable);
        s.ColorUnknown = ParseColor(store.Get(SettingDefinitions.ColorUnknown), s.ColorUnknown);
        return s;
    }

    /// <summary>Problems that stop monitoring from starting. Empty list = ready to run.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (ExtensionNumber.Length == 0 || !ExtensionNumber.All(char.IsAsciiDigit))
            problems.Add("Extension number is missing or not numeric.");

        if (ConnectionMode == "relay")
        {
            if (RelayBaseUri == null) problems.Add("Relay URL is missing or not a valid https address.");
            if (RelayKey.Length == 0) problems.Add("Relay key is missing.");
        }
        else if (ConnectionMode == "direct")
        {
            if (PbxBaseUri == null) problems.Add("PBX URL is missing or not a valid http(s) address.");
            if (ClientId.Length == 0) problems.Add("Client ID is missing.");
            if (ClientKey.Length == 0) problems.Add("API key (client secret) is missing.");
            if (CallSource is not ("auto" or "callcontrol" or "xapi"))
                problems.Add("call_source must be auto, callcontrol or xapi.");
        }
        else if (ConnectionMode == "sip")
        {
            if (SipEndpoint == null) problems.Add("SIP server is missing or not a valid host name.");
            if (SipTransport is not ("tcp" or "tls" or "udp")) problems.Add("sip_transport must be tcp, tls or udp.");
            if (SipProxy.Length > 0 && SipProxyEndpoint == null) problems.Add("SBC address is not a valid host name or IP address.");
            if (SipAuthId.Length == 0) problems.Add("SIP authentication ID is missing.");
            if (SipPassword.Length == 0) problems.Add("SIP password is missing.");
            if (SipFromExtension.Length > 0 && !SipFromExtension.All(char.IsAsciiDigit))
                problems.Add("SIP credentials extension must be numeric.");
        }
        else
        {
            problems.Add("connection_mode must be sip, relay or direct.");
        }
        return problems;
    }

    public bool IsConfigured => Validate().Count == 0;

    /// <summary>Options for sip mode. Call only after Validate() passes.</summary>
    public Sip.SipOptions ToSipOptions()
    {
        var (host, port) = SipEndpoint!.Value;
        var proxy = SipProxy.Length > 0 ? SipProxyEndpoint : null;
        return new Sip.SipOptions(host, port, SipTransport == "tls", ExtensionNumber,
            SipFromExtension.Length > 0 ? SipFromExtension : ExtensionNumber, SipAuthId, SipPassword, RegisterMode: SipRegister,
            ProxyHost: proxy?.Host, ProxyPort: proxy?.Port ?? 0, UseUdp: SipTransport == "udp");
    }

    /// <summary>The light command for a state, with brightness applied.</summary>
    public LightCommand CommandFor(LightState state)
    {
        var (color, blink) = state switch
        {
            LightState.Ringing => (ColorRinging, RingingBlink),
            LightState.OnCall => (ColorOnCall, false),
            LightState.Away => (ColorAway, false),
            LightState.Available => (ColorAvailable, false),
            _ => (ColorUnknown, false),
        };
        // Flashing scheme: flash while ringing, lit on a call, dark otherwise. Simple: no ringing either.
        var dark = LightScheme switch
        {
            "simple" => state is LightState.Ringing or LightState.Away or LightState.Available,
            "flashing" => state is LightState.Away or LightState.Available,
            _ => false,
        };
        if (dark) return LightCommand.Off(state);
        if (color.IsOff) return LightCommand.Off(state);
        return new LightCommand(state, color.Scale(BrightnessPercent), blink ? LightEffect.Blink : LightEffect.Solid);
    }

    private static double ParseDouble(string text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static bool ParseBool(string text, bool fallback) => text.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "on" => true,
        "false" or "0" or "no" or "off" => false,
        _ => fallback,
    };

    private static RgbColor ParseColor(string text, RgbColor fallback) =>
        RgbColor.TryParse(text, out var c) ? c : fallback;
}
