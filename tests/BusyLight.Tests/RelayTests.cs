using System.Net;
using System.Text;
using System.Text.Json;
using BusyLight.Core;
using BusyLight.Core.Config;
using BusyLight.Core.Drivers;
using BusyLight.Core.Engine;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;

namespace BusyLight.Tests;

/// <summary>Relay mode: the desk app against a mocked busylight relay (JSON-RPC over HTTP).</summary>
public class RelayTests
{
    private const string Key = "relay-key-for-tests-0123456789";

    /// <summary>Behaves like the Worker: answers at once without "since", otherwise holds until the version changes.</summary>
    private sealed class FakeRelay : HttpMessageHandler
    {
        private readonly object _gate = new();
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _call = "none";
        private string? _profile = "Available";
        private string? _error;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string? RawBody;
        public readonly List<JsonElement> Calls = new();
        public string? LastAuthorization;

        public void Set(string call, string? profile = "Available", string? error = null)
        {
            lock (_gate)
            {
                (_call, _profile, _error) = (call, profile, error);
                _changed.TrySetResult();
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private string Version { get { lock (_gate) return $"{_call}|{_profile}|{(_error == null ? "ok" : "e")}"; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastAuthorization = request.Headers.Authorization?.ToString();
            var call = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            lock (Calls) Calls.Add(call);
            if (request.RequestUri!.AbsolutePath != "/rpc") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (Status != HttpStatusCode.OK || RawBody != null)
                return new HttpResponseMessage(Status) { Content = new StringContent(RawBody ?? "{}", Encoding.UTF8, "application/json") };

            var p = call.GetProperty("params");
            var since = p.TryGetProperty("since", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var waitSec = p.GetProperty("waitSec").GetDouble();
            if (since != null && since == Version && waitSec > 0)
            {
                Task changed;
                lock (_gate) changed = _changed.Task;
                await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(waitSec), ct));
            }

            string body;
            lock (_gate)
            {
                body = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = call.GetProperty("id").GetInt32(),
                    result = new
                    {
                        extension = p.GetProperty("extension").GetString(),
                        call = _call, profile = _profile, displayName = "Jane Doe",
                        version = Version, pbxOk = _call != "unknown", error = _error,
                    },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static RelayClient Client(FakeRelay relay, int waitSec = 20) =>
        new(new HttpClient(relay) { Timeout = Timeout.InfiniteTimeSpan }, new Uri("https://relay.example.com"), Key, "105", waitSec);

    [Theory]
    [InlineData("none", "Available", LightState.Available)]
    [InlineData("ringing", "Available", LightState.Ringing)]
    [InlineData("on_call", "Available", LightState.OnCall)]        // e.g. answered on the mobile app
    [InlineData("none", "Out of office", LightState.Away)]          // Do Not Disturb
    [InlineData("on_call", "Out of office", LightState.OnCall)]
    public async Task Relay_answers_map_to_light_states(string call, string profile, LightState expected)
    {
        var relay = new FakeRelay();
        relay.Set(call, profile);
        var snapshot = await Client(relay).GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(expected, StateMapper.Map(snapshot.Activity, snapshot.ProfileName, new[] { "Available" }));
        Assert.Equal("Jane Doe", snapshot.DisplayName);
    }

    [Fact]
    public async Task Sends_a_json_rpc_getState_call_with_the_relay_key()
    {
        var relay = new FakeRelay();
        await Client(relay).GetSnapshotAsync(CancellationToken.None);

        var call = relay.Calls.Single();
        Assert.Equal("2.0", call.GetProperty("jsonrpc").GetString());
        Assert.Equal("busylight.getState", call.GetProperty("method").GetString());
        Assert.Equal("105", call.GetProperty("params").GetProperty("extension").GetString());
        Assert.Equal(0, call.GetProperty("params").GetProperty("waitSec").GetInt32()); // first call never waits
        Assert.Equal("Bearer " + Key, relay.LastAuthorization);
    }

    [Fact]
    public async Task Second_call_long_polls_and_returns_when_the_state_changes()
    {
        var relay = new FakeRelay();
        var client = Client(relay);
        await client.GetSnapshotAsync(CancellationToken.None);

        var waiting = client.GetSnapshotAsync(CancellationToken.None);
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted); // held open by the relay
        relay.Set("ringing");
        var snapshot = await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(CallActivity.Ringing, snapshot.Activity);
        Assert.Equal("none|Available|ok", relay.Calls[1].GetProperty("params").GetProperty("since").GetString());
        Assert.Equal(20, relay.Calls[1].GetProperty("params").GetProperty("waitSec").GetInt32());
    }

    [Fact]
    public async Task Problems_become_clear_errors_and_the_next_call_does_not_wait()
    {
        var relay = new FakeRelay();
        var client = Client(relay);
        await client.GetSnapshotAsync(CancellationToken.None);

        relay.Set("unknown", null, "The PBX did not answer in time.");
        var pbxDown = await Assert.ThrowsAsync<PbxApiException>(() => client.GetSnapshotAsync(CancellationToken.None));
        Assert.Equal("The PBX did not answer in time.", pbxDown.Message);

        relay.Set("none");
        await client.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(0, relay.Calls.Last().GetProperty("params").GetProperty("waitSec").GetInt32());

        relay.Status = HttpStatusCode.Unauthorized;
        var badKey = await Assert.ThrowsAsync<PbxApiException>(() => client.GetSnapshotAsync(CancellationToken.None));
        Assert.Contains("relay key", badKey.Message);

        relay.Status = HttpStatusCode.OK;
        relay.RawBody = """{"jsonrpc":"2.0","id":1,"error":{"code":-32002,"message":"Extension 105 is not enabled on the relay for this tenant."}}""";
        var refused = await Assert.ThrowsAsync<PbxApiException>(() => client.GetSnapshotAsync(CancellationToken.None));
        Assert.Contains("not enabled on the relay", refused.Message);

        relay.RawBody = "<html>some other web site</html>";
        var wrongUrl = await Assert.ThrowsAsync<PbxApiException>(() => client.GetSnapshotAsync(CancellationToken.None));
        Assert.Contains("did not answer like a busylight relay", wrongUrl.Message);
    }

    [Fact]
    public async Task Engine_follows_relay_pushes_without_waiting_for_a_poll_interval()
    {
        var relay = new FakeRelay();
        var settings = new AppSettings
        {
            ConnectionMode = "relay", RelayUrl = "https://relay.example.com", RelayKey = Key,
            ExtensionNumber = "105", PollIntervalSec = 30, // would be far too slow if it were used
        };
        Assert.Empty(settings.Validate());
        var driver = new RecordingLight();
        var engine = new BusyLightEngine(settings, Client(relay), driver, NullLog.Instance);
        engine.Start();

        await driver.WaitForAsync(LightState.Available);
        relay.Set("ringing");
        await driver.WaitForAsync(LightState.Ringing);
        relay.Set("on_call");
        await driver.WaitForAsync(LightState.OnCall);
        relay.Set("none", "Out of office");
        await driver.WaitForAsync(LightState.Away);
        await engine.DisposeAsync();
    }

    [Theory]
    [InlineData("busylight-relay.example.workers.dev/rpc", "https://busylight-relay.example.workers.dev/")]
    [InlineData("http://localhost:8787", "http://localhost:8787/")]   // local development only
    [InlineData("http://relay.example.com", null)]                    // key would travel in clear text
    public void Relay_url_must_be_https_unless_local(string input, string? expected)
    {
        var settings = new AppSettings { RelayUrl = input };
        Assert.Equal(expected, settings.RelayBaseUri?.ToString());
    }

    private sealed class RecordingLight : BusyLightDriver
    {
        private readonly List<LightState> _states = new();
        public RecordingLight() : base(NullLog.Instance) { }
        public override string DriverType => "test";
        public override string DisplayName => "Recording light";
        protected override bool HasNativeBlink(LightCommand command) => true;
        protected override Task WriteAsync(LightCommand command, CancellationToken ct)
        {
            lock (_states) _states.Add(command.State);
            return Task.CompletedTask;
        }

        public async Task WaitForAsync(LightState state)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (_states) if (_states.LastOrDefault() == state && _states.Count > 0) return;
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"Light never showed {state}.");
                await Task.Delay(20);
            }
        }
    }
}

/// <summary>
/// Optional smoke test against a real relay (local "wrangler dev" or a deployed Worker).
/// Does nothing unless these environment variables are set:
///   BUSYLIGHT_LIVE_RELAY_URL, BUSYLIGHT_LIVE_RELAY_KEY, BUSYLIGHT_LIVE_EXTENSION
/// </summary>
public class LiveRelaySmokeTest
{
    [Fact]
    public async Task Real_relay_answers_getState()
    {
        var url = Environment.GetEnvironmentVariable("BUSYLIGHT_LIVE_RELAY_URL");
        var key = Environment.GetEnvironmentVariable("BUSYLIGHT_LIVE_RELAY_KEY");
        var extension = Environment.GetEnvironmentVariable("BUSYLIGHT_LIVE_EXTENSION");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key) || string.IsNullOrEmpty(extension)) return;

        var settings = new AppSettings { RelayUrl = url };
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var client = new RelayClient(http, settings.RelayBaseUri!, key, extension, waitSec: 3);

        var first = await client.GetSnapshotAsync(CancellationToken.None);
        var second = await client.GetSnapshotAsync(CancellationToken.None); // long poll, up to 3 s
        Console.WriteLine($"LIVE relay: {first} then {second}");
        Assert.NotNull(first.ProfileName);
    }
}
