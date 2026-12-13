using System.Net;
using System.Text;
using BusyLight.Core.Config;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;

namespace BusyLight.Tests;

/// <summary>
/// A scripted stand-in for a 3CX v20 PBX. Tests set the JSON each endpoint returns and then drive the
/// real TokenProvider / ThreeCxClient against it, so URL building, auth headers and parsing are all exercised.
/// </summary>
internal sealed class FakePbx : HttpMessageHandler
{
    public const string Extension = "105";

    public string UsersJson = Payloads.User("Available");
    public string ParticipantsJson = "[]";
    public string ActiveCallsJson = Payloads.ActiveCalls();
    public HttpStatusCode CallControlStatus = HttpStatusCode.OK;
    public HttpStatusCode TokenStatus = HttpStatusCode.OK;
    public string TokenJson = Payloads.Token("token-1");
    public string? RejectToken;
    public bool Offline;

    public int TokenRequests;
    public string? LastTokenForm;
    public readonly List<string> Requests = new();
    public readonly List<string?> BearerTokens = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Offline) throw new HttpRequestException("No such host is known.");
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery}");

        if (path == "/connect/token")
        {
            TokenRequests++;
            LastTokenForm = await request.Content!.ReadAsStringAsync(ct);
            return Json(TokenStatus, TokenJson);
        }

        var bearer = request.Headers.Authorization?.Parameter;
        BearerTokens.Add(bearer);
        if (request.Headers.Authorization?.Scheme != "Bearer" || bearer == RejectToken)
            return Json(HttpStatusCode.Unauthorized, "");

        if (path == "/xapi/v1/Users") return Json(HttpStatusCode.OK, UsersJson);
        if (path == "/xapi/v1/ActiveCalls") return Json(HttpStatusCode.OK, ActiveCallsJson);
        if (path == $"/callcontrol/{Extension}/participants") return Json(CallControlStatus, ParticipantsJson);
        return Json(HttpStatusCode.NotFound, "");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static AppSettings Settings(string callSource = "auto") => new()
    {
        LightScheme = "full",
        ConnectionMode = "direct",
        PbxUrl = "https://pbx.example.com",
        ClientId = "busylight105",
        ClientKey = "api-key-value",
        ExtensionNumber = Extension,
        CallSource = callSource,
    };

    public (ThreeCxClient Client, TokenProvider Tokens) CreateClient(string callSource = "auto", Func<DateTimeOffset>? clock = null)
    {
        var settings = Settings(callSource);
        var http = new HttpClient(this);
        var tokens = new TokenProvider(http, settings.PbxBaseUri!, settings.ClientId, settings.ClientKey, NullLog.Instance, clock);
        return (new ThreeCxClient(http, tokens, settings, NullLog.Instance), tokens);
    }
}

/// <summary>Sample 3CX v20 responses, shaped like the real API (XAPI OData and Call Control).</summary>
internal static class Payloads
{
    public static string Token(string accessToken, int expiresIn = 60) =>
        $$"""{"token_type":"Bearer","expires_in":{{expiresIn}},"access_token":"{{accessToken}}","refresh_token":null}""";

    public static string User(string profile) =>
        $$"""
        {"@odata.context":"https://pbx.example.com/xapi/v1/$metadata#Users(Number,FirstName,LastName,CurrentProfileName)",
         "value":[{"Number":"105","FirstName":"Jane","LastName":"Doe","CurrentProfileName":"{{profile}}"}]}
        """;

    public const string NoUsers = """{"@odata.context":"https://pbx.example.com/xapi/v1/$metadata#Users","value":[]}""";

    /// <summary>One Call Control participant (call leg) on extension 105.</summary>
    public static string Participant(string status, string deviceId, int id = 23) =>
        $$"""
        {"id":{{id}},"status":"{{status}}","dn":"105","party_caller_name":"ACME Supply","party_dn":"10000",
         "party_caller_id":"+14175550123","party_did":"","device_id":"{{deviceId}}","party_dn_type":"Wexternalline",
         "direct_control":false,"originated_by_dn":"","originated_by_type":"None","referred_by_dn":"",
         "referred_by_type":"None","on_behalf_of_dn":"","on_behalf_of_type":"None","callid":812,"legid":2}
        """;

    public static string Participants(params string[] participants) => "[" + string.Join(",", participants) + "]";

    public const string DeskPhone = "sip:105@192.168.10.45:5060";
    public const string MobileApp = "sip:105@127.0.0.1:5483;rinstance=a1b2c3-android";

    public static string ActiveCall(string caller, string callee, string status, int id = 4411) =>
        $$"""
        {"Id":{{id}},"Caller":"{{caller}}","Callee":"{{callee}}","Status":"{{status}}",
         "LastChangeStatus":"2026-12-11T16:55:43Z","EstablishedAt":"2026-12-11T16:55:43Z","ServerNow":"2026-12-11T16:57:02.3068154Z"}
        """;

    public static string ActiveCalls(params string[] calls) =>
        """{"@odata.context":"https://pbx.example.com/xapi/v1/$metadata#ActiveCalls","value":[""" + string.Join(",", calls) + "]}";
}
