using BusyLight.Core.Logging;

namespace BusyLight.Core.Drivers;

/// <summary>
/// Base class for every light. A driver only has to implement WriteAsync (show this command now,
/// throw if the device cannot be reached). The base class provides:
///  - ApplyAsync that never throws (failures are recorded in LastError and retried by RefreshAsync),
///  - a software blink for hardware with no built-in blink,
///  - serialised access so the device never sees overlapping writes.
/// </summary>
public abstract class BusyLightDriver : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _blinkCts;
    private Task? _blinkTask;
    private LightCommand _current = LightCommand.Off();
    private string? _lastLoggedError;

    protected ILog Log { get; }

    protected BusyLightDriver(ILog log) => Log = log;

    /// <summary>Value of the driver_type setting this driver answers to.</summary>
    public abstract string DriverType { get; }

    public abstract string DisplayName { get; }

    /// <summary>Half-period used for blinking (on time, then off time).</summary>
    public int BlinkIntervalMs { get; set; } = 500;

    /// <summary>How often the engine should call RefreshAsync (re-assert colour, keep-alive, reconnect).</summary>
    public virtual TimeSpan RefreshInterval => TimeSpan.FromSeconds(10);

    /// <summary>Null when the last write succeeded.</summary>
    public string? LastError { get; private set; }

    public LightCommand Current => _current;

    /// <summary>Show a command. Never throws; check LastError.</summary>
    public async Task ApplyAsync(LightCommand command, CancellationToken ct = default)
    {
        await StopBlinkAsync().ConfigureAwait(false);
        _current = command;

        if (command.Effect == LightEffect.Blink && !HasNativeBlink(command))
        {
            _blinkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _blinkTask = Task.Run(() => SoftwareBlinkAsync(command, _blinkCts.Token), CancellationToken.None);
            return;
        }
        await SafeWriteAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-send the current command. Called periodically so a light that was unplugged, power-cycled
    /// or asleep comes back in the right colour without any user action.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_blinkTask is { IsCompleted: false }) return; // the blink loop is already writing
        await SafeWriteAsync(_current, ct, isRefresh: true).ConfigureAwait(false);
    }

    public Task TurnOffAsync(CancellationToken ct = default) => ApplyAsync(LightCommand.Off(), ct);

    /// <summary>True when the device can blink this command by itself (firmware strobe, WLED effect...).</summary>
    protected virtual bool HasNativeBlink(LightCommand command) => false;

    /// <summary>Send the command to the device. Throw on any failure.</summary>
    protected abstract Task WriteAsync(LightCommand command, CancellationToken ct);

    /// <summary>Periodic re-send. Override when a keep-alive packet is needed.</summary>
    protected virtual Task WriteRefreshAsync(LightCommand command, CancellationToken ct) => WriteAsync(command, ct);

    private async Task SoftwareBlinkAsync(LightCommand command, CancellationToken ct)
    {
        var on = command with { Effect = LightEffect.Solid };
        var off = LightCommand.Off(command.State);
        var lit = true;
        while (!ct.IsCancellationRequested)
        {
            await SafeWriteAsync(lit ? on : off, ct).ConfigureAwait(false);
            lit = !lit;
            try { await Task.Delay(BlinkIntervalMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task StopBlinkAsync()
    {
        if (_blinkCts == null) return;
        _blinkCts.Cancel();
        if (_blinkTask != null)
        {
            try { await _blinkTask.ConfigureAwait(false); } catch { /* already handled */ }
        }
        _blinkCts.Dispose();
        _blinkCts = null;
        _blinkTask = null;
    }

    private async Task SafeWriteAsync(LightCommand command, CancellationToken ct, bool isRefresh = false)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (isRefresh) await WriteRefreshAsync(command, ct).ConfigureAwait(false);
            else await WriteAsync(command, ct).ConfigureAwait(false);

            if (LastError != null) Log.Info($"{DisplayName}: light is responding again.");
            LastError = null;
            _lastLoggedError = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Superseded by a newer command or shutting down.
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            if (_lastLoggedError != ex.Message)
            {
                // Log each distinct problem once, not every refresh, to keep the log readable.
                Log.Warn($"{DisplayName}: {ex.Message}");
                _lastLoggedError = ex.Message;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        await StopBlinkAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}

/// <summary>driver_type = none. Tray icon only; useful before the hardware arrives.</summary>
public sealed class NullDriver : BusyLightDriver
{
    public NullDriver(ILog log) : base(log) { }
    public override string DriverType => "none";
    public override string DisplayName => "No light (tray icon only)";
    protected override bool HasNativeBlink(LightCommand command) => true;
    protected override Task WriteAsync(LightCommand command, CancellationToken ct) => Task.CompletedTask;
}
