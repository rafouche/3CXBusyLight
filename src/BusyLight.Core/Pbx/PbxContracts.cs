using System.Net;

namespace BusyLight.Core.Pbx;

public enum CallActivity { None, Ringing, OnCall }

/// <summary>One reading of an extension: live call activity plus its 3CX status profile name.</summary>
public sealed record PbxSnapshot(CallActivity Activity, string? ProfileName, string? DisplayName);

/// <summary>
/// What the engine needs to know about the extension. Two implementations:
/// RelayClient (asks the Altec busylight relay) and ThreeCxClient (talks to the PBX directly).
/// </summary>
public interface IPbxMonitor
{
    /// <summary>Current state. Throws when it cannot be determined.</summary>
    Task<PbxSnapshot> GetSnapshotAsync(CancellationToken ct);

    /// <summary>
    /// True when GetSnapshotAsync itself waits for the next change (long poll), so the engine should
    /// call it again straight away instead of sleeping for the poll interval.
    /// </summary>
    bool IsPush { get; }

    /// <summary>Forget cached tokens and any fallback decisions (used by Reconnect Now and after sleep/wake).</summary>
    void Reset();
}

/// <summary>Optional: extra name/value lines about the connection, for the Connection Status window.</summary>
public interface IConnectionDetails
{
    IReadOnlyList<KeyValuePair<string, string>> DescribeConnection();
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
