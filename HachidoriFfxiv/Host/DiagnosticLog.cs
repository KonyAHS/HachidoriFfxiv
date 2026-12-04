using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Threading.Channels;

namespace HachidoriFfxiv;

internal enum DiagLevel { Debug, Info, Warn, Error }

/// <summary>Single diagnostic channel: in-memory rings, rotating JSONL session file, and rate-limited host log forwarding (Dalamud-free).</summary>
internal static partial class DiagnosticLog
{
    internal const int RingCapacity = 2000;
    private const int WarnErrorRingCapacity = 250, MilestoneCapacity = 100, FileGenerations = 4, MaxQueuedLines = 8192;
    private const long FileLimitBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ForwardCooldown = TimeSpan.FromSeconds(30);
    private static readonly string[] UserProfileDirs = ResolveUserProfileDirs();

    private static readonly object Gate = new(), FileGate = new();
    private static readonly Queue<Event> Events = new(), WarningsAndErrors = new(), Milestones = new();
    private static readonly Dictionary<string, CaughtStats> Caught = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> LastForwarded = new(StringComparer.Ordinal);
    private static readonly long[] LevelCounts = new long[4];
    private static readonly Dictionary<string, long> AreaCounts = new(StringComparer.Ordinal);
    private static readonly Channel<string> PendingLines = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueuedLines) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = false, SingleWriter = false });
    private static long totalRecorded, evictedEvents, fileBytes;
    private static StreamWriter? file;
    private static string? filePath;
    private static volatile bool sessionActive;
    private static int nextOp, writerStarted;
    private static JsonObject build = new();
    private static readonly JsonSerializerOptions LineJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions ExportJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    [GeneratedRegex(@"(?:https?|wss?)://[^\s""<>]+", RegexOptions.IgnoreCase)] private static partial Regex RedactUrlRegex();
    [GeneratedRegex(@"\b(Bearer|DeepL-Auth-Key)\s+[A-Za-z0-9._~+/=:-]{8,}", RegexOptions.IgnoreCase)] private static partial Regex RedactBearerRegex();
    [GeneratedRegex(@"\b(api[_-]?key|token|secret|authorization)\s*([:=])\s*""?[^\s""',;}{}]{6,}""?", RegexOptions.IgnoreCase)] private static partial Regex RedactKeyValueRegex();
    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_-]{12,}|AIza[A-Za-z0-9_-]{20,}|gsk_[A-Za-z0-9_-]{16,}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}:fx)\b")] private static partial Regex RedactProviderKeyRegex();
    [GeneratedRegex(@"\b(fail(ed|s|ure)?|errors?|exception|unavailable|could not|cannot|timed out|rejected|not detected|skipped a frame)\b", RegexOptions.IgnoreCase)] private static partial Regex WarningWordingRegex();

    public static Action<DiagLevel, string>? Forward { get; set; }
    public static string? SessionFile => filePath;

    private readonly record struct Event(DateTime Utc, DiagLevel Level, string Area, string Message, string? Op, double? Ms);

    private sealed class CaughtStats(string area, string type, string frame, string[] stack, string context, DateTime firstUtc)
    {
        public string Area { get; } = area; public string Type { get; } = type; public string Frame { get; } = frame;
        public string[] Stack { get; } = stack; public string Context { get; } = context; public DateTime FirstUtc { get; } = firstUtc;
        public DateTime LastUtc = firstUtc; public int Count; public string LastMessage = ""; public string? InnerType, InnerMessage;
    }

    private static string[] ResolveUserProfileDirs()
    {
        var dirs = new List<string>(4);
        void Add(string? raw) { var t = raw?.Trim().TrimEnd('\\', '/'); if (t is { Length: > 3 } && !dirs.Contains(t, StringComparer.OrdinalIgnoreCase)) dirs.Add(t); }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); } catch { }
        try { var p = PlatformInfo.Current; if (p.IsWine) { Add(p.HostHomeWindows); Add(p.HostHomePosix); Add(p.HostHomeWindows?.Replace('\\', '/')); } } catch { }
        dirs.Sort((a, b) => b.Length.CompareTo(a.Length));
        return dirs.ToArray();
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var safe = text;
        if (safe.Contains("://", StringComparison.Ordinal))
            safe = RedactUrlRegex().Replace(safe, "<url>");
        if (safe.Contains("bearer", StringComparison.OrdinalIgnoreCase) || safe.Contains("deepl-auth-key", StringComparison.OrdinalIgnoreCase))
            safe = RedactBearerRegex().Replace(safe, "$1 <redacted>");
        if (safe.IndexOfAny(':', '=') >= 0 && (safe.Contains("key", StringComparison.OrdinalIgnoreCase) || safe.Contains("token", StringComparison.OrdinalIgnoreCase) || safe.Contains("secret", StringComparison.OrdinalIgnoreCase) || safe.Contains("authorization", StringComparison.OrdinalIgnoreCase)))
            safe = RedactKeyValueRegex().Replace(safe, "$1$2<redacted>");
        if (safe.Contains("sk-", StringComparison.Ordinal) || safe.Contains("AIza", StringComparison.Ordinal) || safe.Contains("gsk_", StringComparison.Ordinal) || safe.Contains(":fx", StringComparison.Ordinal))
            safe = RedactProviderKeyRegex().Replace(safe, "<redacted>");
        for (var i = 0; i < UserProfileDirs.Length; i++)
        {
            var home = UserProfileDirs[i];
            if (safe.Contains(home, StringComparison.OrdinalIgnoreCase))
                safe = safe.Replace(home, "<user>", StringComparison.OrdinalIgnoreCase);
        }
        return safe;
    }

    public static void Write(string area, string message) => Write(area, message, WarningWordingRegex().IsMatch(message) ? DiagLevel.Warn : DiagLevel.Info);

    public static void Write(string area, string message, DiagLevel level, string? op = null, double? ms = null)
    {
        var safe = Redact(message);
        if (safe.Length > 2000) safe = safe[..2000];
        var e = new Event(DateTime.UtcNow, level, area, safe, op, ms);
        lock (Gate)
        {
            totalRecorded++;
            if ((uint)level < (uint)LevelCounts.Length) LevelCounts[(int)level]++;
            if (AreaCounts.TryGetValue(area, out var ac)) AreaCounts[area] = ac + 1;
            else if (AreaCounts.Count < 128) AreaCounts[area] = 1;
            evictedEvents += EnqueueBounded(Events, e, RingCapacity);
            if (level >= DiagLevel.Warn) EnqueueBounded(WarningsAndErrors, e, WarnErrorRingCapacity);
        }
        Persist(e);
        if (level >= DiagLevel.Warn) ForwardOnce(e);
    }

    public static void Warn(string area, string message, string? op = null) => Write(area, message, DiagLevel.Warn, op);
    public static void Milestone(string area, string message, DiagLevel level = DiagLevel.Info) { Write(area, message, level); lock (Gate) EnqueueBounded(Milestones, new Event(DateTime.UtcNow, level, area, Redact(message), null, null), MilestoneCapacity); }

    public static void Fault(string area, Exception ex, string context, DiagLevel level = DiagLevel.Warn)
    {
        var (hash, frame, stack) = FingerprintDetailed(ex);
        var (key, now) = ($"{area}|{hash}", DateTime.UtcNow);
        int count;
        lock (Gate)
        {
            if (!Caught.TryGetValue(key, out var stats)) Caught[key] = stats = new CaughtStats(area, ex.GetType().FullName ?? ex.GetType().Name, frame, stack, context, now);
            count = ++stats.Count; stats.LastUtc = now; stats.LastMessage = ex.Message;
            if (ex.InnerException is { } inner) (stats.InnerType, stats.InnerMessage) = (inner.GetType().FullName ?? inner.GetType().Name, inner.Message);
        }
        if (count == 1 || IsPowerOfTen(count))
            Write(area, $"{context}: {ex.GetType().Name} [{hash}] at {frame}: {ex.Message}{(count > 1 ? $" (seen {count}x)" : "")}", level);
    }

    public static void CaptureUnobservedTasks(bool enabled) { TaskScheduler.UnobservedTaskException -= OnUnobservedTask; if (enabled) TaskScheduler.UnobservedTaskException += OnUnobservedTask; }

    private static void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        foreach (var inner in args.Exception.Flatten().InnerExceptions)
            if (inner.ToString().Contains("HachidoriFfxiv.", StringComparison.Ordinal)) Fault("task", inner, "Unobserved task exception", DiagLevel.Error);
    }

    public static string NewOp(string prefix) => $"{prefix}-{Interlocked.Increment(ref nextOp):x}";
    public static long Now() => Stopwatch.GetTimestamp();
    public static double MsSince(long start) => Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1);

    public static void StartSession(string directory, JsonObject buildStamp)
    {
        lock (Gate) build = (JsonObject)buildStamp.DeepClone();
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "hachidori-diag.jsonl");
            lock (FileGate)
            {
                DrainPendingLocked();
                file?.Dispose();
                while (PendingLines.Reader.TryRead(out _)) { }
                filePath = path;
                OpenFile();
                WriteLine(new JsonObject { ["t"] = DateTime.UtcNow.ToString("O"), ["session"] = buildStamp.DeepClone() }.ToJsonString(LineJson));
                file!.Flush();
                sessionActive = true;
            }
            EnsureWriterStarted();
        }
        catch (Exception ex) { lock (FileGate) { sessionActive = false; file = null; filePath = null; } Write("diag", $"Persistent log unavailable: {ex.Message}", DiagLevel.Warn); }
        Event[] existing;
        lock (Gate) existing = Events.ToArray();
        for (var i = 0; i < existing.Length; i++) Persist(existing[i]);
    }

    public static void StopSession()
    {
        lock (FileGate)
        {
            sessionActive = false;
            DrainPendingLocked();
            file?.Dispose();
            file = null;
            filePath = null;
        }
    }

    public static void FlushSession()
    {
        lock (FileGate) DrainPendingLocked();
    }

    public static string Export(string directory, JsonObject context)
    {
        Directory.CreateDirectory(directory);
        FlushSession();
        var path = Path.Combine(directory, $"hachidori-ffxiv-debug-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json");
        var (performance, sessionLogFiles) = (PerfTelemetry.Snapshot(), ListSessionLogFiles(directory));
        lock (Gate)
        {
            var byArea = new JsonObject();
            foreach (var kv in AreaCounts.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal)) byArea[kv.Key] = kv.Value;

            var document = new JsonObject
            {
                ["schemaVersion"] = 2, ["createdUtc"] = DateTime.UtcNow.ToString("O"), ["pluginVersion"] = typeof(DiagnosticLog).Assembly.GetName().Version?.ToString(),
                ["build"] = build.DeepClone(), ["sessionLog"] = filePath is null ? null : Redact(filePath), ["sessionLogFiles"] = sessionLogFiles,
                ["context"] = context.DeepClone(), ["performance"] = performance,
                ["eventSummary"] = new JsonObject
                {
                    ["totalRecorded"] = totalRecorded, ["retainedInRing"] = Events.Count, ["ringCapacity"] = RingCapacity, ["evictedFromRing"] = evictedEvents, ["warningsAndErrorsRetained"] = WarningsAndErrors.Count,
                    ["byLevel"] = new JsonObject { ["debug"] = LevelCounts[(int)DiagLevel.Debug], ["info"] = LevelCounts[(int)DiagLevel.Info], ["warn"] = LevelCounts[(int)DiagLevel.Warn], ["error"] = LevelCounts[(int)DiagLevel.Error] },
                    ["byArea"] = byArea,
                },
                ["milestones"] = EventsToJson(Milestones), ["warningsAndErrors"] = EventsToJson(WarningsAndErrors),
                ["caughtExceptions"] = new JsonArray(Caught.Values.OrderByDescending(c => c.Count).Select(c =>
                {
                    var o = new JsonObject
                    {
                        ["area"] = c.Area, ["type"] = c.Type, ["frame"] = c.Frame, ["stack"] = new JsonArray(c.Stack.Select(f => (JsonNode?)f).ToArray()),
                        ["context"] = c.Context, ["count"] = c.Count, ["firstUtc"] = c.FirstUtc.ToString("O"), ["lastUtc"] = c.LastUtc.ToString("O"), ["lastMessage"] = Redact(c.LastMessage),
                    };
                    if (c.InnerType is not null) o["inner"] = new JsonObject { ["type"] = c.InnerType, ["message"] = Redact(c.InnerMessage) };
                    return (JsonNode?)o;
                }).ToArray()),
                ["events"] = EventsToJson(Events),
            };
            File.WriteAllText(path, document.ToJsonString(ExportJson));
        }
        return path;
    }

    private static int EnqueueBounded<T>(Queue<T> q, T item, int cap) { q.Enqueue(item); var ev = 0; while (q.Count > cap) { q.Dequeue(); ev++; } return ev; }
    private static JsonArray EventsToJson(IEnumerable<Event> items) => new(items.Select(e => (JsonNode?)ToJson(e)).ToArray());

    private static JsonArray ListSessionLogFiles(string directory)
    {
        var list = new JsonArray();
        try { foreach (var f in Directory.GetFiles(directory, "hachidori-diag*.jsonl").OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) { var info = new FileInfo(f); list.Add(new JsonObject { ["name"] = info.Name, ["bytes"] = info.Length, ["lastWriteUtc"] = info.LastWriteTimeUtc.ToString("O") }); } }
        catch { }
        return list;
    }

    internal static (string Hash, string Frame) Fingerprint(Exception ex) { var (h, f, _) = FingerprintDetailed(ex); return (h, f); }

    internal static (string Hash, string Frame, string[] Stack) FingerprintDetailed(Exception ex)
    {
        var frames = new StackTrace(ex, false).GetFrames().Select(f => f.GetMethod()).Where(m => m is not null).Select(m => $"{m!.DeclaringType?.Name}.{m.Name}").ToArray();
        var own = frames.FirstOrDefault(f => !f.StartsWith("<", StringComparison.Ordinal)) ?? frames.FirstOrDefault() ?? "(no stack)";
        var top = frames.Take(6).ToArray();
        return (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ex.GetType().FullName + "|" + string.Join("|", top))), 0, 4).ToLowerInvariant(), own, top);
    }

    private static bool IsPowerOfTen(int n) { while (n >= 10 && n % 10 == 0) n /= 10; return n == 1; }

    private static JsonObject ToJson(Event e)
    {
        var o = new JsonObject { ["t"] = e.Utc.ToString("O"), ["lvl"] = e.Level.ToString().ToLowerInvariant(), ["area"] = e.Area };
        if (e.Op is not null) o["op"] = e.Op;
        if (e.Ms is { } ms) o["ms"] = ms;
        o["msg"] = e.Message;
        return o;
    }

    private static void ForwardOnce(Event e)
    {
        if (Forward is not { } sink) return;
        var key = e.Area + "|" + (e.Message.Length > 80 ? e.Message[..80] : e.Message);
        lock (Gate) { if (LastForwarded.TryGetValue(key, out var last) && e.Utc - last < ForwardCooldown) return; if (LastForwarded.Count > 256) LastForwarded.Clear(); LastForwarded[key] = e.Utc; }
        try { sink(e.Level, $"[{e.Area}] {e.Message}"); } catch { }
    }

    private static void EnsureWriterStarted()
    {
        if (Interlocked.CompareExchange(ref writerStarted, 1, 0) != 0) return;
        _ = Task.Run(static async () =>
        {
            while (await PendingLines.Reader.WaitToReadAsync().ConfigureAwait(false))
                lock (FileGate) DrainPendingLocked();
        });
    }

    private static void Persist(Event e)
    {
        if (!sessionActive) return;
        PendingLines.Writer.TryWrite(ToJson(e).ToJsonString(LineJson));
    }

    private static void DrainPendingLocked()
    {
        if (file is null)
        {
            while (PendingLines.Reader.TryRead(out _)) { }
            return;
        }
        var wroteAny = false;
        try
        {
            while (PendingLines.Reader.TryRead(out var line))
            {
                if (fileBytes + line.Length > FileLimitBytes) Rotate();
                WriteLine(line);
                wroteAny = true;
            }
            if (wroteAny) file!.Flush();
        }
        catch
        {
            sessionActive = false;
            try { file?.Dispose(); } catch { }
            file = null;
        }
    }

    private static void WriteLine(string line) { file!.WriteLine(line); fileBytes += Encoding.UTF8.GetByteCount(line) + 2; }

    private static void OpenFile()
    {
        var stream = new FileStream(filePath!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fileBytes = stream.Length;
        file = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
    }

    private static void Rotate()
    {
        file?.Dispose();
        var stem = Path.Combine(Path.GetDirectoryName(filePath!)!, Path.GetFileNameWithoutExtension(filePath!));
        for (var i = FileGenerations - 1; i >= 1; i--) { var from = i == 1 ? filePath! : $"{stem}.{i - 1}.jsonl"; if (File.Exists(from)) File.Move(from, $"{stem}.{i}.jsonl", overwrite: true); }
        OpenFile();
    }
}
