using System.Net;
using BusyLight.Core;
using BusyLight.Core.Pbx;

namespace BusyLight.Tests;

/// <summary>The four states from the spec, end to end: mocked 3CX responses -> client -> light state.</summary>
public class ThreeCxStateTests
{
    private static readonly string[] AvailableProfiles = { "Available" };

    private static async Task<LightState> ResolveAsync(FakePbx pbx, string callSource = "auto")
    {
        var (client, _) = pbx.CreateClient(callSource);
        var profile = await client.GetProfileNameAsync(CancellationToken.None);
        var activity = await client.GetCallActivityAsync(CancellationToken.None);
        return StateMapper.Map(activity, profile, AvailableProfiles);
    }

    [Fact]
    public async Task Available_when_no_calls_and_profile_is_Available()
    {
        var pbx = new FakePbx();
        Assert.Equal(LightState.Available, await ResolveAsync(pbx));
    }

    [Fact]
    public async Task Ringing_when_an_inbound_call_is_alerting()
    {
        // 3CX rings every registered device, so two "Ringing" legs appear: desk phone and mobile app.
        var pbx = new FakePbx
        {
            ParticipantsJson = Payloads.Participants(
                Payloads.Participant("Ringing", Payloads.DeskPhone, 23),
                Payloads.Participant("Ringing", Payloads.MobileApp, 24)),
        };
        Assert.Equal(LightState.Ringing, await ResolveAsync(pbx));
    }

    [Fact]
    public async Task OnCall_when_a_call_is_active_on_the_mobile_app()
    {
        // Answered on the iOS/Android app: no softphone or headset on the PC is involved at all.
        var pbx = new FakePbx
        {
            ParticipantsJson = Payloads.Participants(Payloads.Participant("Connected", Payloads.MobileApp)),
        };
        Assert.Equal(LightState.OnCall, await ResolveAsync(pbx));
    }

    [Fact]
    public async Task OnCall_when_the_extension_is_dialing_out()
    {
        var pbx = new FakePbx
        {
            ParticipantsJson = Payloads.Participants(Payloads.Participant("Dialing", Payloads.MobileApp)),
        };
        Assert.Equal(LightState.OnCall, await ResolveAsync(pbx));
    }

    [Theory]
    [InlineData("Out of office")] // shown as "Do Not Disturb" in the 3CX apps
    [InlineData("Away")]
    [InlineData("Custom 1")]
    [InlineData("Custom 2")]
    public async Task Away_when_profile_is_DND_or_any_non_available_status(string profile)
    {
        var pbx = new FakePbx { UsersJson = Payloads.User(profile) };
        Assert.Equal(LightState.Away, await ResolveAsync(pbx));
    }

    [Fact]
    public async Task A_live_call_overrides_DND()
    {
        var pbx = new FakePbx
        {
            UsersJson = Payloads.User("Out of office"),
            ParticipantsJson = Payloads.Participants(Payloads.Participant("Connected", Payloads.MobileApp)),
        };
        Assert.Equal(LightState.OnCall, await ResolveAsync(pbx));
    }

    [Fact]
    public async Task Connected_call_wins_over_a_second_call_ringing()
    {
        var pbx = new FakePbx
        {
            ParticipantsJson = Payloads.Participants(
                Payloads.Participant("Ringing", Payloads.DeskPhone, 30),
                Payloads.Participant("Connected", Payloads.MobileApp, 23)),
        };
        Assert.Equal(LightState.OnCall, await ResolveAsync(pbx));
    }

    // ---- XAPI ActiveCalls fallback (Call Control not granted) ----

    [Fact]
    public async Task Auto_falls_back_to_ActiveCalls_when_CallControl_is_forbidden()
    {
        var pbx = new FakePbx
        {
            CallControlStatus = HttpStatusCode.Forbidden,
            ActiveCallsJson = Payloads.ActiveCalls(
                Payloads.ActiveCall("10000 Main Trunk (+14175550123)", "105 Jane Doe", "Talking")),
        };
        var (client, _) = pbx.CreateClient();

        Assert.Equal(CallActivity.OnCall, await client.GetCallActivityAsync(CancellationToken.None));
        Assert.Equal("xapi", client.ActiveCallSource);

        // The fallback is remembered: the next poll does not hit Call Control again.
        pbx.Requests.Clear();
        await client.GetCallActivityAsync(CancellationToken.None);
        Assert.DoesNotContain(pbx.Requests, r => r.Contains("/callcontrol/"));

        // Reconnect Now gives Call Control another chance.
        client.Reset();
        pbx.CallControlStatus = HttpStatusCode.OK;
        await client.GetCallActivityAsync(CancellationToken.None);
        Assert.Equal("callcontrol", client.ActiveCallSource);
    }

    [Fact]
    public async Task ActiveCalls_ringing_inbound()
    {
        var pbx = new FakePbx
        {
            ActiveCallsJson = Payloads.ActiveCalls(
                Payloads.ActiveCall("10000 Main Trunk (+14175550123)", "105 Jane Doe", "Routing")),
        };
        Assert.Equal(LightState.Ringing, await ResolveAsync(pbx, "xapi"));
    }

    [Fact]
    public async Task ActiveCalls_outbound_dialing_counts_as_on_call()
    {
        var pbx = new FakePbx
        {
            ActiveCallsJson = Payloads.ActiveCalls(
                Payloads.ActiveCall("105 Jane Doe", "10000 Main Trunk (4175550199)", "Routing")),
        };
        Assert.Equal(LightState.OnCall, await ResolveAsync(pbx, "xapi"));
    }

    [Fact]
    public async Task ActiveCalls_ignores_other_extensions_including_prefix_lookalikes()
    {
        var pbx = new FakePbx
        {
            ActiveCallsJson = Payloads.ActiveCalls(
                Payloads.ActiveCall("1050 Bob Roe", "10000 Main Trunk (4175550199)", "Talking", 1),
                Payloads.ActiveCall("10 Front Desk", "205 Al Poe", "Talking", 2)),
        };
        Assert.Equal(LightState.Available, await ResolveAsync(pbx, "xapi"));
    }

    [Fact]
    public async Task CallControl_mode_does_not_fall_back_and_reports_the_error()
    {
        var pbx = new FakePbx { CallControlStatus = HttpStatusCode.Forbidden };
        var (client, _) = pbx.CreateClient("callcontrol");
        var ex = await Assert.ThrowsAsync<PbxApiException>(() => client.GetCallActivityAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task Unknown_extension_gives_a_clear_error()
    {
        var pbx = new FakePbx { UsersJson = Payloads.NoUsers };
        var (client, _) = pbx.CreateClient();
        var ex = await Assert.ThrowsAsync<PbxApiException>(() => client.GetProfileNameAsync(CancellationToken.None));
        Assert.Contains("Extension 105", ex.Message);
    }

    [Fact]
    public async Task Presence_query_filters_by_extension_number()
    {
        var pbx = new FakePbx();
        var (client, _) = pbx.CreateClient();
        var presence = await client.GetPresenceAsync(CancellationToken.None);

        Assert.Equal("Jane Doe", presence.DisplayName);
        var request = Uri.UnescapeDataString(pbx.Requests.Single(r => r.Contains("/xapi/v1/Users")));
        Assert.Contains("$filter=Number eq '105'", request);
    }

    [Fact]
    public void WebSocket_events_are_matched_to_the_watched_extension_only()
    {
        const string mine = """{"sequence":7,"event":{"event_type":0,"entity":"/callcontrol/105/participants/23","attached_data":null}}""";
        const string other = """{"sequence":8,"event":{"event_type":0,"entity":"/callcontrol/1050/participants/9","attached_data":null}}""";
        Assert.True(CallControlSocket.IsRelevant(mine, "105"));
        Assert.False(CallControlSocket.IsRelevant(other, "105"));
    }
}
