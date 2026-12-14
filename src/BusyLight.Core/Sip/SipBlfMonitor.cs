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
    int ExpiresSec = 300,
    /// <summary>auto = register only if the PBX refuses a subscribe-only client; never; always.</summary>
    string RegisterMode = "auto",
    /// <summary>
    /// Outbound proxy (a 3CX SBC on the LAN): connect here instead of to Server. SIP addresses still
    /// use Server, so the SBC knows which PBX the request is for. Null = connect straight to Server.
    /// </summary>
    string? ProxyHost = null,
    int ProxyPort = 0,
    /// <summary>Use UDP instead of TCP (UseTls must be false). What a 3CX SBC expects from local phones.</summary>
    bool UseUdp = false);

/// <summary>One SIP connection: TCP/TLS stream or a connected UDP socket.</summary>
internal interface ISipTransport : IAsyncDisposable
{
    string Name { get; }           // TCP, TLS or UDP, as written in Via
    bool Reliable { get; }         // false = requests must be retransmitted until answered
    IPEndPoint Local { get; }
    Task SendAsync(byte[] bytes, CancellationToken ct);
    /// <summary>Next SIP message; null when the far end closed the connection.</summary>
    Task<SipMessage?> ReadAsync(CancellationToken ct);
}

internal sealed class StreamSipTransport : ISipTransport
{
    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly SipStreamReader _reader;

    private StreamSipTransport(TcpClient tcp, Stream stream, bool tls)
    {
        _tcp = tcp;
        _stream = stream;
        _reader = new SipStreamReader(stream);
        Name = tls ? "TLS" : "TCP";
        Local = (IPEndPoint)tcp.Client.LocalEndPoint!;
    }

    public string Name { get; }
    public bool Reliable => true;
    public IPEndPoint Local { get; }

    public static async Task<StreamSipTransport> ConnectAsync(string host, int port, bool tls, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
            Stream stream = tcp.GetStream();
            if (tls)
            {
                var secure = new SslStream(stream, leaveInnerStreamOpen: false);
                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct).ConfigureAwait(false);
                stream = secure;
            }
            return new StreamSipTransport(tcp, stream, tls);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async Task SendAsync(byte[] bytes, CancellationToken ct)
    {
        await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public Task<SipMessage?> ReadAsync(CancellationToken ct) => _reader.ReadAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }
}

internal sealed class UdpSipTransport : ISipTransport
{
    private readonly Socket _socket;
    private readonly byte[] _buffer = new byte[65535];

    private UdpSipTransport(Socket socket)
    {
        _socket = socket;
        Local = (IPEndPoint)socket.LocalEndPoint!;
    }

    public string Name => "UDP";
    public bool Reliable => false;
    public IPEndPoint Local { get; }

    public static async Task<UdpSipTransport> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault()
            ?? throw new SocketException((int)SocketError.HostNotFound);
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // "Connecting" a UDP socket only fixes the far end, which also tells us our own LAN address.
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return new UdpSipTransport(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task SendAsync(byte[] bytes, CancellationToken ct) =>
        await _socket.SendAsync(bytes, SocketFlags.None, ct).ConfigureAwait(false);

    public async Task<SipMessage?> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            var length = await _socket.ReceiveAsync(_buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
            // One datagram holds one message. Keep-alive datagrams (blank lines) parse to nothing: skip them.
            using var datagram = new MemoryStream(_buffer, 0, length, writable: false);
            var message = await new SipStreamReader(datagram).ReadAsync(ct).ConfigureAwait(false);
            if (message != null) return message;
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// SIP mode: no API, no relay. Opens one TCP/TLS connection to the PBX and SUBSCRIBEs to the
/// extension's dialog events (BLF), exactly like a desk phone's busy-lamp key. The PBX then pushes a
/// NOTIFY whenever a call on that extension starts ringing, is answered, or ends, on any device.
///
/// By default it does not REGISTER: the light should not be another phone on the extension. If the PBX
/// refuses a subscription from an unregistered client (RegisterMode auto), it reconnects, registers
/// first, and declines any call the PBX offers it (480), so it still never rings or answers.
/// BLF carries call state only, so there is no DND/Away in this mode.
/// </summary>
public sealed class SipBlfMonitor : IPbxMonitor, IConnectionDetails, IAsyncDisposable
{
    // Facts for the Connection Status window. Written by the session loop, read from the UI thread.
    private sealed record LinkFacts(string? Local, DateTime? ConnectedUtc, DateTime? SubscribedUtc, DateTime? RenewUtc,
        DateTime? LastMessageUtc, int Updates, int Sessions);
    private volatile LinkFacts _facts = new(null, null, null, null, null, 0, 0);

    public IReadOnlyList<KeyValuePair<string, string>> DescribeConnection()
    {
        var f = _facts;
        string? error;
        lock (_gate) error = _error;
        static string Ago(DateTime? utc) => utc == null ? "never" : $"{utc.Value.ToLocalTime():HH:mm:ss} ({Age(DateTime.UtcNow - utc.Value)} ago)";
        static string Age(TimeSpan t) => t.TotalSeconds < 90 ? $"{Math.Max(0, (int)t.TotalSeconds)} s" : t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes} min" : $"{t.TotalHours:0.0} h";
        var viaSbc = !string.IsNullOrWhiteSpace(_options.ProxyHost);
        var transport = _options.UseUdp ? "UDP" : _options.UseTls ? "TLS" : "TCP";
        var lines = new List<KeyValuePair<string, string>>
        {
            new("Phone system", $"{_options.Server}" + (viaSbc ? "" : $":{_options.Port}")),
            new("Route", viaSbc ? $"through SBC {_options.ProxyHost}:{(_options.ProxyPort > 0 ? _options.ProxyPort : _options.Port)} ({transport})" : $"direct ({transport})"),
            new("Link", f.ConnectedUtc == null ? "not connected" : $"connected since {Ago(f.ConnectedUtc)}, from {f.Local}"),
            new("Busy-lamp subscription", f.SubscribedUtc == null ? "not active" : $"active, accepted {Ago(f.SubscribedUtc)}"),
            new("Next renewal", f.RenewUtc == null ? "-" : f.RenewUtc <= DateTime.UtcNow ? "now" : $"in {Age(f.RenewUtc.Value - DateTime.UtcNow)}"),
            new("Registration", Registered ? "registered (the PBX required it); incoming calls are declined" : "not registered (subscribe only)"),
            new("Last message from phone system", Ago(f.LastMessageUtc)),
            new("Call updates received", f.Updates.ToString()),
            new("Connections made", f.Sessions.ToString()),
        };
        if (error != null) lines.Add(new("SIP problem", error));
        return lines;
    }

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
    private bool _registerFallback; // learned: this PBX wants a registration before it accepts SUBSCRIBE

    /// <summary>True once the monitor has had to register to get its subscription accepted.</summary>
    public bool Registered { get; private set; }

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

    private sealed class RetryWithRegistrationException : Exception { }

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
            catch (RetryWithRegistrationException)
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
        var connectHost = string.IsNullOrWhiteSpace(_options.ProxyHost) ? _options.Server : _options.ProxyHost!;
        var connectPort = string.IsNullOrWhiteSpace(_options.ProxyHost) || _options.ProxyPort <= 0 ? _options.Port : _options.ProxyPort;
        ISipTransport link;
        using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                link = _options.UseUdp
                    ? await UdpSipTransport.ConnectAsync(connectHost, connectPort, connectTimeout.Token).ConfigureAwait(false)
                    : await StreamSipTransport.ConnectAsync(connectHost, connectPort, _options.UseTls, connectTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no answer from {connectHost}:{connectPort}.");
            }
        }
        await using var linkScope = link.ConfigureAwait(false);
        _facts = new LinkFacts($"{FormatHost(link.Local.Address)}:{link.Local.Port}", DateTime.UtcNow, null, null, null, _facts.Updates, _facts.Sessions + 1);
        using var factsScope = new Finally(() => _facts = _facts with { Local = null, ConnectedUtc = null, SubscribedUtc = null, RenewUtc = null });

        var local = link.Local;
        // Where the PBX should send NOTIFYs. Starts as our local address; replaced with the public
        // address the PBX saw (Via received/rport) so it also works from behind NAT.
        var contactHost = FormatHost(local.Address);
        var contactPort = local.Port;
        var viaHost = contactHost + ":" + local.Port;
        var transport = link.Name;
        var targetUri = $"sip:{_options.Extension}@{_options.Server}";
        var dialogs = new DialogInfoTracker();
        // Requests waiting for a final answer. Over UDP they are re-sent (0.5 s, 1 s, 2 s, 4 s, ...) because
        // datagrams can be lost; on any transport the session is abandoned if no answer comes at all.
        var awaiting = new Dictionary<string, (byte[] Bytes, DateTime ResendAt, double IntervalSec, DateTime GiveUpAt)>();

        Subscription current = new();
        var register = _options.RegisterMode == "always" || (_registerFallback && _options.RegisterMode != "never");
        Subscription registration = new();
        var registerUri = $"sip:{_options.Server}";
        var subscribeSent = false;
        var reregisterAt = DateTime.MaxValue;
        var resubscribeAt = DateTime.MaxValue;
        var assumeIdleAt = DateTime.MaxValue;
        var lastSent = DateTime.UtcNow;

        async Task SendAsync(byte[] bytes)
        {
            await link.SendAsync(bytes, ct).ConfigureAwait(false);
            lastSent = DateTime.UtcNow;
        }

        Task SendRequestAsync(Subscription dialog, string method, byte[] bytes)
        {
            var sentAt = DateTime.UtcNow;
            awaiting[$"{dialog.CallId}|{dialog.CSeq} {method}"] = (bytes, sentAt.AddSeconds(0.5), 0.5, sentAt.AddSeconds(32));
            return SendAsync(bytes);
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
            return SendRequestAsync(sub, "SUBSCRIBE", SipMessage.Build($"SUBSCRIBE {targetUri} SIP/2.0", headers));
        }

        Task SendRegisterAsync(string? authorizationName = null, string? authorizationValue = null)
        {
            var identity = $"<sip:{_options.FromExtension}@{_options.Server}>";
            var headers = new List<KeyValuePair<string, string>>
            {
                new("Via", $"SIP/2.0/{transport} {viaHost};branch=z9hG4bK{Guid.NewGuid():N};rport"),
                new("Max-Forwards", "70"),
                new("From", $"{identity};tag={registration.FromTag}"),
                new("To", identity),
                new("Call-ID", registration.CallId),
                new("CSeq", $"{++registration.CSeq} REGISTER"),
                new("Contact", $"<sip:{_options.FromExtension}@{contactHost}:{contactPort};transport={transport.ToLowerInvariant()}>"),
                new("Expires", _options.ExpiresSec.ToString()),
                new("Allow", "NOTIFY, OPTIONS"),
                new("User-Agent", UserAgent),
            };
            if (authorizationName != null) headers.Add(new(authorizationName, authorizationValue!));
            return SendRequestAsync(registration, "REGISTER", SipMessage.Build($"REGISTER {registerUri} SIP/2.0", headers));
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

        if (register)
        {
            await SendRegisterAsync().ConfigureAwait(false);
        }
        else
        {
            subscribeSent = true;
            await SendSubscribeAsync(current).ConfigureAwait(false);
        }
        var pendingRead = link.ReadAsync(ct);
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
            var finished = await Task.WhenAny(pendingRead, Task.Delay(250, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;

            if (finished != pendingRead)
            {
                foreach (var (key, request) in awaiting.ToArray())
                {
                    if (now >= request.GiveUpAt) throw new TimeoutException($"no reply from {connectHost}:{connectPort}.");
                    if (link.Reliable || now < request.ResendAt) continue;
                    var interval = Math.Min(request.IntervalSec * 2, 4);
                    awaiting[key] = (request.Bytes, now.AddSeconds(interval), interval, request.GiveUpAt);
                    await SendAsync(request.Bytes).ConfigureAwait(false);
                }

                if (now >= reregisterAt)
                {
                    reregisterAt = DateTime.MaxValue;
                    registration.SentCredentials = false;
                    await SendRegisterAsync().ConfigureAwait(false);
                }
                else if (now >= resubscribeAt)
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
            pendingRead = link.ReadAsync(ct);
            _facts = _facts with { LastMessageUtc = now };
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
                    _facts = _facts with { Updates = _facts.Updates + 1 };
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
                else if (message.Method == "INVITE")
                {
                    // Only possible when registered: the PBX offers us the call like any other phone.
                    // Decline it; the user's real devices keep ringing.
                    await ReplyAsync(message, 480, "Temporarily Unavailable").ConfigureAwait(false);
                }
                else if (message.Method is "CANCEL" or "BYE")
                {
                    await ReplyAsync(message, 200, "OK").ConfigureAwait(false);
                }
                else if (message.Method != "ACK")
                {
                    await ReplyAsync(message, 405, "Method Not Allowed").ConfigureAwait(false);
                }
                continue;
            }

            var status = message.StatusCode;
            if (status < 200) continue;
            var cseq = message.Header("CSeq") ?? "";
            awaiting.Remove($"{callId}|{cseq.Trim()}");

            if (callId == registration.CallId && cseq.EndsWith("REGISTER", StringComparison.OrdinalIgnoreCase))
            {
                if (status is 401 or 407)
                {
                    if (registration.SentCredentials)
                        throw new SipRefusedException("The phone system rejected the SIP authentication ID or password.", badCredentials: true);
                    LearnPublicAddress(message);
                    var challenge = message.Header(status == 401 ? "WWW-Authenticate" : "Proxy-Authenticate")
                        ?? throw new SipRefusedException($"The phone system asked for a login without a challenge (SIP {status}).");
                    var value = SipDigest.BuildAuthorization(SipDigest.ParseChallenge(challenge), "REGISTER", registerUri,
                        _options.AuthId, _options.Password, Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
                    registration.SentCredentials = true;
                    await SendRegisterAsync(status == 401 ? "Authorization" : "Proxy-Authorization", value).ConfigureAwait(false);
                }
                else if (status is >= 200 and < 300)
                {
                    var granted = int.TryParse(message.Header("Expires"), out var e) && e > 0 ? e
                        : int.TryParse(SipMessage.Parameter(message.Header("Contact"), "expires"), out var c) && c > 0 ? c
                        : _options.ExpiresSec;
                    reregisterAt = now.AddSeconds(Math.Max(20, granted * 0.8));
                    if (!Registered) _log.Info($"SIP: registered as extension {_options.FromExtension} ({granted} s). Incoming calls are declined.");
                    Registered = true;
                    if (!subscribeSent)
                    {
                        subscribeSent = true;
                        await SendSubscribeAsync(current).ConfigureAwait(false);
                    }
                }
                else
                {
                    throw new SipRefusedException($"The phone system refused the registration (SIP {status} {message.Reason}).");
                }
                continue;
            }

            if (callId != current.CallId || !cseq.EndsWith("SUBSCRIBE", StringComparison.OrdinalIgnoreCase))
                continue;

            if (status is 401 or 407)
            {
                if (current.SentCredentials)
                    throw new SipRefusedException("The phone system rejected the SIP authentication ID or password.", badCredentials: true);

                LearnPublicAddress(message);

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
                _facts = _facts with { SubscribedUtc = _facts.SubscribedUtc ?? now, RenewUtc = resubscribeAt };
                _log.Info($"SIP: BLF subscription to extension {_options.Extension} accepted ({expires} s).");
            }
            else
            {
                // Some PBXs only accept subscriptions from a registered phone. 404 means a wrong
                // extension number, which registering would not fix.
                if (!register && _options.RegisterMode == "auto" && status != 404)
                {
                    _log.Warn($"SIP: subscribe-only was refused (SIP {status} {message.Reason}). Retrying with a registration first.");
                    _registerFallback = true;
                    throw new RetryWithRegistrationException();
                }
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

        // Learn our public address as the PBX sees it, for the Contact header (NAT).
        void LearnPublicAddress(SipMessage response)
        {
            var via = response.Header("Via");
            if (SipMessage.Parameter(via, "received") is { Length: > 0 } received) contactHost = received.Contains(':') ? $"[{received}]" : received;
            if (int.TryParse(SipMessage.Parameter(via, "rport"), out var rport) && rport > 0) contactPort = rport;
        }
    }

    private sealed class Finally(Action action) : IDisposable
    {
        public void Dispose() => action();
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
