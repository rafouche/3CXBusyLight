using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BusyLight.Core.Logging;

namespace BusyLight.Core.Pbx;

/// <summary>
/// OAuth2 client-credentials tokens from POST {pbx}/connect/token.
/// One token is cached and renewed shortly before it expires. Requests are serialised because
/// 3CX appears to invalidate the previous token whenever a new one is issued for the same client.
/// </summary>
public sealed class TokenProvider
{
    private static readonly TimeSpan RenewMargin = TimeSpan.FromSeconds(90);

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string _clientId;
    private readonly string _clientKey;
    private readonly ILog _log;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expiresAt;

    public TokenProvider(HttpClient http, Uri baseUri, string clientId, string clientKey, ILog log,
        Func<DateTimeOffset>? clock = null)
    {
        _http = http;
        _baseUri = baseUri;
        _clientId = clientId;
        _clientKey = clientKey;
        _log = log;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public DateTimeOffset ExpiresAt => _expiresAt;

    public void Invalidate() => _token = null;

    public async Task<string> GetTokenAsync(CancellationToken ct, string? rejectedToken = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A caller reporting a 401 only forces a refresh if nobody refreshed in the meantime.
            if (rejectedToken != null && rejectedToken == _token) _token = null;
            if (_token != null && _clock() < _expiresAt - RenewMargin) return _token;

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "/connect/token"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _clientId,
                    ["client_secret"] = _clientKey,
                    ["grant_type"] = "client_credentials",
                }),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new PbxApiException(
                    $"3CX rejected the API credentials (HTTP {(int)response.StatusCode}). Check the Client ID and API key.",
                    response.StatusCode);
            }

            string? token;
            double expiresIn = 0;
            try
            {
                using var json = JsonDocument.Parse(body);
                token = json.RootElement.TryGetProperty("access_token", out var t) ? t.GetString() : null;
                if (json.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetDouble(out var seconds))
                    expiresIn = seconds;
            }
            catch (JsonException ex)
            {
                throw new PbxApiException("3CX token response was not valid JSON. Check the PBX URL.", null, ex);
            }
            if (string.IsNullOrEmpty(token))
                throw new PbxApiException("3CX token response did not contain an access_token.");

            _token = token;
            _expiresAt = ResolveExpiry(token, expiresIn, _clock());
            _log.Info($"3CX token acquired; valid until {_expiresAt.ToLocalTime():HH:mm:ss}.");
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Prefers the JWT 'exp' claim. Falls back to expires_in, which 3CX documents as 3600 (seconds)
    /// but some builds return as 60 (minutes) - values under 300 are therefore read as minutes.
    /// </summary>
    internal static DateTimeOffset ResolveExpiry(string token, double expiresIn, DateTimeOffset now)
    {
        var fromJwt = TryReadJwtExpiry(token);
        if (fromJwt != null && fromJwt > now) return fromJwt.Value;
        if (expiresIn <= 0) return now.AddMinutes(10);
        return expiresIn < 300 ? now.AddMinutes(expiresIn) : now.AddSeconds(expiresIn);
    }

    internal static DateTimeOffset? TryReadJwtExpiry(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var json = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            if (json.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var unix))
                return DateTimeOffset.FromUnixTimeSeconds(unix);
        }
        catch
        {
            // Not a JWT we can read; caller falls back to expires_in.
        }
        return null;
    }
}
