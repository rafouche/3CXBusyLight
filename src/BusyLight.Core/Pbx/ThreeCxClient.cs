using System.Net;
using System.Net.Http.Headers;
using BusyLight.Core.Config;
using BusyLight.Core.Logging;

namespace BusyLight.Core.Pbx;

/// <summary>
/// Direct mode: read-only 3CX v20 client for one extension (no relay in between).
/// Presence: XAPI /xapi/v1/Users. Calls: Call Control API /callcontrol/{dn}/participants,
/// falling back to XAPI /xapi/v1/ActiveCalls when Call Control is not granted (call_source = auto).
/// This class only ever sends GET requests (plus the token POST).
/// </summary>
public sealed class ThreeCxClient : IPbxMonitor
{
    private readonly HttpClient _http;
    private readonly TokenProvider _tokens;
    private readonly Uri _baseUri;
    private readonly string _extension;
    private readonly string _callSource;
    private readonly ILog _log;
    private readonly TimeSpan _presenceInterval;
    private bool _callControlUnavailable;
    private UserPresence? _presence;
    private DateTime _presenceAt = DateTime.MinValue;

    public ThreeCxClient(HttpClient http, TokenProvider tokens, AppSettings settings, ILog log)
    {
        _http = http;
        _tokens = tokens;
        _baseUri = settings.PbxBaseUri ?? throw new ArgumentException("PBX URL is not valid.", nameof(settings));
        _extension = settings.ExtensionNumber;
        _callSource = settings.CallSource;
        _presenceInterval = TimeSpan.FromSeconds(settings.PresencePollIntervalSec);
        _log = log;
    }

    public bool IsPush => false;

    /// <summary>Call state on every call; the status profile only every presence_poll_interval_sec.</summary>
    public async Task<PbxSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        if (_presence == null || DateTime.UtcNow - _presenceAt >= _presenceInterval)
        {
            _presence = await GetPresenceAsync(ct).ConfigureAwait(false);
            _presenceAt = DateTime.UtcNow;
        }
        var activity = await GetCallActivityAsync(ct).ConfigureAwait(false);
        return new PbxSnapshot(activity, _presence.ProfileName, _presence.DisplayName);
    }

    /// <summary>Name of the extension's owner, filled in by the first successful presence call.</summary>
    public string? ExtensionDisplayName { get; private set; }

    /// <summary>"callcontrol" or "xapi": which API is currently answering call-state requests.</summary>
    public string ActiveCallSource => UseCallControl ? "callcontrol" : "xapi";

    private bool UseCallControl => _callSource == "callcontrol" || (_callSource == "auto" && !_callControlUnavailable);

    public void Reset()
    {
        _tokens.Invalidate();
        _callControlUnavailable = false;
        _presence = null;
    }

    public async Task<UserPresence> GetPresenceAsync(CancellationToken ct)
    {
        var path = "/xapi/v1/Users?$filter=" + Uri.EscapeDataString($"Number eq '{_extension}'")
                   + "&$select=Number,FirstName,LastName,CurrentProfileName";
        var body = await GetAsync(path, ct).ConfigureAwait(false);
        var presence = StateMapper.FromUsers(body)
            ?? throw new PbxApiException(
                $"Extension {_extension} was not returned by the PBX. Check the number, and that the API client's department/role can see this user.");
        ExtensionDisplayName = presence.DisplayName;
        return presence;
    }

    public async Task<CallActivity> GetCallActivityAsync(CancellationToken ct)
    {
        if (UseCallControl)
        {
            try
            {
                var body = await GetAsync($"/callcontrol/{_extension}/participants", ct).ConfigureAwait(false);
                return StateMapper.FromCallControlParticipants(body);
            }
            catch (PbxApiException ex) when (_callSource == "auto" && IsNotGranted(ex.StatusCode))
            {
                _callControlUnavailable = true;
                _log.Warn($"Call Control API not available for extension {_extension} (HTTP {(int)ex.StatusCode!}). " +
                          "Falling back to XAPI ActiveCalls polling. Enable Call Control access and add the extension " +
                          "to the API client's monitored extensions for faster updates.");
            }
        }

        var calls = await GetAsync("/xapi/v1/ActiveCalls", ct).ConfigureAwait(false);
        return StateMapper.FromActiveCalls(calls, _extension);
    }

    private static bool IsNotGranted(HttpStatusCode? status) =>
        status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity
            or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed;

    private async Task<string> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        var token = await _tokens.GetTokenAsync(ct).ConfigureAwait(false);
        var (status, body) = await SendAsync(pathAndQuery, token, ct).ConfigureAwait(false);

        if (status == HttpStatusCode.Unauthorized)
        {
            // Token revoked early (PBX restart, or another program using the same Client ID). Renew once.
            token = await _tokens.GetTokenAsync(ct, rejectedToken: token).ConfigureAwait(false);
            (status, body) = await SendAsync(pathAndQuery, token, ct).ConfigureAwait(false);
        }

        if ((int)status < 200 || (int)status > 299)
        {
            var path = pathAndQuery.Split('?')[0];
            throw new PbxApiException($"3CX returned HTTP {(int)status} for {path}.", status);
        }
        return body;
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string pathAndQuery, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, pathAndQuery));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (response.StatusCode, body);
    }
}
