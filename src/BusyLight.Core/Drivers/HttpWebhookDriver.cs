using System.Text;
using BusyLight.Core.Logging;

namespace BusyLight.Core.Drivers;

/// <summary>One HTTP request, with {placeholders} still in place.</summary>
public sealed record WebhookTemplate(string Method, string Url, IReadOnlyDictionary<string, string> Headers, string Body, bool NativeBlink);

/// <summary>
/// driver_type = http_webhook. Sends one configurable HTTP request per light state to anything with a
/// local REST API: Shelly Gen2/Gen3 RPC, WLED, Home Assistant webhooks, the Luxafor Webhook API, etc.
///
/// Template text (the webhook_templates setting) is a list of sections, one per state:
///
///   [on_call]
///   POST http://{host}/json/state
///   Content-Type: application/json
///   {"on":true,"seg":[{"fx":0,"col":[[{r},{g},{b}]]}]}
///
/// Sections: ringing, on_call, away, available, off. A [default] section is used for any state without
/// its own. Line 1 is METHOD URL. Optional "Header: value" lines follow. A line "@native_blink" says the
/// device blinks by itself for this request (otherwise the app blinks by alternating with [off]).
/// Everything after that is the body. Placeholders: {host} {user_id} {state} {r} {g} {b} {hex}
/// {brightness} (0-100) {bri255} (0-255).
/// </summary>
public sealed class HttpWebhookDriver : BusyLightDriver
{
    private readonly HttpClient _http;
    private readonly IReadOnlyDictionary<string, WebhookTemplate> _templates;
    private readonly string _host;
    private readonly string _userId;
    private readonly int _brightnessPercent;
    private readonly TimeSpan _timeout;

    public HttpWebhookDriver(ILog log, HttpClient http, string templates, string host, string userId,
        int brightnessPercent, int timeoutMs) : base(log)
    {
        _http = http;
        _templates = ParseTemplates(templates);
        _host = host;
        _userId = userId;
        _brightnessPercent = brightnessPercent;
        _timeout = TimeSpan.FromMilliseconds(timeoutMs);
    }

    public override string DriverType => "http_webhook";
    public override string DisplayName => "HTTP webhook light";
    // Network lights hold their state; a slow re-assert is enough to recover from a power cycle.
    public override TimeSpan RefreshInterval => TimeSpan.FromSeconds(30);

    protected override bool HasNativeBlink(LightCommand command) => Find(command)?.NativeBlink ?? false;

    protected override async Task WriteAsync(LightCommand command, CancellationToken ct)
    {
        if (_templates.Count == 0)
            throw new InvalidOperationException("No webhook requests are configured. Open Settings and load a preset.");
        var template = Find(command);
        if (template == null) return; // nothing configured for this state: leave the light as it is

        using var request = BuildRequest(template, command, _host, _userId, _brightnessPercent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Light at {request.RequestUri?.Host} answered HTTP {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Light at {request.RequestUri?.Host} did not answer within {_timeout.TotalMilliseconds:0} ms.");
        }
    }

    private WebhookTemplate? Find(LightCommand command)
    {
        var key = command.Effect == LightEffect.Off ? "off" : SectionName(command.State);
        if (_templates.TryGetValue(key, out var template)) return template;
        return _templates.TryGetValue("default", out template) ? template : null;
    }

    internal static string SectionName(LightState state) => state switch
    {
        LightState.Ringing => "ringing",
        LightState.OnCall => "on_call",
        LightState.Away => "away",
        LightState.Available => "available",
        _ => "unknown",
    };

    internal static HttpRequestMessage BuildRequest(WebhookTemplate template, LightCommand command,
        string host, string userId, int brightnessPercent)
    {
        string Fill(string text) => text
            .Replace("{host}", host)
            .Replace("{user_id}", userId)
            .Replace("{state}", command.Effect == LightEffect.Off ? "off" : SectionName(command.State))
            .Replace("{r}", command.Color.R.ToString())
            .Replace("{g}", command.Color.G.ToString())
            .Replace("{b}", command.Color.B.ToString())
            .Replace("{hex}", command.Color.Hex)
            .Replace("{brightness}", brightnessPercent.ToString())
            .Replace("{bri255}", (brightnessPercent * 255 / 100).ToString());

        var url = Fill(template.Url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"Webhook URL '{url}' is not a valid http(s) address. Is the light's IP address filled in?");

        var request = new HttpRequestMessage(new HttpMethod(template.Method), uri);
        var contentType = "application/json";
        foreach (var (name, value) in template.Headers)
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) contentType = Fill(value);
            else request.Headers.TryAddWithoutValidation(name, Fill(value));
        }
        if (template.Body.Length > 0)
            request.Content = new StringContent(Fill(template.Body), Encoding.UTF8, contentType);
        return request;
    }

    public static IReadOnlyDictionary<string, WebhookTemplate> ParseTemplates(string text)
    {
        var result = new Dictionary<string, WebhookTemplate>(StringComparer.OrdinalIgnoreCase);
        string? section = null;
        var lines = new List<string>();

        void Flush()
        {
            if (section == null) return;
            var content = lines.Where(l => l.Trim().Length > 0).ToList();
            lines.Clear();
            if (content.Count == 0) return;

            var first = content[0].Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (first.Length != 2)
                throw new FormatException($"[{section}]: first line must be 'METHOD URL', for example 'POST http://{{host}}/rpc'.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var nativeBlink = false;
            var index = 1;
            for (; index < content.Count; index++)
            {
                var line = content[index].Trim();
                if (line.Equals("@native_blink", StringComparison.OrdinalIgnoreCase)) { nativeBlink = true; continue; }
                var colon = line.IndexOf(':');
                var looksLikeHeader = colon > 0 && line[..colon].All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');
                if (!looksLikeHeader) break;
                headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
            var body = string.Join("\n", content.Skip(index)).Trim();
            result[section] = new WebhookTemplate(first[0].ToUpperInvariant(), first[1], headers, body, nativeBlink);
        }

        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#') && section == null) continue; // comments are allowed before the first section
            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2 && !line.Contains('{'))
            {
                Flush();
                section = line[1..^1].Trim().ToLowerInvariant();
                continue;
            }
            if (section != null) lines.Add(raw);
        }
        Flush();
        return result;
    }
}
