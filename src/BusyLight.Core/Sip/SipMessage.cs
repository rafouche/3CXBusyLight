using System.Text;

namespace BusyLight.Core.Sip;

/// <summary>One SIP request or response. Only what a SUBSCRIBE/NOTIFY client needs.</summary>
public sealed class SipMessage
{
    public string StartLine { get; }
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }
    public string Body { get; }

    public SipMessage(string startLine, IReadOnlyList<KeyValuePair<string, string>> headers, string body)
    {
        StartLine = startLine;
        Headers = headers;
        Body = body;
    }

    public bool IsResponse => StartLine.StartsWith("SIP/2.0 ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Response status code, or 0 for a request.</summary>
    public int StatusCode =>
        IsResponse && StartLine.Length >= 11 && int.TryParse(StartLine.AsSpan(8, 3), out var code) ? code : 0;

    public string Reason => IsResponse && StartLine.Length > 12 ? StartLine[12..] : "";

    /// <summary>Request method (NOTIFY, OPTIONS...), or "" for a response.</summary>
    public string Method => IsResponse ? "" : StartLine.Split(' ', 2)[0].ToUpperInvariant();

    public string? Header(string name) =>
        Headers.Where(h => Matches(h.Key, name)).Select(h => h.Value).FirstOrDefault();

    public IEnumerable<string> AllHeaders(string name) =>
        Headers.Where(h => Matches(h.Key, name)).Select(h => h.Value);

    // RFC 3261 compact header forms.
    private static readonly Dictionary<string, string> Compact = new(StringComparer.OrdinalIgnoreCase)
    {
        ["i"] = "Call-ID", ["f"] = "From", ["t"] = "To", ["v"] = "Via", ["m"] = "Contact",
        ["l"] = "Content-Length", ["c"] = "Content-Type", ["o"] = "Event",
    };

    private static bool Matches(string actual, string wanted) =>
        actual.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
        (Compact.TryGetValue(actual, out var full) && full.Equals(wanted, StringComparison.OrdinalIgnoreCase));

    /// <summary>Value of a ;name=value parameter inside a header value, e.g. "rport" in a Via.</summary>
    public static string? Parameter(string? headerValue, string name)
    {
        if (headerValue == null) return null;
        foreach (var part in headerValue.Split(';').Skip(1))
        {
            var pair = part.Split('=', 2);
            if (pair[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return pair.Length > 1 ? pair[1].Trim().Trim('"') : "";
        }
        return null;
    }

    public static byte[] Build(string startLine, IEnumerable<KeyValuePair<string, string>> headers, string body = "")
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var text = new StringBuilder().Append(startLine).Append("\r\n");
        foreach (var (name, value) in headers) text.Append(name).Append(": ").Append(value).Append("\r\n");
        text.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n\r\n");
        return Encoding.UTF8.GetBytes(text.ToString()).Concat(bodyBytes).ToArray();
    }
}

/// <summary>Reads SIP messages from a stream transport (TCP/TLS), framed by Content-Length.</summary>
public sealed class SipStreamReader
{
    private const int MaxMessageBytes = 256 * 1024;
    private readonly Stream _stream;
    private readonly byte[] _chunk = new byte[8192];
    private readonly List<byte> _buffer = new();

    public SipStreamReader(Stream stream) => _stream = stream;

    /// <summary>Next complete message, or null when the other side closed the connection.</summary>
    public async Task<SipMessage?> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            // Bare CRLFs between messages are keep-alive pings/pongs (RFC 5626).
            while (_buffer.Count > 0 && (_buffer[0] == '\r' || _buffer[0] == '\n')) _buffer.RemoveAt(0);

            var headerEnd = IndexOfHeaderEnd();
            if (headerEnd >= 0)
            {
                var head = Encoding.UTF8.GetString(_buffer.GetRange(0, headerEnd).ToArray());
                var (startLine, headers) = ParseHead(head);
                var lengthText = new SipMessage(startLine, headers, "").Header("Content-Length");
                var length = int.TryParse(lengthText, out var parsed) ? parsed : 0;
                if (length < 0 || length > MaxMessageBytes) throw new InvalidDataException("SIP message too large.");

                var total = headerEnd + 4 + length;
                if (_buffer.Count >= total)
                {
                    var body = Encoding.UTF8.GetString(_buffer.GetRange(headerEnd + 4, length).ToArray());
                    _buffer.RemoveRange(0, total);
                    return new SipMessage(startLine, headers, body);
                }
            }
            if (_buffer.Count > MaxMessageBytes) throw new InvalidDataException("SIP message too large.");

            var read = await _stream.ReadAsync(_chunk, ct).ConfigureAwait(false);
            if (read == 0) return null;
            _buffer.AddRange(_chunk.AsSpan(0, read).ToArray());
        }
    }

    private int IndexOfHeaderEnd()
    {
        for (var i = 0; i + 3 < _buffer.Count; i++)
        {
            if (_buffer[i] == '\r' && _buffer[i + 1] == '\n' && _buffer[i + 2] == '\r' && _buffer[i + 3] == '\n') return i;
        }
        return -1;
    }

    private static (string StartLine, List<KeyValuePair<string, string>> Headers) ParseHead(string head)
    {
        var lines = head.Split("\r\n");
        var headers = new List<KeyValuePair<string, string>>();
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && headers.Count > 0)
            {
                // Folded continuation of the previous header.
                var last = headers[^1];
                headers[^1] = new(last.Key, last.Value + " " + line.Trim());
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return (lines[0], headers);
    }
}

internal static class TaskExtensions
{
    /// <summary>Marks a task as intentionally not awaited.</summary>
    public static void Forget(this Task task) { }
}
