using BusyLight.Core.Config;
using BusyLight.Core.Logging;

namespace BusyLight.Core.Drivers;

/// <summary>A light the user can pick in Settings (make/model), and the driver + preset it maps to.</summary>
public sealed record DeviceModel(string Id, string DisplayName, string DriverType, string? WebhookPreset, string Notes);

public static class DriverCatalog
{
    /// <summary>
    /// Builds the on-screen demo light. Set by the Windows app; Core has no UI, so without it the
    /// "screen" driver falls back to tray-icon-only.
    /// </summary>
    public static Func<ILog, BusyLightDriver>? ScreenDriverFactory { get; set; }

    public static readonly IReadOnlyList<DeviceModel> Models = new[]
    {
        new DeviceModel("screen", "On-screen light (demo / test, no hardware)", "screen", null,
            "Shows a round light in the corner of the screen. Use it to prove the phone-system connection before a real light is plugged in. Drag it to move it."),
        new DeviceModel("luxafor_flag", "Luxafor Flag / Flag 2 (USB)", "luxafor_usb", null,
            "Recommended. Small flag that clips to a monitor. Firmware strobe for ringing."),
        new DeviceModel("luxafor_other", "Luxafor Orb / Colorblind Flag / Bluetooth dongle (USB)", "luxafor_usb", null,
            "Same USB protocol as the Flag."),
        new DeviceModel("kuando_omega", "Kuando Busylight UC Omega (USB)", "kuando_usb", null,
            "Brightest, visible from all sides. Good for open offices and cubicle walls."),
        new DeviceModel("kuando_alpha", "Kuando Busylight UC Alpha (USB)", "kuando_usb", null,
            "Smaller Kuando model; same protocol as the Omega."),
        new DeviceModel("embrava_blynclight", "Embrava Blynclight / Plus / Mini (USB)", "blynclight_usb", null,
            "Also covers the Plantronics Status Indicator."),
        new DeviceModel("blink1", "ThingM blink(1) mk2 / mk3 (USB)", "blink1_usb", null,
            "Tiny USB-stick light. Open hardware."),
        new DeviceModel("shelly_rgb", "Shelly Gen2/Gen3 RGB device (network)", "http_webhook", "shelly_rgb",
            "For example Shelly Plus RGBW PM in the 'rgb' profile driving an LED strip or door sign."),
        new DeviceModel("wled", "WLED LED controller (network)", "http_webhook", "wled",
            "Any ESP32/ESP8266 running WLED. Uses the built-in Blink effect for ringing."),
        new DeviceModel("luxafor_webhook", "Luxafor Webhook API (cloud, needs Luxafor app)", "http_webhook", "luxafor_webhook",
            "Only for a Luxafor that is on a different PC. The Luxafor app must be running there."),
        new DeviceModel("custom_http", "Custom HTTP webhook (network)", "http_webhook", "custom",
            "Write your own requests for Home Assistant, Node-RED, or any REST-controlled light."),
        new DeviceModel("none", "No light (tray icon only)", "none", null,
            "Run without hardware; the tray icon still shows the status."),
    };

    public static DeviceModel Find(string? id) =>
        Models.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Models[0];

    /// <summary>Builds the driver named by driver_type. Unknown values fall back to tray-icon-only.</summary>
    public static BusyLightDriver Create(AppSettings settings, ILog log, HttpClient http)
    {
        BusyLightDriver driver = settings.DriverType switch
        {
            "luxafor_usb" => new LuxaforDriver(log),
            "kuando_usb" => new KuandoDriver(log),
            "blynclight_usb" => new BlynclightDriver(log),
            "blink1_usb" => new Blink1Driver(log),
            "http_webhook" => new HttpWebhookDriver(log, http, settings.WebhookTemplates, settings.WebhookHost,
                settings.WebhookUserId, settings.BrightnessPercent, settings.WebhookTimeoutMs),
            "screen" => ScreenDriverFactory?.Invoke(log) ?? new NullDriver(log),
            "none" => new NullDriver(log),
            _ => Unknown(settings.DriverType, log),
        };
        driver.BlinkIntervalMs = settings.BlinkIntervalMs;
        return driver;
    }

    /// <summary>Connected USB lights that a driver type recognises (empty for network drivers).</summary>
    public static IReadOnlyList<string> DetectUsb(string driverType)
    {
        IReadOnlyList<UsbId> ids = driverType switch
        {
            "luxafor_usb" => new LuxaforDriver(NullLog.Instance).UsbIds,
            "kuando_usb" => new KuandoDriver(NullLog.Instance).UsbIds,
            "blynclight_usb" => new BlynclightDriver(NullLog.Instance).UsbIds,
            "blink1_usb" => new Blink1Driver(NullLog.Instance).UsbIds,
            _ => Array.Empty<UsbId>(),
        };
        return ids.Count == 0 ? Array.Empty<string>() : HidSharpPort.Describe(ids);
    }

    private static BusyLightDriver Unknown(string driverType, ILog log)
    {
        log.Error($"Unknown driver_type '{driverType}'. Running with no light. Open Settings and choose a light.");
        return new NullDriver(log);
    }

}

/// <summary>Ready-made webhook_templates text for common network lights.</summary>
public static class WebhookPresets
{
    public static string Get(string? preset) => (preset ?? "").ToLowerInvariant() switch
    {
        "shelly_rgb" => ShellyRgb,
        "wled" => Wled,
        "luxafor_webhook" => LuxaforWebhook,
        _ => Custom,
    };

    // Shelly Gen2/Gen3 RPC over HTTP. The device must be in the "rgb" profile (RGB.Set); in the "rgbw"
    // profile change the method to RGBW.Set. Shelly has no blink command, so ringing is blinked by the app.
    public const string ShellyRgb =
        """
        [default]
        POST http://{host}/rpc
        {"id":1,"method":"RGB.Set","params":{"id":0,"on":true,"rgb":[{r},{g},{b}],"brightness":{brightness}}}

        [off]
        POST http://{host}/rpc
        {"id":1,"method":"RGB.Set","params":{"id":0,"on":false}}
        """;

    // WLED JSON API. fx 0 = Solid, fx 1 = Blink (built in, so no app-side blinking).
    public const string Wled =
        """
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
        """;

    // Luxafor Webhook API (classic Luxafor app 2.x). {user_id} = Luxafor ID from the app's Webhook tab.
    // The blink endpoint only accepts named colours, so ringing is fixed to blue.
    public const string LuxaforWebhook =
        """
        [default]
        POST https://api.luxafor.com/webhook/v1/actions/solid_color
        {"userId":"{user_id}","actionFields":{"color":"custom","custom_color":"{hex}"}}

        [ringing]
        POST https://api.luxafor.com/webhook/v1/actions/blink
        @native_blink
        {"userId":"{user_id}","actionFields":{"color":"blue"}}

        [off]
        POST https://api.luxafor.com/webhook/v1/actions/solid_color
        {"userId":"{user_id}","actionFields":{"color":"custom","custom_color":"000000"}}
        """;

    public const string Custom =
        """
        # One section per state: [ringing] [on_call] [away] [available] [off], or [default] for the rest.
        # Line 1: METHOD URL. Then optional 'Header: value' lines, optional @native_blink, then the body.
        # Placeholders: {host} {user_id} {state} {r} {g} {b} {hex} {brightness} {bri255}
        [default]
        POST http://{host}/api/light
        {"state":"{state}","color":"#{hex}","brightness":{brightness}}

        [off]
        POST http://{host}/api/light
        {"state":"off"}
        """;
}
