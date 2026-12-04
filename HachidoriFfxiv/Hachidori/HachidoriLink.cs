using System.Net.WebSockets;

namespace HachidoriFfxiv.Hachidori;

/// <summary>A linked Hachidori over the Hachidori Relay (Anki add-on) sharing protocol v1.</summary>
public sealed class HachidoriLink : IDisposable
{
    public const int MinProtocolVersion = 1, MaxProtocolVersion = 1, ProtocolVersion = MaxProtocolVersion;
    private const string NativeOrigin = "hoshi://hoshidicts";
    private const int MaxFrameBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan ByeCloseTimeout = TimeSpan.FromSeconds(2);
    private static readonly string[] Capabilities = ["linked-anki-v1", "linked-anki-v2", "linked-import-v1"];

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> pending = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly Func<Uri> address;
    private readonly Action<Exception>? logFrameError;
    private readonly TimeSpan requestTimeout;
    private ClientWebSocket? socket;
    private CancellationTokenSource? backoffWake;
    private TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long nextId;
    private int attempt;

    public HachidoriLink(Func<Uri> address, Action<Exception>? logFrameError = null, TimeSpan? requestTimeout = null)
    {
        (this.address, this.logFrameError, this.requestTimeout) = (address, logFrameError, requestTimeout ?? TimeSpan.FromSeconds(30));
        _ = Task.Run(RunAsync);
    }

    public bool Connected { get; private set; }
    public string? Error { get; private set; }
    public string HostName { get; private set; } = string.Empty;
    public string HostVersion { get; private set; } = string.Empty;
    public int? PeerProtocolVersion { get; private set; }
    public int DictionaryCount { get; private set; }
    public string[] HostCapabilities { get; private set; } = [];
    public int PendingRequestCount => pending.Count;
    public int ReconnectAttempts => attempt;
    public JsonObject Snapshot { get; private set; } = new();

    public event Action? SnapshotChanged, ConnectionChanged, WordStatusChanged;
    public bool HasCapability(string capability) => Array.Exists(HostCapabilities, c => string.Equals(c, capability, StringComparison.Ordinal));

    public void Reconnect()
    {
        Interlocked.Exchange(ref attempt, 0);
        Error = null;
        try { Volatile.Read(ref backoffWake)?.Cancel(); } catch { }
        try { socket?.Abort(); } catch { }
    }

    public async Task<JsonNode?> RequestAsync(string target, string type, JsonObject? payload = null, CancellationToken ct = default)
    {
        var started = DiagnosticLog.Now();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        deadline.CancelAfter(requestTimeout);
        var token = deadline.Token;
        if (!Connected)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            try { await ready.Task.WaitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new HachidoriException(Error ?? "Hachidori is not reachable. Is Anki open with the Hachidori Relay add-on, and is Hachidori sharing?"); }
        }

        var id = Interlocked.Increment(ref nextId);
        var op = $"hachidori-ffxiv-{id}";
        var message = payload?.DeepClone().AsObject() ?? new JsonObject();
        (message["target"], message["type"], message["requestId"]) = (target, type, op);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        using var reg = token.Register(() => { if (pending.TryRemove(id, out var r)) r.TrySetCanceled(token); });

        try
        {
            PerfTelemetry.Increment("relay.requests");
            await SendAsync(new JsonObject { ["kind"] = "request", ["id"] = id, ["message"] = message }.ToJsonString(), token).ConfigureAwait(false);
            var response = await tcs.Task.ConfigureAwait(false);
            if (response is JsonObject obj)
            {
                if (obj["ok"] is JsonValue okVal && okVal.TryGetValue<bool>(out var ok) && !ok) throw new HachidoriException(obj["error"]?.ToString() ?? "Hachidori reported an error.");
                if (obj["ok"] is null && JsonUtil.OptStr(obj["error"]) is { } errText) throw new HachidoriException(errText);
            }
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp($"relay.{type}", elapsed, ok: true);
            DiagnosticLog.Write("relay", $"{type}: reply received", DiagLevel.Debug, op, Math.Round(elapsed, 1));
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            RecordFailure("relay.timeouts", type, started, op, "response timed out");
            throw new HachidoriException("Hachidori did not reply in time. Try again; check the host before retrying an Anki save.");
        }
        catch (Exception ex) { RecordFailure("relay.errors", type, started, op, $"{ex.GetType().Name}: {ex.Message}"); throw; }
        finally { pending.TryRemove(id, out _); }
    }

    private static void RecordFailure(string counter, string type, long started, string op, string detail)
    {
        var elapsed = PerfTelemetry.ElapsedMs(started);
        PerfTelemetry.Increment(counter);
        PerfTelemetry.RecordOp($"relay.{type}", elapsed, ok: false);
        DiagnosticLog.Write("relay", $"{type}: {detail}", DiagLevel.Warn, op, Math.Round(elapsed, 1));
    }

    private async Task SendAsync(string text, CancellationToken ct)
    {
        var cur = socket ?? throw new HachidoriException("Hachidori is not reachable.");
        var bytes = Encoding.UTF8.GetBytes(text);
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try { await cur.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        finally { sendLock.Release(); }
    }

    private async Task RunAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            var ws = new ClientWebSocket();
            socket = ws;
            ws.Options.SetRequestHeader("Origin", NativeOrigin);
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                connectDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(address(), connectDeadline.Token).ConfigureAwait(false);
                await SendAsync(new JsonObject
                {
                    ["kind"] = "hello", ["protocol"] = ProtocolVersion, ["name"] = "Hachidori for FFXIV",
                    ["version"] = typeof(HachidoriLink).Assembly.GetName().Version?.ToString() ?? "0.1.0.0",
                    ["capabilities"] = new JsonArray(Array.ConvertAll(Capabilities, c => (JsonNode)JsonValue.Create(c)!)),
                }.ToJsonString(), lifetime.Token).ConfigureAwait(false);
                await ReceiveLoopAsync(ws, connectDeadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                DiagnosticLog.Write("relay", $"Connection: {ex.Message}");
                Error = ex is WebSocketException ? "Hachidori Relay is not running. Open Anki with the Hachidori Relay add-on." : ex.Message;
            }
            finally { OnDisconnected(ws); }

            var delay = Math.Min(10_000, 500 * (1 << Math.Min(Math.Max(0, Interlocked.Increment(ref attempt) - 1), 5)));
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            Volatile.Write(ref backoffWake, wake);
            try { await Task.Delay(delay, wake.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            finally { Interlocked.CompareExchange(ref backoffWake, null, wake); }
        }
    }

    private void OnDisconnected(ClientWebSocket ws)
    {
        if (socket == ws) socket = null;
        var wasConnected = Connected;
        if (Connected) Error ??= "Hachidori is not reachable.";
        Connected = false;
        if (ready.Task.IsCompleted) ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var key in pending.Keys) if (pending.TryRemove(key, out var tcs)) tcs.TrySetException(new HachidoriException("The linked Hachidori is not reachable."));
        ws.Dispose();
        if (wasConnected) ConnectionChanged?.Invoke();
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationTokenSource handshakeDeadline)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (ws.State == WebSocketState.Open && !lifetime.IsCancellationRequested)
        {
            var result = await ws.ReceiveAsync(buffer, handshakeDeadline.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (message.Length + result.Count > MaxFrameBytes)
            {
                Error = "Hachidori relay sent an oversized frame.";
                DiagnosticLog.Warn("relay", $"Aborted relay connection after frame exceeded {MaxFrameBytes} bytes.");
                ws.Abort();
                return;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            try
            {
                if (await HandleFrameAsync(ws, text).ConfigureAwait(false)) handshakeDeadline.CancelAfter(ByeCloseTimeout);
                else if (Connected) handshakeDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex) { logFrameError?.Invoke(ex); }
        }
    }

    private async Task<bool> HandleFrameAsync(ClientWebSocket ws, string text)
    {
        if (JsonNode.Parse(text) is not JsonObject frame) return false;
        switch (frame["kind"]?.GetValue<string>())
        {
            case "hello":
                var rawProto = frame["protocol"]?.ToString() ?? "<missing>";
                var peerProto = JsonUtil.Int(frame["protocol"], -1);
                var supported = MinProtocolVersion == MaxProtocolVersion ? $"v{MaxProtocolVersion}" : $"v{MinProtocolVersion}–v{MaxProtocolVersion}";
                var protoOk = peerProto >= MinProtocolVersion && peerProto <= MaxProtocolVersion;
                if (!protoOk || frame["snapshot"] is not JsonObject snapshot)
                {
                    var peerCaps = frame["capabilities"] is JsonArray rc ? string.Join(",", rc.Select(c => c?.ToString() ?? "")) : "";
                    DiagnosticLog.Milestone("relay", $"Handshake rejected: peerProtocol={rawProto}, supported={supported}, hasSnapshot={frame["snapshot"] is JsonObject}, host='{frame["name"]}' v{frame["version"]}, caps=[{peerCaps}]", DiagLevel.Warn);
                    Error = !protoOk
                        ? $"Unsupported Hachidori sharing handshake (host protocol {rawProto}, plugin supports {supported}). Update Hachidori or the plugin, or use Offline Mode."
                        : "Malformed Hachidori sharing handshake (missing snapshot). Update Hachidori and the relay.";
                    ws.Abort();
                    return false;
                }
                (PeerProtocolVersion, HostName, HostVersion, DictionaryCount) = (peerProto, frame["name"]?.ToString() ?? "", frame["version"]?.ToString() ?? "", JsonUtil.Int(frame["dictionaryCount"]));
                HostCapabilities = frame["capabilities"] is JsonArray caps ? caps.Select(c => c?.ToString() ?? "").ToArray() : [];
                DiagnosticLog.Milestone("relay", $"Host connected: protocol=v{peerProto}, version={HostVersion}, dictionaries={DictionaryCount}, capabilities={HostCapabilities.Length}");
                Snapshot = (JsonObject)snapshot.DeepClone();
                (Connected, Error, attempt) = (true, null, 0);
                ready.TrySetResult();
                ConnectionChanged?.Invoke(); SnapshotChanged?.Invoke(); WordStatusChanged?.Invoke();
                break;
            case "reply": if (pending.TryRemove(JsonUtil.Long(frame["id"], -1), out var tcs)) tcs.TrySetResult(frame["response"]?.DeepClone()); break;
            case "storage":
                if (frame["changes"] is JsonObject changes)
                {
                    var next = (JsonObject)Snapshot.DeepClone();
                    foreach (var (key, val) in changes)
                    {
                        var nv = val is JsonObject ch && (ch.ContainsKey("newValue") || ch.ContainsKey("oldValue")) ? ch["newValue"] : val;
                        if (nv is null) next.Remove(key); else next[key] = nv.DeepClone();
                    }
                    Snapshot = next; SnapshotChanged?.Invoke();
                }
                break;
            case "word-status": WordStatusChanged?.Invoke(); break;
            case "ping": await SendAsync("{\"kind\":\"pong\"}", lifetime.Token).ConfigureAwait(false); break;
            case "bye":
                Error = frame["reason"]?.ToString() is { Length: > 0 } reason ? reason : "Hachidori refused the connection.";
                DiagnosticLog.Write("relay", $"Host sent bye: {Error}");
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, lifetime.Token).ConfigureAwait(false);
                return true;
        }
        return false;
    }

    public void Dispose() { lifetime.Cancel(); try { socket?.Abort(); } catch { } }
}

public sealed class HachidoriException(string message) : Exception(message);
