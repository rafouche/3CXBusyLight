using BusyLight.Core;
using BusyLight.Core.Drivers;
using BusyLight.Core.Engine;
using BusyLight.Core.Logging;

namespace BusyLight.Tests;

/// <summary>The whole pipeline: mocked PBX -> real client -> engine -> recording light.</summary>
public class EngineTests
{
    private sealed class RecordingDriver : BusyLightDriver
    {
        public readonly List<LightCommand> Commands = new();
        public RecordingDriver() : base(NullLog.Instance) { }
        public override string DriverType => "test";
        public override string DisplayName => "Recording light";
        protected override bool HasNativeBlink(LightCommand command) => true;
        protected override Task WriteAsync(LightCommand command, CancellationToken ct)
        {
            lock (Commands) Commands.Add(command);
            return Task.CompletedTask;
        }
        public LightCommand? Last { get { lock (Commands) return Commands.LastOrDefault(); } }
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Light_follows_the_extension_through_a_mobile_call_and_a_network_outage()
    {
        var pbx = new FakePbx();
        var (client, _) = pbx.CreateClient();
        var settings = FakePbx.Settings();
        settings.PollIntervalSec = 0.05;
        settings.PresencePollIntervalSec = 0.05;
        var driver = new RecordingDriver();
        var engine = new BusyLightEngine(settings, client, driver, NullLog.Instance);
        engine.Start();

        await WaitForAsync(() => driver.Last?.State == LightState.Available, "available (green)");
        Assert.Equal(new RgbColor(0, 255, 0), driver.Last!.Color);

        pbx.ParticipantsJson = Payloads.Participants(Payloads.Participant("Ringing", Payloads.MobileApp));
        await WaitForAsync(() => driver.Last?.State == LightState.Ringing, "ringing (blue blink)");
        Assert.Equal(LightEffect.Blink, driver.Last!.Effect);

        pbx.ParticipantsJson = Payloads.Participants(Payloads.Participant("Connected", Payloads.MobileApp));
        await WaitForAsync(() => driver.Last?.State == LightState.OnCall, "on call (red)");
        Assert.Equal(new RgbColor(255, 0, 0), driver.Last!.Color);

        pbx.ParticipantsJson = "[]";
        pbx.UsersJson = Payloads.User("Out of office");
        await WaitForAsync(() => driver.Last?.State == LightState.Away, "DND (amber)");

        // Network drops: after a few failed polls the light stops showing stale state...
        pbx.Offline = true;
        await WaitForAsync(() => driver.Last?.State == LightState.Unknown, "unknown (off) while offline");
        Assert.Equal(LightEffect.Off, driver.Last!.Effect);
        Assert.NotNull(engine.Status.Error);
        var offline = engine.GetReport();
        Assert.Equal("problem", offline.Health);
        Assert.Contains(offline.Lines, l => l.Key == "Problem");

        // ...and recovers by itself when the network returns (Reconnect skips the backoff wait).
        pbx.Offline = false;
        pbx.UsersJson = Payloads.User("Available");
        engine.Reconnect();
        await WaitForAsync(() => driver.Last?.State == LightState.Available, "available again after outage");
        await WaitForAsync(() => engine.GetReport().Health == "good", "status report good again");
        var report = engine.GetReport();
        Assert.StartsWith("Connected. Extension", report.Summary);
        Assert.Contains(report.Lines, l => l.Key == "Connection" && l.Value == "GOOD");
        Assert.DoesNotContain("api-key-value", report.ToText()); // safe to paste into a ticket

        await engine.DisposeAsync();
        Assert.Equal(LightEffect.Off, driver.Last!.Effect); // light is switched off on exit
    }

    [Fact]
    public void Polling_backs_off_on_failures_and_relaxes_when_push_events_are_connected()
    {
        var settings = FakePbx.Settings();
        settings.PollIntervalSec = 1.5;
        var pbx = new FakePbx();
        var pushConnected = false;
        var engine = new BusyLightEngine(settings, pbx.CreateClient().Client, new RecordingDriver(), NullLog.Instance, () => pushConnected);

        Assert.Equal(TimeSpan.FromSeconds(1.5), engine.NextDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(3), engine.NextDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30), engine.NextDelay(10));
        pushConnected = true;
        Assert.Equal(TimeSpan.FromSeconds(5), engine.NextDelay(0));
    }
}
