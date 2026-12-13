using System.Net;
using BusyLight.Core;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;

namespace BusyLight.Tests;

public class WebhookTests
{
    private sealed class Recorder : HttpMessageHandler
    {
        public readonly List<(string Method, string Url, string Body)> Calls = new();
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((request.Method.Method, request.RequestUri!.ToString(), body));
            return new HttpResponseMessage(Status);
        }
    }

    private static readonly LightCommand Red = new(LightState.OnCall, new RgbColor(255, 0, 0), LightEffect.Solid);
    private static readonly LightCommand BlueBlink = new(LightState.Ringing, new RgbColor(0, 0, 255), LightEffect.Blink);

    private static HttpWebhookDriver Create(Recorder recorder, string preset, string host = "192.168.1.50", string userId = "") =>
        new(NullLog.Instance, new HttpClient(recorder), WebhookPresets.Get(preset), host, userId, 80, 2000);

    [Fact]
    public async Task Shelly_preset_sends_RGB_Set_rpc()
    {
        var recorder = new Recorder();
        await using var driver = Create(recorder, "shelly_rgb");
        await driver.ApplyAsync(Red);
        await driver.TurnOffAsync();

        Assert.Equal(("POST", "http://192.168.1.50/rpc",
            """{"id":1,"method":"RGB.Set","params":{"id":0,"on":true,"rgb":[255,0,0],"brightness":80}}"""), recorder.Calls[0]);
        Assert.Contains("\"on\":false", recorder.Calls[1].Body);
    }

    [Fact]
    public async Task Wled_preset_uses_the_built_in_blink_effect_for_ringing()
    {
        var recorder = new Recorder();
        await using var driver = Create(recorder, "wled");
        await driver.ApplyAsync(BlueBlink);
        await Task.Delay(200);

        var call = Assert.Single(recorder.Calls); // native blink: one request, no app-side toggling
        Assert.Equal("http://192.168.1.50/json/state", call.Url);
        Assert.Contains("\"fx\":1", call.Body);
        Assert.Contains("[0,0,255]", call.Body);
        Assert.Contains("\"bri\":204", call.Body);
    }

    [Fact]
    public async Task Luxafor_webhook_preset_fills_user_id_and_hex_colour()
    {
        var recorder = new Recorder();
        await using var driver = Create(recorder, "luxafor_webhook", userId: "abc123");
        await driver.ApplyAsync(Red);
        Assert.Equal("https://api.luxafor.com/webhook/v1/actions/solid_color", recorder.Calls[0].Url);
        Assert.Equal("""{"userId":"abc123","actionFields":{"color":"custom","custom_color":"FF0000"}}""", recorder.Calls[0].Body);
    }

    [Fact]
    public void Templates_support_GET_query_strings_headers_and_per_state_sections()
    {
        const string text =
            """
            # comment
            [on_call]
            GET http://{host}/light?color={hex}&state={state}
            X-Api-Key: abc

            [default]
            PUT http://{host}/api
            Content-Type: text/plain
            {r},{g},{b}
            """;
        var templates = HttpWebhookDriver.ParseTemplates(text);
        Assert.Equal(2, templates.Count);

        using var get = HttpWebhookDriver.BuildRequest(templates["on_call"], Red, "10.0.0.9", "", 100);
        Assert.Equal("http://10.0.0.9/light?color=FF0000&state=on_call", get.RequestUri!.ToString());
        Assert.Equal("abc", get.Headers.GetValues("X-Api-Key").Single());
        Assert.Null(get.Content);

        using var put = HttpWebhookDriver.BuildRequest(templates["default"], Red, "10.0.0.9", "", 100);
        Assert.Equal("text/plain", put.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Http_errors_and_missing_host_are_reported_not_thrown()
    {
        var recorder = new Recorder { Status = HttpStatusCode.InternalServerError };
        await using var failing = Create(recorder, "wled");
        await failing.ApplyAsync(Red);
        Assert.Contains("HTTP 500", failing.LastError);

        await using var noHost = Create(new Recorder(), "wled", host: "");
        await noHost.ApplyAsync(Red);
        Assert.Contains("not a valid http(s) address", noHost.LastError);
    }
}
