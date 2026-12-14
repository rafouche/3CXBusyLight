using BusyLight.Core.Config;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;

namespace BusyLight.Core.Engine;

public sealed record EngineStatus(LightState State, string? ProfileName, string? Error, string? LightError);

/// <summary>Everything the Connection Status window shows. Health: good, problem or starting.</summary>
public sealed record ConnectionReport(string Health, string Summary, IReadOnlyList<KeyValuePair<string, string>> Lines)
{
    /// <summary>Plain text for pasting into a ticket. Contains no passwords or keys.</summary>
    public string ToText() =>
        $"3CX Busy Light connection status - {Summary}{Environment.NewLine}" +
        string.Join(Environment.NewLine, Lines.Select(l => $"{l.Key}: {l.Value}"));
}

/// <summary>
/// The monitoring loop: poll the PBX, map to a light state, drive the light.
/// Designed to run for weeks unattended: every failure is caught, logged once, retried with backoff,
/// and after a few consecutive failures the light goes to the "unknown" colour rather than showing
/// a stale state.
/// </summary>
public sealed class BusyLightEngine : IAsyncDisposable
{
    private const int FailuresBeforeUnknown = 3;

    private readonly AppSettings _settings;
    private readonly IPbxMonitor _pbx;
    private readonly BusyLightDriver _driver;
    private readonly ILog _log;
    private readonly Func<bool> _pushConnected;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _testGate = new(1, 1);
    private Task? _loop;
    private volatile bool _paused;
    private volatile bool _forceApply;

    public event Action<EngineStatus>? StatusChanged;

    public EngineStatus Status { get; private set; } = new(LightState.Unknown, null, "Starting...", null);

    public BusyLightDriver Driver => _driver;

    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private DateTime? _lastGoodUtc;
    private DateTime? _lastChangeUtc;
    private string _lastChange = "";
    private int _failures;
    private int _changes;

    /// <summary>A snapshot of connection health for the status window. Safe to call from any thread.</summary>
    public ConnectionReport GetReport()
    {
        var status = Status;
        var now = DateTime.UtcNow;
        static string At(DateTime? utc, DateTime now) => utc == null ? "never"
            : $"{utc.Value.ToLocalTime():HH:mm:ss} ({Age(now - utc.Value)} ago)";
        static string Age(TimeSpan t) => t.TotalSeconds < 90 ? $"{Math.Max(0, (int)t.TotalSeconds)} s" : t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes} min" : $"{t.TotalHours:0.0} h";

        var lastGood = _lastGoodUtc;
        var health = status.Error != null ? (lastGood == null && now - _startedUtc < TimeSpan.FromSeconds(15) ? "starting" : "problem")
            : lastGood == null ? "starting" : "good";
        var stateText = status.State switch
        {
            LightState.OnCall => "On a call",
            LightState.Ringing => "Ringing",
            LightState.Away => "Away / DND" + (status.ProfileName != null ? $" ({status.ProfileName})" : ""),
            LightState.Available => _settings.ConnectionMode == "sip" ? "Not on a call" : "Available",
            _ => "Unknown",
        };
        var summary = health switch
        {
            "good" => $"Connected. Extension {_settings.ExtensionNumber}: {stateText}.",
            "starting" => "Connecting...",
            _ => status.Error ?? "Not connected.",
        };
        var mode = _settings.ConnectionMode switch
        {
            "sip" => "SIP busy lamp (BLF)",
            "relay" => $"Busylight relay ({_settings.RelayBaseUri})",
            _ => $"3CX API, direct ({_settings.PbxBaseUri})",
        };
        var lines = new List<KeyValuePair<string, string>>
        {
            new("Connection", health == "good" ? "GOOD" : health == "starting" ? "CONNECTING" : "PROBLEM"),
            new("Extension", _settings.ExtensionNumber),
            new("Current state", stateText),
            new("Mode", mode),
            new("Last confirmed by phone system", At(lastGood, now)),
            new("Last state change", _lastChangeUtc == null ? "none yet" : $"{_lastChange} at {At(_lastChangeUtc, now)}"),
            new("State changes seen", _changes.ToString()),
            new("Failed checks in a row", _failures.ToString()),
            new("Monitoring since", At(_startedUtc, now)),
        };
        if (status.Error != null) lines.Add(new("Problem", status.Error));
        if (_pbx is IConnectionDetails details) lines.AddRange(details.DescribeConnection());
        lines.Add(new("Light", _driver.DisplayName + (_driver.LastError != null ? " - PROBLEM: " + _driver.LastError : " - OK")));
        lines.Add(new("Colors", _settings.LightScheme switch
        {
            "simple" => "Simple (lit on a call, otherwise off)",
            "flashing" => "Flashing (flashes while ringing, lit on a call, otherwise off)",
            _ => "Full",
        }));
        return new ConnectionReport(health, summary, lines);
    }

    /// <param name="pushConnected">Returns true while the WebSocket is delivering change events, which lets polling slow down.</param>
    public BusyLightEngine(AppSettings settings, IPbxMonitor pbx, BusyLightDriver driver, ILog log,
        Func<bool>? pushConnected = null)
    {
        _settings = settings;
        _pbx = pbx;
        _driver = driver;
        _log = log;
        _pushConnected = pushConnected ?? (() => false);
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    /// <summary>Poll immediately (WebSocket event, or the user asked).</summary>
    public void Nudge()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { /* a wake-up is already pending */ }
    }

    /// <summary>Drop tokens and cached state and start over. Used by Reconnect Now and after sleep/wake.</summary>
    public void Reconnect()
    {
        _log.Info("Reconnect requested.");
        _pbx.Reset();
        _forceApply = true;
        Nudge();
    }

    /// <summary>Show each state for two seconds, then return to the live state.</summary>
    public async Task TestCycleAsync(CancellationToken ct = default)
    {
        if (!await _testGate.WaitAsync(0, ct).ConfigureAwait(false)) return; // a test is already running
        _paused = true;
        try
        {
            foreach (var state in new[] { LightState.Ringing, LightState.OnCall, LightState.Away, LightState.Available })
            {
                await _driver.ApplyAsync(ForceVisible(_settings.CommandFor(state), state), ct).ConfigureAwait(false);
                Publish(Status with { State = state, LightError = _driver.LastError });
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // App is closing mid-test.
        }
        finally
        {
            _paused = false;
            _forceApply = true;
            _testGate.Release();
            Nudge();
        }
    }

    // During a test a state configured as "off" would look like a broken light, so show a default colour.
    private static LightCommand ForceVisible(LightCommand command, LightState state) =>
        command.Effect != LightEffect.Off ? command : new LightCommand(state, new RgbColor(0, 255, 0), LightEffect.Solid);

    private async Task RunAsync(CancellationToken ct)
    {
        var via = _settings.ConnectionMode switch
        {
            "relay" => $"relay {_settings.RelayBaseUri}",
            "sip" => $"SIP BLF on {_settings.SipServer} ({_settings.SipTransport})",
            _ => $"PBX {_settings.PbxBaseUri}",
        };
        _log.Info($"Monitoring extension {_settings.ExtensionNumber} via {via}; light: {_driver.DisplayName}.");
        var failures = 0;
        string? profile = null;
        string? lastLoggedError = null;
        LightState? applied = null;
        var lastRefresh = DateTime.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            if (_paused)
            {
                await WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                continue;
            }

            var state = applied ?? LightState.Unknown;
            string? error = null;
            try
            {
                var snapshot = await _pbx.GetSnapshotAsync(ct).ConfigureAwait(false);
                profile = snapshot.ProfileName;
                state = StateMapper.Map(snapshot.Activity, profile, _settings.AvailableProfiles);

                if (failures > 0) _log.Info("Connection to the PBX restored.");
                failures = 0;
                _lastGoodUtc = DateTime.UtcNow;
                lastLoggedError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failures++;
                _failures = failures;
                error = ex is TaskCanceledException ? "The PBX did not answer in time." : ex.Message;
                if (error != lastLoggedError)
                {
                    _log.Warn($"PBX check failed: {error}");
                    lastLoggedError = error;
                }
                // Ride out a brief blip on the last known state; after that, stop showing stale information.
                if (failures >= FailuresBeforeUnknown) state = LightState.Unknown;
            }

            if (state != applied || _forceApply)
            {
                _forceApply = false;
                if (state != applied)
                {
                    _log.Info($"State: {applied?.ToString() ?? "(none)"} -> {state}" + (profile != null ? $" (profile: {profile})" : ""));
                    _lastChangeUtc = DateTime.UtcNow;
                    _lastChange = $"{applied?.ToString() ?? "(start)"} -> {state}";
                    _changes++;
                }
                await _driver.ApplyAsync(_settings.CommandFor(state), ct).ConfigureAwait(false);
                applied = state;
                lastRefresh = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - lastRefresh >= _driver.RefreshInterval)
            {
                await _driver.RefreshAsync(ct).ConfigureAwait(false);
                lastRefresh = DateTime.UtcNow;
            }

            if (error == null) _failures = 0;
            Publish(new EngineStatus(state, profile, error, _driver.LastError));
            await WaitAsync(NextDelay(failures), ct).ConfigureAwait(false);
        }
    }

    internal TimeSpan NextDelay(int failures)
    {
        var poll = _settings.PollIntervalSec;
        if (failures > 0) return TimeSpan.FromSeconds(Math.Min(30, poll * Math.Pow(2, Math.Min(failures, 6))));
        // Relay mode: the request itself waits for the next change, so ask again almost immediately.
        if (_pbx.IsPush) return TimeSpan.FromMilliseconds(250);
        // With push events flowing, polling is only a safety net.
        return TimeSpan.FromSeconds(_pushConnected() ? Math.Max(poll, 5) : poll);
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await _wake.WaitAsync(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private void Publish(EngineStatus status)
    {
        if (status == Status) return;
        Status = status;
        try { StatusChanged?.Invoke(status); } catch { /* a UI handler must not stop monitoring */ }
    }

    /// <summary>Stops monitoring and switches the light off.</summary>
    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); } catch { /* stopping */ }
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _driver.TurnOffAsync(timeout.Token).ConfigureAwait(false);
        }
        catch { /* best effort */ }
        await _driver.DisposeAsync().ConfigureAwait(false);
        if (_pbx is IAsyncDisposable disposable)
        {
            try { await disposable.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        }
        _cts.Dispose();
    }
}
