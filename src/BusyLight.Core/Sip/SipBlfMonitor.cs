using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;

namespace BusyLight.Core.Sip;

public sealed record SipOptions(
    string Server,
    int Port,
    bool UseTls,
    /// <summary>Extension whose calls are watched.</summary>
    string Extension,
    /// <summary>Extension the credentials belong to (normally the same one).</summary>
    string FromExtension,
    string AuthId,
    string Password,
    int ExpiresSec = 300);

/// <summary>
/// SIP mode: no API, no relay. Opens one TCP/TLS connection to the PBX and SUBSCRIBEs to the
/// extension's dialog events (BLF), exactly like a desk phone's busy-lamp key. The PBX then pushes a
/// NOTIFY whenever a call on that extension starts ringing, is answered, or ends, on any device.
///
/// It deliberately never REGISTERs: the light must not become another phone that rings, and it can
/// neither place nor receive calls. BLF carries call state only, so there is no DND/Away in this mode.
/// </summary>
public sealed class SipBlfMonitor : IPbxMonitor, IAsyncDisposable
{
    private static readonly TimeSpan FirstStateTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(25);
    // 3CX blacklists an IP address after repeated failed logins, so a rejected password is retried rarely.
    private static readonly TimeSpan CredentialRetryDelay = TimeSpan.FromMinutes(5);
    private const string UserAgent = "3CXBusyLight/1.0";

    private readonly SipOptions _options;
    private readonly ILog _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private TaskCompletionSource _changed = NewSignal();
    private CancellationTokenSource? _sessionCts;
    private Task? _loop;
    private CallActivity? _activity;
    private string? _error;
    private long _version;
    private long _returnedVersion = -1;

    public SipBlfMonitor(SipOptions options, ILog log)
    {
        _options = options;
        _log = log;
    }

    public bool IsPush => true;

    /// <summary>Drops the connection and subscribes again (Reconnect Now, wake from sleep).</summary>
    public void Reset()
    {
        lock (_gate) _sessionCts?.Cancel();
    }

    public async Task<PbxSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        lock (_gate) _loop ??= Task.Run(() => RunAsync(_cts.Token));

        // Starting up: give the PBX a moment to accept the subscription and send the first state.
        var deadline = DateTime.UtcNow + FirstStateTimeout;
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (_activity != null || _error != null) break;
                signal = _changed.Task;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new PbxApiException("The phone system did not confirm the BLF subscription in time.");
            await Task.WhenAny(signal, Task.Delay(remaining, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        // Nothing new since the last answer: wait for the next NOTIFY (this is what makes it push).
        Task? wait = null;
        lock (_gate)
        {
            if (_activity != null && _version == _returnedVersion) wait = _changed.Task;
        }
        if (wait != null)
        {
            await Task.WhenAny(wait, Task.Delay(LongPoll, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        lock (_gate)
        {
            if (_activity == null) throw new PbxApiException(_error ?? "Not connected to the phone system.");
            _returnedVersion = _version;
            return new PbxSnapshot(_activity.Value, null, null);
        }
    }

    // ---------------------------------------------------------------- state shared with GetSnapshotAsync

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Publish(CallActivity? activity, string? error)
    {
        lock (_gate)
        {
            if (_activity == activity && _error == error) return;
            _activity = activity;
            _error = error;
            _version++;
            var signal = _changed;
            _changed = NewSignal();
            signal.TrySetResult();
        }
    }

    // ---------------------------------------------------------------- connection loop

    private sealed class SipRefusedException : Exception
    {
        public bool BadCredentials { get; }
        public SipRefusedException(string message, bool badCredentials = false) : base(message) => BadCredentials = badCredentials;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_gate) _sessionCts = session;
            try
            {
                await SessionAsync(session.Token).ConfigureAwait(false);
                Publish(null, "The phone system closed the connection.");
                delay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                Publish(null, "Reconnecting to the phone system...");
                delay = TimeSpan.FromMilliseconds(300);
            }
            catch (SipRefusedException ex)
            {
                Publish(null, ex.Message);
                _log.Warn("SIP: " + ex.Message);
                delay = ex.BadCredentials ? CredentialRetryDelay : TimeSpan.FromSeconds(60);
            }
            catch (Exception ex)
            {
                Publish(null, "Cannot reach the phone system: " + ex.Message);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
            }
            finally
            {
                lock (_gate) _sessionCts = null;
                session.Dispose();
            }

            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One subscription attempt (a SIP dialog) on the current connection.</summary>
    private sealed class Subscription
    {
        public string CallId = Guid.NewGuid().ToString("N");
        public string FromTag = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        public int CSeq;
        public bool SentCredentials;
        public bool Accepted;
    }

    private async Task SessionAsync(CancellationToken ct)
    {
        using var tcp = new TcpClient { NoDelay = true };
        using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await tcp.ConnectAsync(_options.Server, _options.Port, connectTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no answer from {_options.Server}:{_options.Port}.");
            }
        }

        Stream stream = tcp.GetStream();
        if (_options.UseTls)
        {
            var tls = new SslStream(stream, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = _options.Server }, ct).ConfigureAwait(false);
            stream = tls;
        }
        await using var streamScope = stream.ConfigureAwait(false);

        var local = (IPEndPoint)tcp.Client.LocalEndPoint!;
        // Where the PBX should send NOTIFYs. Starts as our local address; replaced with the public
        // address the PBX saw (Via received/rport) so it also works from behind NAT.
        var contactHost = FormatHost(local.Address);
        var contactPort = local.Port;
        var viaHost = contactHost + ":" + local.Port;
        var transport = _options.UseTls ? "TLS" : "TCP";
        var targetUri = $"sip:{_options.Extension}@{_options.Server}";
        var dialogs = new DialogInfoTracker();
        var reader = new SipStreamReader(stream);

        Subscription current = new();
        var resubscribeAt = DateTime.MaxValue;
        var assumeIdleAt = DateTime.MaxValue;
        var lastSent = DateTime.UtcNow;

        async Task SendAsync(byte[] bytes)
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            lastSent = DateTime.UtcNow;
        }

        Task SendSubscribeAsync(Subscription sub, string? authorizationName = null, string? authorizationValue = null)
        {
            var headers = new List<KeyValuePair<string, string>>
            {
                new("Via", $"SIP/2.0/{transport} {viaHost};branch=z9hG4bK{Guid.NewGuid():N};rport"),
                new("Max-Forwards", "70"),
                new("From", $"<sip:{_options.FromExtension}@{_options.Server}>;tag={sub.FromTag}"),
                new("To", $"<{targetUri}>"),
                new("Call-ID", sub.CallId),
                new("CSeq", $"{++sub.CSeq} SUBSCRIBE"),
                new("Contact", $"<sip:{_options.FromExtension}@{contactHost}:{contactPort};transport={transport.ToLowerInvariant()}>"),
                new("Event", "dialog"),
                new("Accept", "application/dialog-info+xml"),
                new("Expires", _options.ExpiresSec.ToString()),
                new("User-Agent", UserAgent),
            };
            if (authorizationName != null) headers.Add(new(authorizationName, authorizationValue!));
            return SendAsync(SipMessage.Build($"SUBSCRIBE {targetUri} SIP/2.0", headers));
        }

        Task ReplyAsync(SipMessage request, int code, string reason)
        {
            var headers = new List<KeyValuePair<string, string>>();
            foreach (var via in request.AllHeaders("Via")) headers.Add(new("Via", via));
            foreach (var name in new[] { "From", "To", "Call-ID", "CSeq" })
            {
                if (request.Header(name) is { } value) headers.Add(new(name, value));
            }
            headers.Add(new("User-Agent", UserAgent));
            return SendAsync(SipMessage.Build($"SIP/2.0 {code} {reason}", headers));
        }

        await SendSubscribeAsync(current).ConfigureAwait(false);
        var pendingRead = reader.ReadAsync(ct);
        try
        {
            await PumpAsync().ConfigureAwait(false);
        }
        finally
        {
            // The read still in flight fails when the connection is torn down; observe it quietly.
            pendingRead.ContinueWith(static t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted).Forget();
        }
        return;

        async Task PumpAsync()
        {
        while (true)
        {
            var finished = await Task.WhenAny(pendingRead, Task.Delay(1000, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;

            if (finished != pendingRead)
            {
                if (now >= resubscribeAt)
                {
                    // Renew by starting a fresh subscription on the same connection. The PBX answers with
                    // a full-state NOTIFY, which also re-syncs us; the old one is ended when it next speaks.
                    resubscribeAt = DateTime.MaxValue;
                    current = new Subscription();
                    await SendSubscribeAsync(current).ConfigureAwait(false);
                }
                else if (now >= assumeIdleAt)
                {
                    // Subscription accepted but no state sent: the extension has no calls.
                    assumeIdleAt = DateTime.MaxValue;
                    Publish(dialogs.Current, null);
                }
                else if (now - lastSent >= KeepAliveInterval)
                {
                    await SendAsync("\r\n\r\n"u8.ToArray()).ConfigureAwait(false); // keeps NAT/firewall state open
                }
                continue;
            }

            var message = await pendingRead.ConfigureAwait(false);
            if (message == null) return; // closed by the PBX
            pendingRead = reader.ReadAsync(ct);
            var callId = message.Header("Call-ID");

            if (!message.IsResponse)
            {
                if (message.Method == "NOTIFY")
                {
                    if (callId != current.CallId)
                    {
                        // A subscription we have replaced: tell the PBX to drop it.
                        await ReplyAsync(message, 481, "Subscription Does Not Exist").ConfigureAwait(false);
                        continue;
                    }
                    await ReplyAsync(message, 200, "OK").ConfigureAwait(false);
                    assumeIdleAt = DateTime.MaxValue;
                    Publish(dialogs.Apply(message.Body), null);

                    var subscriptionState = message.Header("Subscription-State") ?? "";
                    if (subscriptionState.StartsWith("terminated", StringComparison.OrdinalIgnoreCase))
                    {
                        _log.Info("SIP: the PBX ended the BLF subscription; subscribing again.");
                        resubscribeAt = now.AddSeconds(2);
                    }
                }
                else if (message.Method == "OPTIONS")
                {
                    await ReplyAsync(message, 200, "OK").ConfigureAwait(false);
                }
                else if (message.Method != "ACK")
                {
                    await ReplyAsync(message, 405, "Method Not Allowed").ConfigureAwait(false);
                }
                continue;
            }

            if (callId != current.CallId || !(message.Header("CSeq") ?? "").EndsWith("SUBSCRIBE", StringComparison.OrdinalIgnoreCase))
                continue;
            var status = message.StatusCode;
            if (status < 200) continue;

            if (status is 401 or 407)
            {
                if (current.SentCredentials)
                    throw new SipRefusedException("The phone system rejected the SIP authentication ID or password.", badCredentials: true);

                // Learn our public address as the PBX sees it, for the Contact header.
                var via = message.Header("Via");
                if (SipMessage.Parameter(via, "received") is { Length: > 0 } received) contactHost = received.Contains(':') ? $"[{received}]" : received;
                if (int.TryParse(SipMessage.Parameter(via, "rport"), out var rport) && rport > 0) contactPort = rport;

                var challengeHeader = message.Header(status == 401 ? "WWW-Authenticate" : "Proxy-Authenticate")
                    ?? throw new SipRefusedException($"The phone system asked for a login without a challenge (SIP {status}).");
                var authorization = SipDigest.BuildAuthorization(SipDigest.ParseChallenge(challengeHeader), "SUBSCRIBE", targetUri,
                    _options.AuthId, _options.Password, Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
                current.SentCredentials = true;
                await SendSubscribeAsync(current, status == 401 ? "Authorization" : "Proxy-Authorization", authorization).ConfigureAwait(false);
            }
            else if (status is >= 200 and < 300)
            {
                if (current.Accepted) continue;
                current.Accepted = true;
                var expires = int.TryParse(message.Header("Expires"), out var granted) && granted > 0 ? granted : _options.ExpiresSec;
                resubscribeAt = now.AddSeconds(Math.Max(20, expires * 0.8));
                assumeIdleAt = now.AddSeconds(4);
                _log.Info($"SIP: BLF subscription to extension {_options.Extension} accepted ({expires} s).");
            }
            else
            {
                throw new SipRefusedException(status switch
                {
                    403 => $"The phone system refused the BLF subscription to extension {_options.Extension} (SIP 403 Forbidden).",
                    404 => $"Extension {_options.Extension} was not found on the phone system (SIP 404).",
                    489 => "The phone system does not offer BLF (dialog) subscriptions on this connection (SIP 489 Bad Event).",
                    _ => $"The phone system refused the BLF subscription (SIP {status} {message.Reason}).",
                });
            }
        }
        }
    }

    private static string FormatHost(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        Task? loop;
        lock (_gate) loop = _loop;
        if (loop != null)
        {
            try { await loop.ConfigureAwait(false); } catch { /* stopping */ }
        }
        _cts.Dispose();
    }
}
