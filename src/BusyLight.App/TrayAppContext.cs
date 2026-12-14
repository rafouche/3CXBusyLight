using System.Diagnostics;
using BusyLight.Core;
using BusyLight.Core.Config;
using BusyLight.Core.Drivers;
using BusyLight.Core.Engine;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;
using BusyLight.Core.Sip;
using Microsoft.Win32;

namespace BusyLight.App;

/// <summary>The tray icon, its menu, and the lifetime of the monitoring engine.</summary>
internal sealed class TrayAppContext : ApplicationContext
{
    private readonly ConfigStore _store;
    private readonly RollingFileLog _log;
    private readonly Control _ui = new();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _testItem;
    private readonly ToolStripMenuItem _reconnectItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly System.Windows.Forms.Timer _blinkTimer = new() { Interval = 500 };
    private readonly HttpClient _pbxHttp;
    private readonly HttpClient _lightHttp = new();
    // Relay requests are long polls (the relay holds them until something changes), so no client-side
    // timeout here; RelayClient applies its own per-request limit.
    private readonly HttpClient _relayHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(8),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private AppSettings _settings = new();
    private BusyLightEngine? _engine;
    private CallControlSocket? _socket;
    private Color _iconColor = Color.Gray;
    private bool _iconBlink;
    private bool _blinkPhase;
    private bool _settingsOpen;
    private SettingsForm? _settingsForm;
    private Icon? _currentIcon;

    public TrayAppContext(ConfigStore store, RollingFileLog log, bool firstRun)
    {
        _store = store;
        _log = log;
        _ = _ui.Handle; // force handle creation so BeginInvoke works from background threads
        DriverCatalog.ScreenDriverFactory = driverLog => new ScreenLightDriver(driverLog, _ui);

        _pbxHttp = new HttpClient(new SocketsHttpHandler
        {
            // Re-resolve DNS and drop dead connections periodically (PBX failover, VPN changes, wake from sleep).
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8),
        })
        { Timeout = TimeSpan.FromSeconds(10) };

        _statusItem = new ToolStripMenuItem("Status: starting...", null, (_, _) => OpenStatus());
        _testItem = new ToolStripMenuItem("Test Light (Cycle Colors)", null, async (_, _) => await TestLightAsync());
        _reconnectItem = new ToolStripMenuItem("Reconnect Now", null, (_, _) => Reconnect());
        _autoStartItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleAutoStart())
        {
            Checked = AutoStart.IsEnabled,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripMenuItem("Connection Status...", null, (_, _) => OpenStatus()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_testItem);
        menu.Items.Add(new ToolStripMenuItem("Settings...", null, (_, _) => OpenSettings()));
        menu.Items.Add(new ToolStripMenuItem("Open Log Folder", null, (_, _) => OpenFolder(AppPaths.LogDirectory)));
        menu.Items.Add(_reconnectItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit", null, (_, _) => Quit()));

        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true, Text = "3CX Busy Light" };
        _tray.DoubleClick += (_, _) => OpenSettings();
        SetIcon(Color.Gray);

        _blinkTimer.Tick += (_, _) =>
        {
            _blinkPhase = !_blinkPhase;
            SetIcon(_blinkPhase ? Color.FromArgb(40, 40, 40) : _iconColor);
        };

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        StartMonitoring();
        if (firstRun || !_settings.IsConfigured)
        {
            // First run: go straight to setup instead of sitting silently in the tray.
            _ui.BeginInvoke(OpenSettings);
        }
    }

    // ---------------------------------------------------------------- engine lifetime

    private void StartMonitoring()
    {
        _settings = AppSettings.Load(_store);
        _log.MinimumLevel = _settings.LogLevel switch
        {
            "debug" => LogLevel.Debug,
            "warn" => LogLevel.Warn,
            "error" => LogLevel.Error,
            _ => LogLevel.Info,
        };

        var problems = _settings.Validate();
        if (problems.Count > 0)
        {
            _log.Warn("Not monitoring: " + string.Join(" ", problems));
            ShowStatus(new EngineStatus(LightState.Unknown, null, "Not configured. Open Settings.", null));
            _testItem.Enabled = false;
            _reconnectItem.Enabled = false;
            return;
        }

        IPbxMonitor client;
        if (_settings.ConnectionMode == "sip")
        {
            client = new SipBlfMonitor(_settings.ToSipOptions(), _log);
        }
        else if (_settings.ConnectionMode == "relay")
        {
            client = new RelayClient(_relayHttp, _settings.RelayBaseUri!, _settings.RelayKey, _settings.ExtensionNumber);
        }
        else
        {
            var baseUri = _settings.PbxBaseUri!;
            var tokens = new TokenProvider(_pbxHttp, baseUri, _settings.ClientId, _settings.ClientKey, _log);
            client = new ThreeCxClient(_pbxHttp, tokens, _settings, _log);
            if (_settings.UseWebSocket && _settings.CallSource != "xapi")
                _socket = new CallControlSocket(baseUri, tokens, _settings.ExtensionNumber, _log);
        }
        var driver = DriverCatalog.Create(_settings, _log, _lightHttp);

        var socket = _socket;
        _engine = new BusyLightEngine(_settings, client, driver, _log, () => socket?.IsConnected == true);
        _engine.StatusChanged += status => _ui.BeginInvoke(() => ShowStatus(status));
        if (socket != null)
        {
            var engine = _engine;
            socket.Nudge += engine.Nudge;
            socket.Start();
        }
        _engine.Start();
        _testItem.Enabled = true;
        _reconnectItem.Enabled = true;
    }

    private void StopMonitoring()
    {
        var engine = _engine;
        var socket = _socket;
        _engine = null;
        _socket = null;
        if (engine == null && socket == null) return;

        // Core code never captures the UI context, so blocking here briefly cannot deadlock.
        Task.Run(async () =>
        {
            if (socket != null) await socket.DisposeAsync();
            if (engine != null) await engine.DisposeAsync(); // also switches the light off
        }).Wait(TimeSpan.FromSeconds(6));
    }

    private void Reconnect()
    {
        if (_engine == null) StartMonitoring();
        else _engine.Reconnect();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _log.Info("PC is going to sleep; switching the light off.");
            try { _engine?.Driver.TurnOffAsync().Wait(TimeSpan.FromSeconds(2)); } catch { /* best effort */ }
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _log.Info("PC woke up; reconnecting in a few seconds.");
            // Give the network adapter a moment before the first request.
            Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => _ui.BeginInvoke(Reconnect));
        }
    }

    // ---------------------------------------------------------------- menu actions

    private async Task TestLightAsync()
    {
        var engine = _engine;
        if (engine == null) return;
        _testItem.Enabled = false;
        try
        {
            await engine.TestCycleAsync();
            if (engine.Driver.LastError is { } error)
                _tray.ShowBalloonTip(5000, "3CX Busy Light", "Light test failed: " + error, ToolTipIcon.Warning);
        }
        finally
        {
            _testItem.Enabled = _engine != null;
        }
    }

    private StatusForm? _statusForm;

    private void OpenStatus()
    {
        if (_statusForm is { IsDisposed: false })
        {
            _statusForm.Activate();
            return;
        }
        _statusForm = new StatusForm(() => _engine?.GetReport(), Reconnect, OpenSettings, () => OpenFolder(AppPaths.LogDirectory));
        _statusForm.Show();
    }

    /// <summary>Thread-safe: a second launch of the exe asked for the Settings window.</summary>
    public void RequestOpenSettings() => _ui.BeginInvoke(OpenSettings);

    /// <summary>Thread-safe: an installer or uninstaller asked this copy to close.</summary>
    public void RequestQuit() => _ui.BeginInvoke(() =>
    {
        _settingsForm?.Close();
        _statusForm?.Close();
        Quit();
    });

    private void OpenSettings()
    {
        if (_settingsOpen)
        {
            // Already open (perhaps behind another window): bring it to the front.
            _settingsForm?.Activate();
            return;
        }
        _settingsOpen = true;
        try
        {
            // Monitoring is paused while Settings is open so the Test buttons have the light
            // and the API client to themselves.
            StopMonitoring();
            ShowStatus(new EngineStatus(LightState.Unknown, null, "Paused while Settings is open.", null));
            using var form = new SettingsForm(_store, _log, _pbxHttp, _relayHttp, _lightHttp);
            _settingsForm = form;
            form.ShowDialog();
            _autoStartItem.Checked = AutoStart.IsEnabled;
        }
        catch (Exception ex)
        {
            _log.Error("Settings window failed.", ex);
        }
        finally
        {
            _settingsForm = null;
            _settingsOpen = false;
            StartMonitoring();
        }
    }

    private void ToggleAutoStart()
    {
        try
        {
            AutoStart.Set(!AutoStart.IsEnabled);
        }
        catch (Exception ex)
        {
            _log.Error("Could not change the start-with-Windows setting.", ex);
        }
        _autoStartItem.Checked = AutoStart.IsEnabled;
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Could not open folder.", ex);
        }
    }

    private void Quit()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _blinkTimer.Stop();
        StopMonitoring();
        _tray.Visible = false;
        ExitThread();
    }

    // ---------------------------------------------------------------- status display

    private void ShowStatus(EngineStatus status)
    {
        var stateText = status.State switch
        {
            LightState.Ringing => "Ringing",
            LightState.OnCall => "On Call",
            LightState.Away => string.IsNullOrEmpty(status.ProfileName) ? "Away / DND" : status.ProfileName,
            LightState.Available => "Available",
            _ => status.Error ?? "Unknown",
        };
        var extension = _settings.ExtensionNumber.Length > 0 ? _settings.ExtensionNumber : "(no extension)";
        var line = $"Status: {extension} ({stateText})";
        if (status.LightError != null) line += " - light problem";

        _statusItem.Text = line;
        _statusItem.ToolTipText = status.LightError ?? status.Error ?? "";
        var tip = "3CX Busy Light - " + line[8..];
        _tray.Text = tip.Length > 63 ? tip[..63] : tip; // NotifyIcon tooltips are length-limited

        var command = _settings.CommandFor(status.State);
        _iconColor = status.State == LightState.Unknown || command.Effect == LightEffect.Off
            ? (status.State == LightState.Unknown ? Color.Gray : Color.FromArgb(70, 70, 70))
            : Color.FromArgb(command.Color.R, command.Color.G, command.Color.B);
        _iconBlink = command.Effect == LightEffect.Blink;

        if (_iconBlink) _blinkTimer.Start();
        else _blinkTimer.Stop();
        SetIcon(_iconColor);
    }

    private void SetIcon(Color color)
    {
        var icon = IconFactory.Create(color);
        _tray.Icon = icon;
        _currentIcon?.Dispose();
        _currentIcon = icon;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _blinkTimer.Dispose();
            _tray.Dispose();
            _currentIcon?.Dispose();
            _pbxHttp.Dispose();
            _lightHttp.Dispose();
            _relayHttp.Dispose();
            _ui.Dispose();
        }
        base.Dispose(disposing);
    }
}
