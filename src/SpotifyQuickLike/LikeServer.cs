using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpotifyQuickLike;

internal sealed record PlaybackTrack(string Id, string Title);

internal sealed class LikeServer : IAsyncDisposable
{
    public const int Port = 17890;
    private const string SpotifyOrigin = "https://open.spotify.com";
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private static readonly ReadOnlyMemory<byte> LikeMessage = "{\"cmd\":\"like\"}"u8.ToArray();

    private readonly TcpListener _listener = new(IPAddress.Loopback, Port);
    private readonly Lock _clientsLock = new();
    private readonly Dictionary<WebSocket, (PlaybackTrack Track, long Seq)?> _clients = new();
    private readonly SemaphoreSlim _sendGate = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _acceptLoop;
    private long _seq;

    public event Action? StatusChanged;

    public (int ClientCount, PlaybackTrack? Track) GetStatus()
    {
        lock (_clientsLock)
            return (_clients.Count, _clients.Values.MaxBy(r => r?.Seq ?? 0)?.Track);
    }

    public void Start()
    {
        _listener.Start();
        _acceptLoop = AcceptLoopAsync();
    }

    public async Task<int> BroadcastLikeAsync()
    {
        var ct = _shutdown.Token;
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WebSocket[] clients;
            lock (_clientsLock) clients = [.. _clients.Keys];
            var results = await Task.WhenAll(clients.Select(s => SendLikeAsync(s, ct))).ConfigureAwait(false);
            return results.Count(static ok => ok);
        }
        finally { _sendGate.Release(); }
    }

    private static async Task<bool> SendLikeAsync(WebSocket socket, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(1000);
        try
        {
            await socket.SendAsync(LikeMessage, WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                var tcp = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
                tcp.NoDelay = true;
                _ = HandleClientAsync(tcp);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                if (_shutdown.IsCancellationRequested) break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp)
    {
        using var _ = tcp;
        using var stream = tcp.GetStream();
        using var socket = await TryHandshakeAsync(stream, _shutdown.Token).ConfigureAwait(false);
        if (socket is null) return;

        lock (_clientsLock) _clients[socket] = null;
        StatusChanged?.Invoke();
        try
        {
            var buf = new byte[2048];
            var len = 0;
            while (true)
            {
                var res = await socket.ReceiveAsync(buf.AsMemory(len), _shutdown.Token).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close) break;
                len += res.Count;
                if (res.EndOfMessage)
                {
                    if (res.MessageType == WebSocketMessageType.Text) ReportTrack(socket, buf.AsMemory(0, len));
                    len = 0;
                }
                else if (len == buf.Length) { socket.Abort(); return; }
            }
            await _sendGate.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _shutdown.Token).ConfigureAwait(false); }
            finally { _sendGate.Release(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        finally
        {
            lock (_clientsLock) _clients.Remove(socket);
            StatusChanged?.Invoke();
        }
    }

    private static async Task<WebSocket?> TryHandshakeAsync(NetworkStream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(5000);
        var buf = new byte[8192];
        var total = 0;
        int headerEnd = -1;
        try
        {
            while (total < buf.Length)
            {
                var n = await stream.ReadAsync(buf.AsMemory(total), timeout.Token).ConfigureAwait(false);
                if (n == 0) return null;
                total += n;
                headerEnd = buf.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return null;

            var lines = Encoding.ASCII.GetString(buf, 0, headerEnd).Split("\r\n");
            if (lines.Length == 0 || !lines[0].StartsWith("GET / ", StringComparison.Ordinal))
            {
                await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);
                return null;
            }

            string? key = null, origin = null;
            var isWs = false;
            foreach (var line in lines.AsSpan(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var val = line[(colon + 1)..].Trim();
                if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) && val.Equals("websocket", StringComparison.OrdinalIgnoreCase)) isWs = true;
                else if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = val;
                else if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) origin = val;
            }

            if (!isWs || string.IsNullOrEmpty(key) || (origin is not null && !origin.Equals(SpotifyOrigin, StringComparison.OrdinalIgnoreCase)))
            {
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);
                return null;
            }

            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid)));
            var resp = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), timeout.Token).ConfigureAwait(false);
            return WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
        }
        catch { return null; }
    }

    private void ReportTrack(WebSocket socket, ReadOnlyMemory<byte> message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("event", out var ev) || ev.GetString() != "track" ||
                !root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String) return;

            var id = idEl.GetString()?.Trim();
            var title = titleEl.GetString()?.Trim();
            if (id is not { Length: > 0 and <= 200 } || title is not { Length: > 0 and <= 160 }) return;

            var track = new PlaybackTrack(id, title);
            lock (_clientsLock)
            {
                if (_clients.TryGetValue(socket, out var prev) && prev?.Track == track) return;
                _clients[socket] = (track, ++_seq);
            }
            StatusChanged?.Invoke();
        }
        catch (JsonException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        if (_acceptLoop is not null)
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        await _sendGate.WaitAsync().ConfigureAwait(false);
        _sendGate.Dispose();
        _shutdown.Dispose();
    }
}
