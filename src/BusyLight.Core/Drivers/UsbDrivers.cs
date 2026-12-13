using BusyLight.Core.Logging;

namespace BusyLight.Core.Drivers;

/// <summary>
/// Luxafor Flag / Orb / Mute / Bluetooth dongle (USB 04D8:F372). 8-byte output reports, report ID 0.
///   Solid : 01 LED R G B 00 00 00        (LED FF = all)
///   Strobe: 03 LED R G B speed 00 repeat (repeat 0 = until the next command)
/// Reference: https://luxafor.com/help/developers/luxafor-flaghid-reference/
/// </summary>
public sealed class LuxaforDriver : HidBusyLightDriver
{
    private static readonly UsbId[] Ids = { new(0x04D8, 0xF372) };

    public LuxaforDriver(ILog log, Func<IReadOnlyList<UsbId>, bool, IHidPort?>? open = null) : base(log, open) { }

    public override string DriverType => "luxafor_usb";
    public override string DisplayName => "Luxafor (USB)";
    public override IReadOnlyList<UsbId> UsbIds => Ids;
    protected override bool HasNativeBlink(LightCommand command) => true;

    protected override byte[] BuildReport(LightCommand command) => BuildReport(command, BlinkIntervalMs);

    internal static byte[] BuildReport(LightCommand command, int blinkIntervalMs)
    {
        var c = command.Effect == LightEffect.Off ? RgbColor.Black : command.Color;
        if (command.Effect == LightEffect.Blink)
        {
            // Strobe speed is a device-specific step count, not milliseconds; 500 ms maps to 20.
            var speed = (byte)Math.Clamp(blinkIntervalMs / 25, 1, 255);
            return new byte[] { 0x00, 0x03, 0xFF, c.R, c.G, c.B, speed, 0x00, 0x00 };
        }
        return new byte[] { 0x00, 0x01, 0xFF, c.R, c.G, c.B, 0x00, 0x00, 0x00 };
    }
}

/// <summary>
/// Kuando Busylight UC Alpha / UC Omega (Plenom, USB 27BB:3BCx). 64-byte packet, report ID 0:
/// seven 8-byte program steps, then sensitivity, timeout, trigger, FF FF FF and a 16-bit checksum
/// (big-endian sum of bytes 0..61). Colours are PWM 0..100. The light switches itself off if the PC
/// goes quiet, so a keep-alive (0x8F = 15 s) is sent on every refresh.
/// Reference: Plenom "Busylight HID communication protocol specification" rev 2.2.
/// </summary>
public sealed class KuandoDriver : HidBusyLightDriver
{
    private static readonly UsbId[] Ids =
    {
        new(0x27BB, 0x3BCA), new(0x27BB, 0x3BCB), new(0x27BB, 0x3BCD),
        new(0x27BB, 0x3BCE), new(0x27BB, 0x3BCF), new(0x04D8, 0xF848),
    };

    public KuandoDriver(ILog log, Func<IReadOnlyList<UsbId>, bool, IHidPort?>? open = null) : base(log, open) { }

    public override string DriverType => "kuando_usb";
    public override string DisplayName => "Kuando Busylight (USB)";
    public override IReadOnlyList<UsbId> UsbIds => Ids;
    public override TimeSpan RefreshInterval => TimeSpan.FromSeconds(7);
    protected override bool HasNativeBlink(LightCommand command) => true;

    protected override byte[] BuildReport(LightCommand command) => BuildReport(command, BlinkIntervalMs);

    protected override Task WriteRefreshAsync(LightCommand command, CancellationToken ct)
    {
        Send(BuildKeepAlive());
        // Solid colours are re-sent too so a replugged light recovers. A blink program is left alone
        // (re-sending would restart it mid-flash); the next state change rewrites it anyway.
        if (command.Effect != LightEffect.Blink) Send(BuildReport(command, BlinkIntervalMs));
        return Task.CompletedTask;
    }

    internal static byte[] BuildReport(LightCommand command, int blinkIntervalMs)
    {
        var c = command.Effect == LightEffect.Off ? RgbColor.Black : command.Color;
        var packet = new byte[64];
        packet[0] = 0x10; // jump to step 0 (loop on this step)
        packet[2] = Pwm(c.R);
        packet[3] = Pwm(c.G);
        packet[4] = Pwm(c.B);
        if (command.Effect == LightEffect.Blink)
        {
            var tenths = (byte)Math.Clamp(blinkIntervalMs / 100, 1, 255);
            packet[1] = 0x01; // repeat count
            packet[5] = tenths; // on time, 0.1 s units
            packet[6] = tenths; // off time
        }
        packet[7] = 0x80; // update audio: ringtone off, volume 0
        return Finish(packet);
    }

    internal static byte[] BuildKeepAlive()
    {
        var packet = new byte[64];
        packet[0] = 0x8F; // keep-alive, 15 second timeout
        return Finish(packet);
    }

    private static byte Pwm(byte value) => (byte)(value * 100 / 255);

    private static byte[] Finish(byte[] packet)
    {
        packet[59] = 0xFF;
        packet[60] = 0xFF;
        packet[61] = 0xFF;
        var sum = 0;
        for (var i = 0; i < 62; i++) sum += packet[i];
        packet[62] = (byte)(sum >> 8);
        packet[63] = (byte)sum;

        var report = new byte[65]; // leading report ID 0
        Array.Copy(packet, 0, report, 1, 64);
        return report;
    }
}

/// <summary>
/// Embrava Blynclight / Plus / Mini (USB 2C0D:xxxx, older 0E53:251x) and the Plantronics Status
/// Indicator. 9-byte output report: 00 RED BLUE GREEN flags music volume FF 22 (note blue before green).
/// flags: 0x01 off, 0x02 dim, 0x04 flash, speed in bits 3-5 (0x08 slow, 0x10 medium, 0x20 fast).
/// Reference: busylight-core (github.com/JnyJny/busylight-core), vendors/embrava.
/// </summary>
public sealed class BlynclightDriver : HidBusyLightDriver
{
    private static readonly UsbId[] Ids =
    {
        new(0x2C0D, 0x0001), new(0x2C0D, 0x000C), new(0x2C0D, 0x0002), new(0x2C0D, 0x0010),
        new(0x2C0D, 0x0003), new(0x2C0D, 0x000A), new(0x0E53, 0x2516), new(0x0E53, 0x2517),
        new(0x0E53, 0x2519), new(0x047F, 0xD005),
    };

    public BlynclightDriver(ILog log, Func<IReadOnlyList<UsbId>, bool, IHidPort?>? open = null) : base(log, open) { }

    public override string DriverType => "blynclight_usb";
    public override string DisplayName => "Embrava Blynclight (USB)";
    public override IReadOnlyList<UsbId> UsbIds => Ids;
    protected override bool HasNativeBlink(LightCommand command) => true;

    protected override byte[] BuildReport(LightCommand command) => BuildReport(command, BlinkIntervalMs);

    internal static byte[] BuildReport(LightCommand command, int blinkIntervalMs)
    {
        var off = command.Effect == LightEffect.Off || command.Color.IsOff;
        var c = off ? RgbColor.Black : command.Color;
        byte flags = 0;
        if (off) flags |= 0x01;
        if (command.Effect == LightEffect.Blink)
        {
            // Only three firmware speeds exist; pick the nearest to the configured interval.
            var speed = blinkIntervalMs >= 700 ? 0x08 : blinkIntervalMs >= 350 ? 0x10 : 0x20;
            flags |= (byte)(0x04 | speed);
        }
        return new byte[] { 0x00, c.R, c.B, c.G, flags, 0x00, 0x00, 0xFF, 0x22 };
    }
}

/// <summary>
/// ThingM blink(1) mk1/mk2/mk3 (USB 27B8:01ED). Feature report ID 1: 01 'n' R G B 00 00 00 00 = set now.
/// Blinking uses the base-class software blink. Reference: github.com/todbot/blink1 docs/blink1-hid-commands.md
/// </summary>
public sealed class Blink1Driver : HidBusyLightDriver
{
    private static readonly UsbId[] Ids = { new(0x27B8, 0x01ED) };

    public Blink1Driver(ILog log, Func<IReadOnlyList<UsbId>, bool, IHidPort?>? open = null) : base(log, open) { }

    public override string DriverType => "blink1_usb";
    public override string DisplayName => "ThingM blink(1) (USB)";
    public override IReadOnlyList<UsbId> UsbIds => Ids;
    protected override bool UseFeatureReport => true;

    protected override byte[] BuildReport(LightCommand command) => BuildSetNow(command);

    internal static byte[] BuildSetNow(LightCommand command)
    {
        var c = command.Effect == LightEffect.Off ? RgbColor.Black : command.Color;
        return new byte[] { 0x01, (byte)'n', c.R, c.G, c.B, 0x00, 0x00, 0x00, 0x00 };
    }
}
