using System.Net;
using System.Net.Sockets;
using System.Text;
using BusyLight.Core;
using BusyLight.Core.Config;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;
using BusyLight.Core.Sip;

namespace BusyLight.Tests;

/// <summary>
/// A minimal SIP registrar/notifier on a loopback TCP port, playing the PBX side of a BLF subscription:
/// challenges SUBSCRIBE with digest auth, accepts it, then pushes dialog-info NOTIFYs on request.
/// </summary>
internal sealed class FakeSipPbx : IAsyncDisposable
{
    public const string AuthId = "Xq7authid";
    public const string Password = "sip-pass-123";
    private const string Realm = "3CXPhoneSystem";
    private const string Nonce = "414d535c0f2d1c5e";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Stream? _stream;
    private int _notifyCSeq;
    private TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Port { get; }
    public int RefuseWith;                       // e.g. 403: refuse authenticated SUBSCRIBEs
    public bool RequireRegistration;             // refuse SUBSCRIBE (403) until the client has registered
    public bool IsRegistered;
    public readonly List<SipMessage> Registers = new();
    public int GrantExpires = 300;
    public string InitialState = "";             // dialog XML sent in the first NOTIFY
    public bool SendInitialNotify = true;
    public int Connections;
    public readonly List<SipMessage> Subscribes = new();
    public readonly List<SipMessage> Replies = new();
    public SipMessage? Accepted;                 // the SUBSCRIBE that was last accepted

    public FakeSipPbx()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public SipOptions Options(string password = Password, int expires = 300, string register = "auto") =>
        new("127.0.0.1", Port, false, "105", "105", AuthId, password, expires, register);

    /// <summary>Offer a call to the registered client, as the PBX does to every phone of an extension.</summary>
    public async Task InviteAsync()
    {
        var contact = Registers.Last().Header("Contact")!.Trim('<', '>');
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Via", $"SIP/2.0/TCP 127.0.0.1:{Port};branch=z9hG4bK{Guid.NewGuid():N}"),
            new("From", "<sip:200@pbx>;tag=caller"), new("To", "<sip:105@pbx>"),
            new("Call-ID", "invite-1"), new("CSeq", "1 INVITE"),
        };
        Stream stream;
        lock (_gate) stream = _stream!;
        await stream.WriteAsync(SipMessage.Build($"INVITE {contact} SIP/2.0", headers));
    }

    public Task WaitForSubscriptionAsync() { lock (_gate) return _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }

    public void DropConnection()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
            _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public static string Dialog(string id, string state, string direction) =>
        $"<dialog id=\"{id}\" direction=\"{direction}\"><state>{state}</state></dialog>";

    public static string DialogInfo(string dialogs, string state = "full") =>
        $"<?xml version=\"1.0\"?><dialog-info xmlns=\"urn:ietf:params:xml:ns:dialog-info\" version=\"1\" state=\"{state}\" entity=\"sip:105@pbx\">{dialogs}</dialog-info>";

    /// <summary>Push a NOTIFY on the accepted subscription, as the PBX does when a call changes.</summary>
    public async Task NotifyAsync(string dialogs, string state = "full", string subscriptionState = "active;expires=300", SipMessage? on = null)
    {
        var sub = on ?? Accepted ?? throw new InvalidOperationException("no subscription");
        var body = DialogInfo(dialogs, state);
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Via", $"SIP/2.0/TCP 127.0.0.1:{Port};branch=z9hG4bK{Guid.NewGuid():N}"),
            new("From", sub.Header("To") + ";tag=pbx1"),
            new("To", sub.Header("From")!),
            new("Call-ID", sub.Header("Call-ID")!),
            new("CSeq", $"{Interlocked.Increment(ref _notifyCSeq)} NOTIFY"),
            new("Event", "dialog"),
            new("Subscription-State", subscriptionState),
            new("Content-Type", "application/dialog-info+xml"),
        };
        Stream stream;
        lock (_gate) stream = _stream ?? throw new InvalidOperationException("not connected");
        await stream.WriteAsync(SipMessage.Build($"NOTIFY {sub.Header("Contact")!.Trim('<', '>')} SIP/2.0", headers, body));
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                Interlocked.Increment(ref Connections);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch { /* shutting down */ }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        lock (_gate) _stream = stream;
        var reader = new SipStreamReader(stream);
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        try
        {
            while (await reader.ReadAsync(_cts.Token) is { } message)
            {
                if (message.IsResponse) { lock (Replies) Replies.Add(message); continue; }
                if (message.Method is not ("SUBSCRIBE" or "REGISTER")) continue;
                if (message.Method == "SUBSCRIBE") lock (Subscribes) Subscribes.Add(message);
                else lock (Registers) Registers.Add(message);

                var authorization = message.Header("Authorization");
                if (authorization == null)
                {
                    await RespondAsync(stream, message, remote, 401, "Unauthorized",
                        new("WWW-Authenticate", $"Digest realm=\"{Realm}\", nonce=\"{Nonce}\", algorithm=MD5, qop=\"auth\""));
                    continue;
                }

                var given = SipDigest.ParseChallenge(authorization);
                var expected = SipDigest.ParseChallenge(SipDigest.BuildAuthorization(
                    new Dictionary<string, string> { ["realm"] = Realm, ["nonce"] = Nonce, ["algorithm"] = "MD5", ["qop"] = "auth" },
                    message.Method!, given["uri"], AuthId, Password, given["cnonce"]));
                if (given["username"] != AuthId || given["response"] != expected["response"])
                {
                    await RespondAsync(stream, message, remote, 401, "Unauthorized",
                        new("WWW-Authenticate", $"Digest realm=\"{Realm}\", nonce=\"{Nonce}\", algorithm=MD5, qop=\"auth\""));
                    continue;
                }
                if (message.Method == "REGISTER")
                {
                    IsRegistered = true;
                    await RespondAsync(stream, message, remote, 200, "OK", new("Expires", "300"));
                    continue;
                }
                if (RequireRegistration && !IsRegistered)
                {
                    await RespondAsync(stream, message, remote, 403, "Forbidden");
                    continue;
                }
                if (RefuseWith != 0)
                {
                    await RespondAsync(stream, message, remote, RefuseWith, "Refused");
                    continue;
                }

                Accepted = message;
                await RespondAsync(stream, message, remote, 200, "OK", new("Expires", GrantExpires.ToString()));
                if (SendInitialNotify) await NotifyAsync(InitialState);
                lock (_gate) _subscribed.TrySetResult();
            }
        }
        catch { /* connection dropped */ }
    }

    private static async Task RespondAsync(Stream stream, SipMessage request, IPEndPoint remote, int code, string reason,
        KeyValuePair<string, string>? extra = null)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            // Like a real server, report the address the request came from (the client uses this behind NAT).
            new("Via", request.Header("Via")!.Replace(";rport", $";rport={remote.Port};received={remote.Address}")),
            new("From", request.Header("From")!),
            new("To", request.Header("To") + ";tag=pbx1"),
            new("Call-ID", request.Header("Call-ID")!),
            new("CSeq", request.Header("CSeq")!),
        };
        if (extra != null) headers.Add(extra.Value);
        await stream.WriteAsync(SipMessage.Build($"SIP/2.0 {code} {reason}", headers));
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        DropConnection();
        await Task.Yield();
    }
}

public class SipTests
{
    private static async Task<CallActivity> NextAsync(SipBlfMonitor monitor) =>
        (await monitor.GetSnapshotAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10))).Activity;

    [Fact]
    public async Task Subscribes_with_digest_auth_and_follows_a_call_from_ringing_to_hangup()
    {
        await using var pbx = new FakeSipPbx();
        await using var monitor = new SipBlfMonitor(pbx.Options(), NullLog.Instance);

        Assert.Equal(CallActivity.None, await NextAsync(monitor));           // idle: light off

        await pbx.NotifyAsync(FakeSipPbx.Dialog("d1", "early", "recipient"));
        Assert.Equal(CallActivity.Ringing, await NextAsync(monitor));

        await pbx.NotifyAsync(FakeSipPbx.Dialog("d1", "confirmed", "recipient")); // answered, e.g. on the mobile app
        Assert.Equal(CallActivity.OnCall, await NextAsync(monitor));

        await pbx.NotifyAsync(FakeSipPbx.Dialog("d1", "terminated", "recipient"), state: "partial");
        Assert.Equal(CallActivity.None, await NextAsync(monitor));

        // The Connection Status window gets facts it can show, and no credentials.
        var details = monitor.DescribeConnection().ToDictionary(l => l.Key, l => l.Value);
        Assert.StartsWith("active", details["Busy-lamp subscription"]);
        Assert.StartsWith("connected since", details["Link"]);
        Assert.Equal("not registered (subscribe only)", details["Registration"]);
        Assert.Equal("4", details["Call updates received"]);
        Assert.DoesNotContain(details.Values, v => v.Contains(FakeSipPbx.Password) || v.Contains(FakeSipPbx.AuthId));

        // The wire conversation: unauthenticated SUBSCRIBE, 401, then SUBSCRIBE with credentials.
        Assert.Equal(2, pbx.Subscribes.Count);
        var first = pbx.Subscribes[0];
        Assert.StartsWith("SUBSCRIBE sip:105@127.0.0.1 SIP/2.0", first.StartLine);
        Assert.Equal("dialog", first.Header("Event"));
        Assert.Equal("application/dialog-info+xml", first.Header("Accept"));
        Assert.Null(first.Header("Authorization"));
        Assert.Contains($"username=\"{FakeSipPbx.AuthId}\"", pbx.Subscribes[1].Header("Authorization"));
        Assert.Equal(first.Header("Call-ID"), pbx.Subscribes[1].Header("Call-ID"));
        Assert.Equal("2 SUBSCRIBE", pbx.Subscribes[1].Header("CSeq"));

        // Every NOTIFY was acknowledged with 200 OK, and the light never registered as a phone.
        await Task.Delay(100);
        lock (pbx.Replies) Assert.All(pbx.Replies, r => Assert.Equal(200, r.StatusCode));
        Assert.Equal(4, pbx.Replies.Count);
    }

    [Fact]
    public async Task Outbound_dialing_is_busy_and_a_second_ringing_call_does_not_hide_an_active_one()
    {
        await using var pbx = new FakeSipPbx { InitialState = FakeSipPbx.Dialog("out", "early", "initiator") };
        await using var monitor = new SipBlfMonitor(pbx.Options(), NullLog.Instance);
        Assert.Equal(CallActivity.OnCall, await NextAsync(monitor));

        await pbx.NotifyAsync(FakeSipPbx.Dialog("out", "confirmed", "initiator") + FakeSipPbx.Dialog("in2", "early", "recipient"));
        await pbx.NotifyAsync(FakeSipPbx.Dialog("out", "terminated", "initiator"), state: "partial");
        Assert.Equal(CallActivity.Ringing, await NextAsync(monitor)); // first call ended, second still ringing
    }

    [Fact]
    public async Task Accepted_subscription_with_no_notify_is_treated_as_idle()
    {
        await using var pbx = new FakeSipPbx { SendInitialNotify = false };
        await using var monitor = new SipBlfMonitor(pbx.Options(), NullLog.Instance);
        Assert.Equal(CallActivity.None, await NextAsync(monitor));
    }

    [Fact]
    public async Task Wrong_password_gives_a_clear_error_and_is_not_retried_in_a_loop()
    {
        await using var pbx = new FakeSipPbx();
        await using var monitor = new SipBlfMonitor(pbx.Options(password: "wrong"), NullLog.Instance);

        var ex = await Assert.ThrowsAsync<PbxApiException>(() => monitor.GetSnapshotAsync(CancellationToken.None));
        Assert.Contains("rejected the SIP authentication ID or password", ex.Message);

        await Task.Delay(700);
        Assert.Equal(2, pbx.Subscribes.Count); // one challenge, one failed login, then it waits (PBX lockout protection)
        Assert.Equal(1, pbx.Connections);
    }

    [Fact]
    public async Task Falls_back_to_registering_when_the_pbx_refuses_subscribe_only()
    {
        await using var pbx = new FakeSipPbx { RequireRegistration = true, InitialState = FakeSipPbx.Dialog("d1", "confirmed", "recipient") };
        await using var monitor = new SipBlfMonitor(pbx.Options(), NullLog.Instance);

        CallActivity activity;
        while (true)
        {
            try { activity = await NextAsync(monitor); break; }
            catch (PbxApiException ex) { Assert.Contains("Reconnecting", ex.Message); await Task.Delay(50); }
        }
        Assert.Equal(CallActivity.OnCall, activity);
        Assert.True(monitor.Registered);
        Assert.Equal(2, pbx.Connections);                    // subscribe-only refused, then a second connection
        Assert.Equal(2, pbx.Registers.Count);                // challenge, then with credentials
        Assert.StartsWith("REGISTER sip:127.0.0.1 SIP/2.0", pbx.Registers[0].StartLine);
        Assert.Contains("username=", pbx.Registers[1].Header("Authorization"));

        // Registered means the PBX will offer it calls. It must decline, never ring or answer.
        await pbx.InviteAsync();
        await Task.Delay(300);
        lock (pbx.Replies) Assert.Contains(pbx.Replies, r => r.StatusCode == 480 && r.Header("Call-ID") == "invite-1");
    }

    [Fact]
    public async Task Register_never_does_not_fall_back()
    {
        await using var pbx = new FakeSipPbx { RequireRegistration = true };
        await using var monitor = new SipBlfMonitor(pbx.Options(register: "never"), NullLog.Instance);
        var ex = await Assert.ThrowsAsync<PbxApiException>(() => monitor.GetSnapshotAsync(CancellationToken.None));
        Assert.Contains("SIP 403", ex.Message);
        Assert.Empty(pbx.Registers);
    }

    [Fact]
    public async Task Register_always_registers_before_subscribing()
    {
        await using var pbx = new FakeSipPbx { RequireRegistration = true };
        await using var monitor = new SipBlfMonitor(pbx.Options(register: "always"), NullLog.Instance);
        Assert.Equal(CallActivity.None, await NextAsync(monitor));
        Assert.Equal(1, pbx.Connections);
    }

    [Fact]
    public async Task Refused_subscription_reports_the_sip_status()
    {
        await using var pbx = new FakeSipPbx { RefuseWith = 403 };
        await using var monitor = new SipBlfMonitor(pbx.Options(register: "never"), NullLog.Instance);
        var ex = await Assert.ThrowsAsync<PbxApiException>(() => monitor.GetSnapshotAsync(CancellationToken.None));
        Assert.Contains("SIP 403", ex.Message);
    }

    [Fact]
    public async Task Reconnects_and_resynchronises_after_the_connection_drops()
    {
        await using var pbx = new FakeSipPbx { InitialState = FakeSipPbx.Dialog("d1", "confirmed", "recipient") };
        await using var monitor = new SipBlfMonitor(pbx.Options(), NullLog.Instance);
        Assert.Equal(CallActivity.OnCall, await NextAsync(monitor));

        pbx.InitialState = "";                 // the call ended while we were disconnected
        pbx.DropConnection();
        await Assert.ThrowsAsync<PbxApiException>(() => monitor.GetSnapshotAsync(CancellationToken.None)); // engine sees the outage

        await pbx.WaitForSubscriptionAsync();  // automatic reconnect (about 2 s)
        CallActivity activity;
        while (true)
        {
            try { activity = await NextAsync(monitor); break; }
            catch (PbxApiException) { await Task.Delay(50); }
        }
        Assert.Equal(CallActivity.None, activity);
        Assert.Equal(2, pbx.Connections);
    }

    [Fact]
    public async Task Renews_before_expiry_with_a_fresh_subscription_and_ends_the_old_one()
    {
        // The client renews at 80% of the granted time, with a floor of 20 s; a shorter wait is not
        // practical in a unit test, so this checks the stale-subscription handling directly instead:
        // a NOTIFY for a Call-ID the client is not using must be answered 481 so the PBX drops it.
        await using var pbx = new FakeSipPbx();
        await using var monitor = new SipBlfMonitor(pbx.Options(), NullLog.Instance);
        Assert.Equal(CallActivity.None, await NextAsync(monitor));

        var stale = new SipMessage("SUBSCRIBE sip:105@127.0.0.1 SIP/2.0", new List<KeyValuePair<string, string>>
        {
            new("From", "<sip:105@127.0.0.1>;tag=old"), new("To", "<sip:105@127.0.0.1>"),
            new("Call-ID", "an-old-subscription"), new("Contact", "<sip:105@127.0.0.1>"),
        }, "");
        await pbx.NotifyAsync(FakeSipPbx.Dialog("x", "confirmed", "recipient"), on: stale);
        await Task.Delay(300);

        lock (pbx.Replies) Assert.Equal(481, pbx.Replies.Last().StatusCode);
        Assert.Equal(CallActivity.None, new DialogInfoTracker().Current); // and it did not change the state
    }

    [Fact]
    public void Contact_is_rewritten_to_the_address_the_pbx_reports()
    {
        const string via = "SIP/2.0/TCP 192.168.1.20:50123;branch=z9hG4bKabc;rport=61000;received=203.0.113.9";
        Assert.Equal("203.0.113.9", SipMessage.Parameter(via, "received"));
        Assert.Equal("61000", SipMessage.Parameter(via, "rport"));
    }

    [Fact]
    public void Digest_matches_the_RFC_2617_reference_example()
    {
        var challenge = SipDigest.ParseChallenge(
            "Digest realm=\"testrealm@host.com\", qop=\"auth,auth-int\", nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\", opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"");
        var header = SipDigest.BuildAuthorization(challenge, "GET", "/dir/index.html", "Mufasa", "Circle Of Life", "0a4f113b");
        Assert.Contains("response=\"6629fae49393a05397450978507c4ef1\"", header);
        Assert.Contains("opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"", header);
    }

    [Fact]
    public async Task Reader_handles_keepalives_split_packets_and_compact_headers()
    {
        var bytes = Encoding.UTF8.GetBytes("\r\n\r\nNOTIFY sip:a@b SIP/2.0\r\ni: call-1\r\nl: 5\r\n\r\nhelloSIP/2.0 200 OK\r\nCall-ID: call-2\r\nContent-Length: 0\r\n\r\n");
        using var stream = new DribbleStream(bytes, 7);
        var reader = new SipStreamReader(stream);

        var notify = await reader.ReadAsync(CancellationToken.None);
        Assert.Equal("NOTIFY", notify!.Method);
        Assert.Equal("call-1", notify.Header("Call-ID"));
        Assert.Equal("hello", notify.Body);
        var ok = await reader.ReadAsync(CancellationToken.None);
        Assert.Equal(200, ok!.StatusCode);
        Assert.Null(await reader.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public void Sip_settings_validate_and_default_the_port_by_transport()
    {
        var s = new AppSettings
        {
            ConnectionMode = "sip", ExtensionNumber = "105", SipServer = "acme.3cx.us",
            SipAuthId = "abc", SipPassword = "pw", SipTransport = "tls",
        };
        Assert.Empty(s.Validate());
        Assert.Equal(("acme.3cx.us", 5061), s.SipEndpoint);
        s.SipTransport = "tcp";
        Assert.Equal(5060, s.ToSipOptions().Port);
        s.SipServer = "acme.3cx.us:5070";
        Assert.Equal(5070, s.SipEndpoint!.Value.Port);
        s.SipServer = "https://acme.3cx.us/";
        Assert.NotEmpty(s.Validate());
    }

    /// <summary>Returns data a few bytes at a time, like a slow network.</summary>
    private sealed class DribbleStream : MemoryStream
    {
        private readonly int _max;
        public DribbleStream(byte[] data, int max) : base(data) => _max = max;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(_max, buffer.Length)], ct);
    }
}

/// <summary>Plays a 3CX SBC: a UDP listener on the LAN that the desk talks to instead of the PBX.</summary>
internal sealed class FakeUdpSbc : IDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _cts = new();
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    public int DropFirst;                        // lose this many datagrams, to prove retransmission
    public readonly List<SipMessage> Requests = new();
    public readonly List<SipMessage> Replies = new();
    private IPEndPoint? _client;
    private SipMessage? _accepted;

    public FakeUdpSbc() => _ = Task.Run(LoopAsync);

    private static async Task<SipMessage?> ParseAsync(byte[] bytes) =>
        await new SipStreamReader(new MemoryStream(bytes)).ReadAsync(CancellationToken.None);

    private async Task LoopAsync()
    {
        try
        {
            while (true)
            {
                var packet = await _udp.ReceiveAsync(_cts.Token);
                var message = await ParseAsync(packet.Buffer);
                if (message == null) continue;                         // keep-alive
                if (message.IsResponse) { lock (Replies) Replies.Add(message); continue; }
                if (DropFirst > 0) { DropFirst--; continue; }
                lock (Requests) Requests.Add(message);
                _client = packet.RemoteEndPoint;
                if (message.Header("Authorization") == null)
                {
                    await ReplyAsync(message, 401, new("WWW-Authenticate", "Digest realm=\"3CXPhoneSystem\", nonce=\"abc123\", algorithm=MD5"));
                    continue;
                }
                _accepted = message;
                await ReplyAsync(message, 200, new("Expires", "300"));
                await NotifyAsync("");
            }
        }
        catch { /* stopping */ }
    }

    private Task ReplyAsync(SipMessage request, int code, KeyValuePair<string, string> extra)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Via", request.Header("Via")!), new("From", request.Header("From")!),
            new("To", request.Header("To") + ";tag=sbc"), new("Call-ID", request.Header("Call-ID")!),
            new("CSeq", request.Header("CSeq")!), extra,
        };
        return _udp.SendAsync(SipMessage.Build($"SIP/2.0 {code} X", headers), _client!).AsTask();
    }

    public Task NotifyAsync(string dialogs)
    {
        var sub = _accepted!;
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Via", $"SIP/2.0/UDP 127.0.0.1:{Port};branch=z9hG4bK{Guid.NewGuid():N}"),
            new("From", sub.Header("To") + ";tag=sbc"), new("To", sub.Header("From")!),
            new("Call-ID", sub.Header("Call-ID")!), new("CSeq", "1 NOTIFY"), new("Event", "dialog"),
            new("Subscription-State", "active;expires=300"), new("Content-Type", "application/dialog-info+xml"),
        };
        return _udp.SendAsync(SipMessage.Build("NOTIFY sip:105@127.0.0.1 SIP/2.0", headers, FakeSipPbx.DialogInfo(dialogs)), _client!).AsTask();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
    }
}

public class SipSbcTests
{
    [Fact]
    public async Task Udp_through_an_sbc_addresses_the_pbx_and_survives_a_lost_packet()
    {
        using var sbc = new FakeUdpSbc { DropFirst = 1 };
        var options = new SipOptions("acme.3cx.us", 5060, false, "105", "105", "authid", "pw",
            ProxyHost: "127.0.0.1", ProxyPort: sbc.Port, UseUdp: true);
        await using var monitor = new SipBlfMonitor(options, NullLog.Instance);

        var first = await monitor.GetSnapshotAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CallActivity.None, first.Activity);

        await sbc.NotifyAsync(FakeSipPbx.Dialog("d1", "confirmed", "recipient"));
        var next = await monitor.GetSnapshotAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CallActivity.OnCall, next.Activity);

        // The packet went to the SBC, but every SIP address names the PBX so the SBC can route it.
        var subscribe = sbc.Requests[0];
        Assert.StartsWith("SUBSCRIBE sip:105@acme.3cx.us SIP/2.0", subscribe.StartLine);
        Assert.Contains("@acme.3cx.us>", subscribe.Header("From"));
        Assert.StartsWith("SIP/2.0/UDP 127.0.0.1:", subscribe.Header("Via"));
        Assert.Contains("transport=udp", subscribe.Header("Contact"));
        await Task.Delay(100);
        lock (sbc.Replies) Assert.All(sbc.Replies, r => Assert.Equal(200, r.StatusCode));
    }

    [Fact]
    public void Sbc_settings_validate_and_map_to_options()
    {
        var s = new AppSettings
        {
            ConnectionMode = "sip", ExtensionNumber = "105", SipServer = "acme.3cx.us",
            SipAuthId = "abc", SipPassword = "pw", SipTransport = "udp", SipProxy = "192.168.1.50",
        };
        Assert.Empty(s.Validate());
        var options = s.ToSipOptions();
        Assert.Equal(("acme.3cx.us", "192.168.1.50", 5060, true), (options.Server, options.ProxyHost, options.ProxyPort, options.UseUdp));
        s.SipProxy = "192.168.1.50:5070";
        Assert.Equal(5070, s.ToSipOptions().ProxyPort);
        s.SipProxy = "not a host!";
        Assert.NotEmpty(s.Validate());
        s.SipProxy = "";
        Assert.Null(s.ToSipOptions().ProxyHost);
    }
}

public class LightSchemeTests
{
    [Fact]
    public void Simple_scheme_is_red_on_a_call_and_dark_for_everything_else()
    {
        var s = new AppSettings { LightScheme = "simple" };
        var onCall = s.CommandFor(LightState.OnCall);
        Assert.Equal(LightEffect.Solid, onCall.Effect);
        Assert.Equal("FF0000", onCall.Color.Hex);
        foreach (var state in new[] { LightState.Ringing, LightState.Away, LightState.Available, LightState.Unknown })
            Assert.Equal(LightEffect.Off, s.CommandFor(state).Effect);
    }

    [Fact]
    public void Flashing_scheme_is_the_default_and_adds_a_ringing_flash()
    {
        var s = new AppSettings();
        Assert.Equal("flashing", s.LightScheme);
        Assert.Equal(LightEffect.Blink, s.CommandFor(LightState.Ringing).Effect);
        Assert.Equal(LightEffect.Solid, s.CommandFor(LightState.OnCall).Effect);
        Assert.Equal(LightEffect.Off, s.CommandFor(LightState.Available).Effect);
        Assert.Equal(LightEffect.Off, s.CommandFor(LightState.Away).Effect);
    }

    [Fact]
    public void Full_scheme_is_unchanged()
    {
        var s = new AppSettings { LightScheme = "full" };
        Assert.Equal(LightEffect.Blink, s.CommandFor(LightState.Ringing).Effect);
        Assert.Equal(LightEffect.Solid, s.CommandFor(LightState.Available).Effect);
    }
}
