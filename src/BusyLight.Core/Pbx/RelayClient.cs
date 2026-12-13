using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BusyLight.Core.Pbx;

/// <summary>
/// Relay mode: asks the central busylight relay (a Cloudflare Worker) for the extension's state
/// instead of talking to the PBX. This PC then holds no PBX credentials at all, only a relay key
/// that can read "ringing / on a call / status profile" and nothing else.
///
/// Protocol: JSON-RPC 2.0, POST {relay}/rpc, Authorization: Bearer {relay key}.
///   busylight.getState { extension, since, waitSec } -> { call, profile, displayName, version, pbxOk, error }
/// "since" is the version from the previous answer; the relay then holds the request until the state
/// differs or waitSec passes (long poll), so changes arrive within about a second.
/// </summary>
public sealed class RelayClient : IPbxMonitor
{
    private readonly HttpClient _http;
    private readonly Uri _rpcUri;
    private readonly string _relayKey;
    private readonly string _extension;
    private readonly int _waitSec;
    private string? _version;
    private int _requestId;

    /// <param name="http">Must allow requests longer than waitSec (set HttpClient.Timeout accordingly).</param>
    public RelayClient(HttpClient http, Uri relayBaseUri, string relayKey, string extension, int waitSec = 20)
    {
        _http = http;
        _rpcUri = new Uri(relayBaseUri, "/rpc");
        _relayKey = relayKey;
        _extension = extension;
        _waitSec = waitSec;
    }

    public bool IsPush => true;

    public void Reset() => _version = null;

    public async Task<PbxSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        // First call (or first after a problem): answer immediately. After that: wait for a change.
        var wait = _version == null ? 0 : _waitSec;
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Interlocked.Increment(ref _requestId),
            method = "busylight.getState",
            @params = new { extension = _extension, since = _version, waitSec = wait },
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, _rpcUri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _relayKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(wait + 15));

        HttpStatusCode status;
        string body;
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _version = null;
            throw new PbxApiException("The relay did not answer in time.");
        }
        catch (HttpRequestException ex)
        {
            _version = null;
            throw new PbxApiException("Cannot reach the relay: " + ex.Message, null, ex);
        }

        try
        {
            return Parse(status, body);
        }
        catch
        {
            _version = null; // after any problem, ask without waiting so recovery is seen at once
            throw;
        }
    }

    private PbxSnapshot Parse(HttpStatusCode status, string body)
    {
        if (status == HttpStatusCode.Unauthorized)
            throw new PbxApiException("The relay rejected the relay key. Check it in Settings.", status);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new PbxApiException($"The relay URL did not answer like a busylight relay (HTTP {(int)status}). Check the address.", status);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new PbxApiException("Unexpected answer from the relay.", status);
            if (root.TryGetProperty("error", out var rpcError) && rpcError.ValueKind == JsonValueKind.Object)
                throw new PbxApiException("Relay: " + (Text(rpcError, "message") ?? "request refused."), status);
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new PbxApiException("Unexpected answer from the relay.", status);

            var error = Text(result, "error");
            if (error != null) throw new PbxApiException(error);

            var activity = Text(result, "call") switch
            {
                "none" => CallActivity.None,
                "ringing" => CallActivity.Ringing,
                "on_call" => CallActivity.OnCall,
                _ => throw new PbxApiException("The relay cannot reach the phone system right now."),
            };
            _version = Text(result, "version");
            return new PbxSnapshot(activity, Text(result, "profile"), Text(result, "displayName"));
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
