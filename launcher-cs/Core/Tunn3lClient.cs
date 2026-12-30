using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace NewYearLauncher.Core;

/// <summary>
/// Public TCP tunnel through tunn3l.sh implemented with ClientWebSocket.
/// No binaries, no account. Protocol mirrors bdecrem/tunn3l cli/bore.js.
/// </summary>
public sealed class Tunn3lClient : IAsyncDisposable
{
    private readonly int _localPort;
    private readonly Action<string> _log;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TcpClient> _streams = new();
    private readonly TaskCompletionSource<string> _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiveTask;
    private int _disposed;

    public Tunn3lClient(int localPort, Action<string> log)
    {
        _localPort = localPort;
        _log = log;
    }

    public async Task<string> StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(15));
            await _ws.ConnectAsync(new Uri("wss://tunn3l.sh/ws/connect"), connectCts.Token);
        }
        var reg = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "register",
            ["subdomain"] = null,
            ["mode"] = "tcp",
        });
        await SendTextAsync(reg, _cts.Token);
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        using var regCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        regCts.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return await _registered.Task.WaitAsync(regCts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Сервис tunn3l.sh не подтвердил туннель вовремя");
        }
    }

    // ------------------------------------------------------------------ receive
    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            var ws = _ws!;
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Text)
                {
                    HandleText(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                }
                else if (res.MessageType == WebSocketMessageType.Binary)
                {
                    await HandleBinaryAsync(ms.ToArray(), ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (Volatile.Read(ref _disposed) == 0)
        {
            _log("соединение с релеем потеряно: " + ex.Message);
        }
        finally
        {
            _registered.TrySetException(new IOException("Соединение с tunn3l.sh закрыто"));
            CloseAllStreams();
        }
    }

    private void HandleText(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            string? msgType = typeEl.GetString();
            switch (msgType)
            {
                case "registered":
                    {
                        string host = root.TryGetProperty("tcpHost", out var h) && h.ValueKind == JsonValueKind.String
                            ? h.GetString() ?? "tunn3l.sh" : "tunn3l.sh";
                        int port = root.TryGetProperty("tcpPort", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
                        if (port > 0) _registered.TrySetResult($"{host}:{port}");
                        break;
                    }
                case "ping":
                    _ = SendTextAsync("{\"type\":\"pong\"}", _cts!.Token);
                    break;
                case "error":
                    {
                        string msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "ошибка релея" : "ошибка релея";
                        _registered.TrySetException(new IOException(msg));
                        _log("релей: " + msg);
                        break;
                    }
                case "tcp-open":
                    if (root.TryGetProperty("streamId", out var sid) && sid.ValueKind == JsonValueKind.String)
                    {
                        string sidStr = sid.GetString() ?? "";
                        _ = Task.Run(() => OpenStreamAsync(sidStr, _cts!.Token));
                    }
                    break;
                case "tcp-close":
                case "tcp-error":
                    if (root.TryGetProperty("streamId", out var csid) && csid.ValueKind == JsonValueKind.String)
                        CloseStream(csid.GetString()!, false);
                    break;
            }
        }
        catch (Exception ex) { _log("разбор сообщения релея: " + ex.Message); }
    }

    private async Task HandleBinaryAsync(byte[] data, CancellationToken ct)
    {
        if (data.Length < 16) return;
        string sid = Encoding.ASCII.GetString(data, 0, 16).TrimEnd('\0');
        if (!_streams.TryGetValue(sid, out var local)) return;
        try
        {
            await local.GetStream().WriteAsync(data.AsMemory(16), ct);
        }
        catch (Exception ex)
        {
            _log("local write failed: " + ex.Message);
            CloseStream(sid, true);
        }
    }

    // ------------------------------------------------------------------ streams
    private async Task OpenStreamAsync(string streamId, CancellationToken ct)
    {
        TcpClient? local = null;
        try
        {
            local = new TcpClient { NoDelay = true };
            await local.ConnectAsync("127.0.0.1", _localPort, ct);
            _streams[streamId] = local;
            await SendTextAsync(JsonSerializer.Serialize(new { type = "tcp-ready", streamId }), ct);
            byte[] idBytes = Encoding.ASCII.GetBytes(streamId);
            var idFrame = new byte[16];
            Array.Copy(idBytes, idFrame, Math.Min(16, idBytes.Length));
            var buf = new byte[65536];
            var ns = local.GetStream();
            while (!ct.IsCancellationRequested)
            {
                int n = await ns.ReadAsync(buf, ct);
                if (n <= 0) break;
                var msg = new byte[16 + n];
                Array.Copy(idFrame, 0, msg, 0, 16);
                Array.Copy(buf, 0, msg, 16, n);
                await SendBinaryAsync(msg, ct);
            }
        }
        catch (OperationCanceledException) { _log("stream cancelled " + streamId); }
        catch (Exception ex)
        {
            _log("stream error: " + ex.Message);
            try { await SendTextAsync(JsonSerializer.Serialize(new { type = "tcp-error", streamId, message = ex.Message }), ct); } catch { }
        }
        finally
        {
            CloseStream(streamId, true);
        }
    }

    private void CloseStream(string streamId, bool notify)
    {
        if (_streams.TryRemove(streamId, out var client))
        {
            try { client.Close(); } catch { }
            if (notify && _ws is { State: WebSocketState.Open } && _cts != null && !_cts.IsCancellationRequested)
                _ = SendTextAsync(JsonSerializer.Serialize(new { type = "tcp-close", streamId }), _cts.Token).ContinueWith(_ => { });
        }
    }

    private void CloseAllStreams()
    {
        foreach (var key in _streams.Keys.ToList())
        {
            if (_streams.TryRemove(key, out var c)) { try { c.Close(); } catch { } }
        }
    }

    // ------------------------------------------------------------------ send
    private async Task SendTextAsync(string text, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var ws = _ws ?? throw new ObjectDisposedException(nameof(Tunn3lClient));
            await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
        }
        catch (Exception ex) { _log("send text failed: " + ex.Message); }
        finally { _sendLock.Release(); }
    }

    private async Task SendBinaryAsync(byte[] data, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var ws = _ws ?? throw new ObjectDisposedException(nameof(Tunn3lClient));
            await ws.SendAsync(data, WebSocketMessageType.Binary, true, ct);
        }
        catch (Exception ex) { _log("send binary failed: " + ex.Message); }
        finally { _sendLock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts?.Cancel(); } catch { }
        try
        {
            if (_ws is { State: WebSocketState.Open })
            {
                using var cts = new CancellationTokenSource(1500);
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
            }
        }
        catch { }
        CloseAllStreams();
        try { _ws?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _sendLock.Dispose();
    }
}
