using BusyLight.Core;
using BusyLight.Core.Config;

namespace BusyLight.Tests;

public sealed class ConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "busylight-tests-" + Guid.NewGuid().ToString("N"));

    private sealed class ReverseProtector : IValueProtector
    {
        public string Protect(string plainText) => new(plainText.Reverse().ToArray());
        public string Unprotect(string protectedText) => new(protectedText.Reverse().ToArray());
    }

    private ConfigStore NewStore() => new(Path.Combine(_dir, "config.db"), new ReverseProtector());

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    [Fact]
    public void First_run_creates_a_documented_template_with_defaults()
    {
        var store = NewStore();
        Assert.True(store.EnsureCreated());
        Assert.False(store.EnsureCreated()); // second start is not a first run

        var settings = AppSettings.Load(store);
        Assert.False(settings.IsConfigured);
        Assert.Equal("sip", settings.ConnectionMode);
        Assert.Equal("flashing", settings.LightScheme);
        Assert.Equal(1.5, settings.PollIntervalSec);
        Assert.Equal("screen", settings.DriverType); // works with no hardware attached
        Assert.All(SettingDefinitions.All, d => Assert.False(string.IsNullOrWhiteSpace(d.Description)));
    }

    [Fact]
    public void Values_survive_restart_and_are_not_overwritten_by_reseeding()
    {
        var store = NewStore();
        store.EnsureCreated();
        store.Set(SettingDefinitions.PbxUrl, "altec.example.3cx.us");
        store.Set(SettingDefinitions.ExtensionNumber, "105");

        var reopened = NewStore();
        reopened.EnsureCreated();
        var settings = AppSettings.Load(reopened);
        Assert.Equal("105", settings.ExtensionNumber);
        Assert.Equal(new Uri("https://altec.example.3cx.us"), settings.PbxBaseUri); // scheme added, path stripped
    }

    [Fact]
    public void Api_key_is_stored_protected_not_in_plain_text()
    {
        var store = NewStore();
        store.EnsureCreated();
        store.Set(SettingDefinitions.ClientKey, "s3cr3t-value");

        Assert.Equal("s3cr3t-value", store.Get(SettingDefinitions.ClientKey));
        Assert.DoesNotContain("s3cr3t-value", store.GetRaw(SettingDefinitions.ClientKey));
    }

    [Fact]
    public void Unknown_keys_are_rejected()
    {
        var store = NewStore();
        store.EnsureCreated();
        Assert.Throws<ArgumentException>(() => store.Set("no_such_setting", "x"));
    }

    [Fact]
    public void Spec_colour_mapping_and_available_off_option()
    {
        var settings = new AppSettings { BrightnessPercent = 100, LightScheme = "full" };
        Assert.Equal(new LightCommand(LightState.Ringing, new RgbColor(0, 0, 255), LightEffect.Blink), settings.CommandFor(LightState.Ringing));
        Assert.Equal(new LightCommand(LightState.OnCall, new RgbColor(255, 0, 0), LightEffect.Solid), settings.CommandFor(LightState.OnCall));
        Assert.Equal(LightEffect.Solid, settings.CommandFor(LightState.Away).Effect);
        Assert.Equal(new RgbColor(0, 255, 0), settings.CommandFor(LightState.Available).Color);
        Assert.Equal(LightEffect.Off, settings.CommandFor(LightState.Unknown).Effect);

        settings.ColorAvailable = RgbColor.Black; // "off"
        Assert.Equal(LightEffect.Off, settings.CommandFor(LightState.Available).Effect);

        settings.BrightnessPercent = 50;
        Assert.Equal(new RgbColor(127, 0, 0), settings.CommandFor(LightState.OnCall).Color);
    }

    [Theory]
    [InlineData("FF8000", true, 255, 128, 0)]
    [InlineData("#00ff00", true, 0, 255, 0)]
    [InlineData("off", true, 0, 0, 0)]
    [InlineData("red", false, 0, 0, 0)]
    public void Colour_parsing(string text, bool ok, byte r, byte g, byte b)
    {
        Assert.Equal(ok, RgbColor.TryParse(text, out var colour));
        Assert.Equal(new RgbColor(r, g, b), colour);
    }
}
