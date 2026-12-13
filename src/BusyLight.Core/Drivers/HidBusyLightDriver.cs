using BusyLight.Core.Logging;
using HidSharp;

namespace BusyLight.Core.Drivers;

/// <summary>One open USB HID device. Abstracted so drivers can be tested without hardware.</summary>
public interface IHidPort : IDisposable
{
    string Description { get; }
    int OutputReportLength { get; }
    int FeatureReportLength { get; }
    void Write(byte[] report);
    void SetFeature(byte[] report);
}

public readonly record struct UsbId(int VendorId, int ProductId);

/// <summary>
/// Shared plumbing for USB HID lights: find the device by VID/PID, open it, write a report, and
/// transparently reopen after an unplug/replug or sleep. No vendor software is needed or used.
/// </summary>
public abstract class HidBusyLightDriver : BusyLightDriver
{
    private readonly Func<IReadOnlyList<UsbId>, bool, IHidPort?> _open;
    private IHidPort? _port;

    protected HidBusyLightDriver(ILog log, Func<IReadOnlyList<UsbId>, bool, IHidPort?>? open = null) : base(log)
    {
        _open = open ?? HidSharpPort.OpenFirst;
    }

    /// <summary>USB IDs this driver recognises.</summary>
    public abstract IReadOnlyList<UsbId> UsbIds { get; }

    /// <summary>True = HID feature report (SetFeature); false = normal output report (Write).</summary>
    protected virtual bool UseFeatureReport => false;

    /// <summary>The complete report for a command. Byte 0 is the HID report ID.</summary>
    protected abstract byte[] BuildReport(LightCommand command);

    protected override Task WriteAsync(LightCommand command, CancellationToken ct)
    {
        Send(BuildReport(command));
        return Task.CompletedTask;
    }

    protected void Send(byte[] report)
    {
        try
        {
            SendOnce(report);
        }
        catch (Exception first) when (_port != null || first is not DeviceNotFoundException)
        {
            // Stale handle after unplug/sleep: drop it and try once more on a fresh handle.
            ClosePort();
            SendOnce(report);
        }
    }

    private void SendOnce(byte[] report)
    {
        _port ??= _open(UsbIds, UseFeatureReport)
            ?? throw new DeviceNotFoundException($"{DisplayName} not found on USB. Check the cable or choose a different light in Settings.");

        var required = UseFeatureReport ? _port.FeatureReportLength : _port.OutputReportLength;
        var buffer = report;
        if (required > report.Length)
        {
            // Windows requires the buffer to match the device's declared report size exactly.
            buffer = new byte[required];
            Array.Copy(report, buffer, report.Length);
        }

        if (UseFeatureReport) _port.SetFeature(buffer);
        else _port.Write(buffer);
    }

    private void ClosePort()
    {
        try { _port?.Dispose(); } catch { /* device already gone */ }
        _port = null;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        ClosePort();
    }
}

public sealed class DeviceNotFoundException : Exception
{
    public DeviceNotFoundException(string message) : base(message) { }
}

/// <summary>HidSharp-backed port (pure managed code; no native DLL or vendor driver to install).</summary>
internal sealed class HidSharpPort : IHidPort
{
    private readonly HidStream _stream;

    private HidSharpPort(HidDevice device, HidStream stream)
    {
        _stream = stream;
        _stream.WriteTimeout = 2000;
        OutputReportLength = device.GetMaxOutputReportLength();
        FeatureReportLength = device.GetMaxFeatureReportLength();
        Description = SafeName(device);
    }

    public string Description { get; }
    public int OutputReportLength { get; }
    public int FeatureReportLength { get; }

    public void Write(byte[] report) => _stream.Write(report);
    public void SetFeature(byte[] report) => _stream.SetFeature(report);
    public void Dispose() => _stream.Dispose();

    public static IHidPort? OpenFirst(IReadOnlyList<UsbId> ids, bool feature)
    {
        foreach (var id in ids)
        {
            foreach (var device in DeviceList.Local.GetHidDevices(id.VendorId, id.ProductId))
            {
                try
                {
                    // Some lights expose several HID interfaces; take the one that accepts our report type.
                    var length = feature ? device.GetMaxFeatureReportLength() : device.GetMaxOutputReportLength();
                    if (length <= 0) continue;
                    if (device.TryOpen(out var stream)) return new HidSharpPort(device, stream);
                }
                catch
                {
                    // Interface in use or inaccessible; try the next one.
                }
            }
        }
        return null;
    }

    /// <summary>All connected HID devices, for the "Detect" button and for troubleshooting logs.</summary>
    public static IReadOnlyList<string> Describe(IReadOnlyList<UsbId> ids)
    {
        var found = new List<string>();
        foreach (var id in ids)
        {
            foreach (var device in DeviceList.Local.GetHidDevices(id.VendorId, id.ProductId))
                found.Add($"{SafeName(device)} ({id.VendorId:X4}:{id.ProductId:X4})");
        }
        return found.Distinct().ToList();
    }

    private static string SafeName(HidDevice device)
    {
        try { return device.GetProductName() ?? "USB HID device"; }
        catch { return "USB HID device"; }
    }
}
