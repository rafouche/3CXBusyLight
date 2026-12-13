using BusyLight.Core;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;

namespace BusyLight.Tests;

public class DriverTests
{
    private static readonly LightCommand Red = new(LightState.OnCall, new RgbColor(255, 0, 0), LightEffect.Solid);
    private static readonly LightCommand BlueBlink = new(LightState.Ringing, new RgbColor(0, 0, 255), LightEffect.Blink);

    private sealed class FakePort : IHidPort
    {
        public readonly List<byte[]> Written = new();
        public readonly List<byte[]> Features = new();
        public bool Broken;
        public string Description => "fake";
        public int OutputReportLength { get; init; } = 9;
        public int FeatureReportLength { get; init; } = 9;
        public void Write(byte[] report) { if (Broken) throw new IOException("device removed"); Written.Add(report); }
        public void SetFeature(byte[] report) { if (Broken) throw new IOException("device removed"); Features.Add(report); }
        public void Dispose() { }
    }

    [Fact]
    public void Luxafor_solid_and_strobe_packets()
    {
        Assert.Equal(new byte[] { 0, 0x01, 0xFF, 255, 0, 0, 0, 0, 0 }, LuxaforDriver.BuildReport(Red, 500));
        Assert.Equal(new byte[] { 0, 0x03, 0xFF, 0, 0, 255, 20, 0, 0 }, LuxaforDriver.BuildReport(BlueBlink, 500));
        Assert.Equal(new byte[] { 0, 0x01, 0xFF, 0, 0, 0, 0, 0, 0 }, LuxaforDriver.BuildReport(LightCommand.Off(), 500));
    }

    [Fact]
    public void Kuando_packet_layout_and_checksum()
    {
        var report = KuandoDriver.BuildReport(Red, 500);
        Assert.Equal(65, report.Length);
        Assert.Equal(0x00, report[0]);            // report ID
        Assert.Equal(0x10, report[1]);            // jump to step 0
        Assert.Equal(new byte[] { 100, 0, 0 }, report[3..6]); // PWM 0..100
        Assert.Equal(0x80, report[8]);            // audio off
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF }, report[60..63]);
        var sum = report[1..63].Sum(b => b);
        Assert.Equal(sum, (report[63] << 8) | report[64]);

        var blink = KuandoDriver.BuildReport(BlueBlink, 500);
        Assert.Equal(new byte[] { 0x10, 0x01, 0, 0, 100, 5, 5, 0x80 }, blink[1..9]);

        Assert.Equal(0x8F, KuandoDriver.BuildKeepAlive()[1]);
    }

    [Fact]
    public void Blynclight_uses_red_blue_green_order_and_flag_bits()
    {
        var amber = new LightCommand(LightState.Away, new RgbColor(255, 0x90, 0), LightEffect.Solid);
        Assert.Equal(new byte[] { 0, 255, 0, 0x90, 0x00, 0, 0, 0xFF, 0x22 }, BlynclightDriver.BuildReport(amber, 500));
        Assert.Equal(new byte[] { 0, 0, 255, 0, 0x14, 0, 0, 0xFF, 0x22 }, BlynclightDriver.BuildReport(BlueBlink, 500));
        Assert.Equal(0x01, BlynclightDriver.BuildReport(LightCommand.Off(), 500)[4]);
    }

    [Fact]
    public void Blink1_set_now_feature_report()
    {
        Assert.Equal(new byte[] { 0x01, (byte)'n', 255, 0, 0, 0, 0, 0, 0 }, Blink1Driver.BuildSetNow(Red));
    }

    [Fact]
    public async Task Usb_driver_reports_a_missing_light_then_recovers_when_it_is_plugged_in()
    {
        FakePort? port = null;
        await using var driver = new LuxaforDriver(NullLog.Instance, (_, _) => port);

        await driver.ApplyAsync(Red);                 // unplugged: must not throw
        Assert.Contains("not found", driver.LastError);

        port = new FakePort();                        // plugged in
        await driver.RefreshAsync();                  // the engine's periodic refresh
        Assert.Null(driver.LastError);
        Assert.Equal(LuxaforDriver.BuildReport(Red, 500), port.Written.Single());
    }

    [Fact]
    public async Task Usb_driver_reopens_after_a_stale_handle()
    {
        var first = new FakePort();
        var second = new FakePort();
        var opens = 0;
        await using var driver = new LuxaforDriver(NullLog.Instance, (_, _) => ++opens == 1 ? first : second);

        await driver.ApplyAsync(Red);
        first.Broken = true;                          // unplug + replug invalidates the old handle
        await driver.ApplyAsync(BlueBlink);

        Assert.Null(driver.LastError);
        Assert.Single(second.Written);
    }

    [Fact]
    public async Task Reports_are_padded_to_the_device_report_length()
    {
        var port = new FakePort { OutputReportLength = 65 };
        await using var driver = new BlynclightDriver(NullLog.Instance, (_, _) => port);
        await driver.ApplyAsync(Red);
        Assert.Equal(65, port.Written.Single().Length);
    }

    [Fact]
    public async Task Software_blink_alternates_colour_and_off_for_lights_without_firmware_blink()
    {
        var port = new FakePort();
        await using var driver = new Blink1Driver(NullLog.Instance, (_, _) => port) { BlinkIntervalMs = 100 };

        await driver.ApplyAsync(BlueBlink);
        await Task.Delay(450);
        await driver.ApplyAsync(Red);
        var frames = port.Features.ToList();

        Assert.True(frames.Count >= 4, $"expected several blink frames, got {frames.Count}");
        Assert.Equal(255, frames[0][4]);              // blue on
        Assert.Equal(0, frames[1][4]);                // off
        Assert.Equal(255, frames[^1][2]);             // ends on the new solid red
    }

    [Fact]
    public async Task Kuando_refresh_sends_keepalive()
    {
        var port = new FakePort { OutputReportLength = 65 };
        await using var driver = new KuandoDriver(NullLog.Instance, (_, _) => port);
        await driver.ApplyAsync(Red);
        await driver.RefreshAsync();
        Assert.Equal(0x8F, port.Written[1][1]);
        Assert.Equal(3, port.Written.Count);          // colour, keep-alive, colour again
    }
}
