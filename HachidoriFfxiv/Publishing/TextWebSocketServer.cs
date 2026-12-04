using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Threading.Channels;

namespace HachidoriFfxiv.Publishing;

/// <summary>Turns per-frame text reads into finished lines, deduplicating prefixes and recent redraws.</summary>
public sealed class PublishGate(TimeSpan? settle = null, TimeSpan? repeatWindow = null)
{
    private readonly TimeSpan settle = settle ?? TimeSpan.FromMilliseconds(150), repeatWindow = repeatWindow ?? TimeSpan.FromSeconds(2);
    private readonly Dictionary<string, (string Text, DateTime Changed)> pending = new();
    private readonly Dictionary<string, (string Text, DateTime Time)> sent = new();
    private readonly List<string> ready = new();
    private readonly List<string> expiredKeys = new();

    public void Offer(string source, string text, DateTime now)
    {
        if (pending.TryGetValue(source, out var cur))
        {
            if (cur.Text == text) return;
            if (!text.StartsWith(cur.Text, StringComparison.Ordinal)) Release(source, cur.Text, now);
        }
        pending[source] = (text, now);
    }

    public IReadOnlyList<string> Drain(DateTime now)
    {
        if (pending.Count == 0 && ready.Count == 0) return [];
        if (pending.Count > 0)
        {
            expiredKeys.Clear();
            foreach (var kv in pending)
                if (now - kv.Value.Changed >= settle) expiredKeys.Add(kv.Key);
            for (var i = 0; i < expiredKeys.Count; i++)
            {
                var source = expiredKeys[i];
                if (pending.Remove(source, out var line)) Release(source, line.Text, now);
            }
        }
        if (ready.Count == 0) return [];
        var lines = ready.ToArray();
        ready.Clear();
        return lines;
    }

    private void Release(string source, string text, DateTime now)
    {
        if (sent.TryGetValue(source, out var last) && last.Text == text && now - last.Time < repeatWindow) return;
        sent[source] = (text, now);
        ready.Add(text);
    }
}

public static class PublishMessage
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Line(string speaker, string text, bool includeSpeaker) => includeSpeaker && speaker.Length > 0 ? $"{speaker}：{text}" : text;
    public static string Format(string line) => new JsonObject { ["sentence"] = line }.ToJsonString(Options);
}

/// <summary>Loopback-only WebSocket text feed built directly on TcpListener.</summary>
public sealed class TextWebSocketServer : IDisposable
{
    private const int MaxClients = 8, MaxHandshakeBytes = 16 * 1024;
    private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentDictionary<Client, byte> clients = new();
    private readonly TcpListener[] listeners;
    private sealed record Client(WebSocket Socket, Channel<string> Queue);

    public TextWebSocketServer(int port)
    {
        var v4 = Bind(IPAddress.Loopback, port);
        TcpListener? v6 = null;
        try { v6 = Bind(IPAddress.IPv6Loopback, port); } catch (SocketException) { }
        listeners = v6 is null ? [v4] : [v4, v6];
        foreach (var l in listeners) _ = AcceptAsync(l);
    }

    public int ClientCount => clients.Count;
    public void Broadcast(string message) { foreach (var c in clients.Keys) c.Queue.Writer.TryWrite(message); }
    private static bool IsAllowedOrigin(string? origin) => string.IsNullOrEmpty(origin) || (Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.IsLoopback);
    private static TcpListener Bind(IPAddress addr, int port) { var l = new TcpListener(addr, port) { ExclusiveAddressUse = true }; l.Start(); return l; }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!stopping.IsCancellationRequested)
        {
            try { _ = ServeAsync(await listener.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) when (!stopping.IsCancellationRequested) { }
        }
    }

    private async Task ServeAsync(TcpClient connection)
    {
        using (connection)
        {
            Client? client = null;
            try
            {
                var (token, stream) = (stopping.Token, connection.GetStream());
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
                var key = Header(request, "Sec-WebSocket-Key");
                var response = key is null || !string.Equals(Header(request, "Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase) ? "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n"
                    : !IsAllowedOrigin(Header(request, "Origin")) || clients.Count >= MaxClients ? "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + HandshakeGuid)))}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token).ConfigureAwait(false);
                if (!response.StartsWith("HTTP/1.1 101", StringComparison.Ordinal)) return;

                var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));
                client = new Client(socket, Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }));
                clients[client] = 0;
                using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
                var sending = SendAsync(client, closed.Token);
                try { var buf = new byte[1024]; while (socket.State == WebSocketState.Open) if ((await socket.ReceiveAsync(buf, closed.Token).ConfigureAwait(false)).MessageType == WebSocketMessageType.Close) break; }
                finally { closed.Cancel(); await sending.ConfigureAwait(false); }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or SocketException or IOException or ObjectDisposedException) { }
            finally { if (client is not null) { clients.TryRemove(client, out _); client.Socket.Dispose(); } }
        }
    }

    private static async Task SendAsync(Client client, CancellationToken ct)
    {
        try { await foreach (var m in client.Queue.Reader.ReadAllAsync(ct).ConfigureAwait(false)) await client.Socket.SendAsync(Encoding.UTF8.GetBytes(m), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
    }

    private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] bytes = new byte[MaxHandshakeBytes], one = new byte[1];
        var len = 0;
        while (len < bytes.Length && await stream.ReadAsync(one, ct).ConfigureAwait(false) > 0)
        {
            bytes[len++] = one[0];
            if (len >= 4 && bytes.AsSpan(len - 4, 4).SequenceEqual("\r\n\r\n"u8)) break;
        }
        return Encoding.ASCII.GetString(bytes, 0, len);
    }

    private static string? Header(string request, string name)
    {
        foreach (var line in request.Split("\r\n"))
            if (line.IndexOf(':') is > 0 and var c && line.AsSpan(0, c).Equals(name, StringComparison.OrdinalIgnoreCase)) return line[(c + 1)..].Trim();
        return null;
    }

    public void Dispose() { stopping.Cancel(); foreach (var l in listeners) l.Stop(); foreach (var c in clients.Keys) c.Socket.Abort(); }
}
