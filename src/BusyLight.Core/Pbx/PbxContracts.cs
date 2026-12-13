using System.Net;

namespace BusyLight.Core.Pbx;

public enum CallActivity { None, Ringing, OnCall }

/// <summary>What the engine needs from the PBX. Implemented by ThreeCxClient; faked in tests.</summary>
public interface IPbxMonitor
{
    /// <summary>Current 3CX status profile name of the extension, e.g. "Available", "Away", "Out of office".</summary>
    Task<string?> GetProfileNameAsync(CancellationToken ct);

    Task<CallActivity> GetCallActivityAsync(CancellationToken ct);

    /// <summary>Forget cached tokens and any fallback decisions (used by Reconnect Now and after sleep/wake).</summary>
    void Reset();
}

public sealed class PbxApiException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public PbxApiException(string message, HttpStatusCode? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
