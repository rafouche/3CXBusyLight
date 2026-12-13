using System.Net;
using System.Net.WebSockets;
using System.Text;
using BusyLight.Core.Logging;

namespace BusyLight.Core.Pbx;

/// <summary>
/// Listens on the 3CX Call Control WebSocket (wss://pbx/callcontrol/ws) and raises Nudge whenever an
/// event mentions the watched extension. The socket is only a "something changed, poll now" signal;
/// the polled REST state stays the single source of truth, so a missed or malformed event can never
/// leave the light stuck.
/// </summary>
public sealed class CallControlSocket : IAsyncDisposable
{
    private readonly Uri _wsUri;
    private readonly TokenProvider _tokens;
    private readonly string _extension;
    private readonly ILog _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public event Action? Nudge;

    public bool IsConnected { get; private set; }

    public CallControlSocket(Uri pbxBaseUri, TokenProvider tokens, string extension, ILog log)
    {
        var builder = new UriBuilder(pbxBaseUri)
        {
            Scheme = pbxBaseUri.Scheme == Uri.UriSchemeHttp ? "ws" : "wss",
            Path = "/callcontrol/ws",
        };
        _wsUri = builder.Uri;
        _tokens = tokens;
        _extension = extension;
        _log = log;
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    /// <summary>True when a Call Control event payload refers to the given extension's DN.</summary>
    internal static bool IsRelevant(string message, string extension) =>
        message.Contains($"/callcontrol/{extension}/", StringComparison.OrdinalIgnoreCase) ||
        message.Contains($"/callcontrol/{extension}\"", StringComparison.OrdinalIgnoreCase);

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                var token = await _tokens.GetTokenAsync(ct).ConfigureAwait(false);
                socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
                await socket.ConnectAsync(_wsUri, ct).ConfigureAwait(false);
                IsConnected = true;
                delay = TimeSpan.FromSeconds(5);
                _log.Info("Call Control WebSocket connected; call changes will show instantly.");
                Nudge?.Invoke();
                await ReceiveAsync(socket, ct).ConfigureAwait(false);
                _log.Info("Call Control WebSocket closed by the PBX; reconnecting.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var status = socket.HttpStatusCode;
                if (status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    // Call Control is not enabled for this API client. Polling still works; retry rarely.
                    delay = TimeSpan.FromMinutes(10);
                    _log.Warn($"Call Control WebSocket refused (HTTP {(int)status}); using polling only. Retrying in 10 minutes.");
                }
                else
                {
                    if (status == HttpStatusCode.Unauthorized) _tokens.Invalidate();
                    _log.Debug($"Call Control WebSocket error: {ex.Message}. Retrying in {delay.TotalSeconds:0}s.");
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
                }
            }
            finally
            {
                IsConnected = false;
            }

            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var message = new StringBuilder();
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (!result.EndOfMessage) continue;

            var text = message.ToString();
            message.Clear();
            if (IsRelevant(text, _extension)) Nudge?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); } catch { /* shutting down */ }
        }
        _cts.Dispose();
    }
}
