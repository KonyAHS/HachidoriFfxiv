using System.Runtime;
using System.Runtime.Intrinsics.X86;

namespace HachidoriFfxiv;

/// <summary>Zero-allocation-on-hot-path performance telemetry for exported debug logs (Dalamud-free).</summary>
internal static class PerfTelemetry
{
    public const double SlowFrameThresholdMs = 4.0;
    private const int SampleWindow = 256, SlowFrameCapacity = 64, MaxDynamicBuckets = 128;

    private enum Slot { DrawTotal, DrawMedia, DrawBlur, DrawHover, DrawGamepad, DrawWindows, DrawPopups, UpdateTextCapture, UpdateNativeHover }

    private static readonly DateTime StartedUtc = DateTime.UtcNow;
    private static readonly TimingSeries[] Slots = Enumerable.Range(0, 9).Select(_ => new TimingSeries()).ToArray();
    private static readonly (Slot Slot, string Name)[] DrawPhaseNames = [(Slot.DrawMedia, "media"), (Slot.DrawBlur, "voicedBlur"), (Slot.DrawHover, "nativeHover"), (Slot.DrawGamepad, "gamepad"), (Slot.DrawWindows, "windows"), (Slot.DrawPopups, "popups")];
    private static readonly (Slot Slot, string Name)[] UpdateSlotNames = [(Slot.UpdateTextCapture, "textCapture.update"), (Slot.UpdateNativeHover, "nativeHover.update")];
    private static readonly ConcurrentDictionary<string, TimingSeries> ExtraUpdates = new(StringComparer.Ordinal), Operations = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, CounterCell> Counters = new(StringComparer.Ordinal);
    private static readonly object DrawGate = new(), SlowGate = new();
    private static readonly SlowFrame[] SlowRing = new SlowFrame[SlowFrameCapacity];
    private static int slowHead, slowCount;
    private static long totalSlowFrames, drawGen0Frames, drawGen1Frames, drawGen2Frames;

    private sealed class CounterCell { public long Value; }
    private readonly record struct SlowFrame(DateTime Utc, string Phase, double TotalMs, double MediaMs, double BlurMs, double HoverMs, double GamepadMs, double WindowsMs, double PopupsMs, int Gen0Delta, int Gen1Delta, int Gen2Delta);

    private sealed class TimingSeries
    {
        private readonly object gate = new();
        private readonly double[] samples = new double[SampleWindow];
        private int sampleCursor, sampleCount;
        private long count, errors, over2Ms, over4Ms, over8Ms, over16Ms, totalBytes;
        private double sumMs, minMs = double.PositiveInfinity, maxMs, lastMs;
        private DateTime lastUtc;

        public long Count { get { lock (gate) return count; } }
        public long CountUnlocked => count;

        public void Record(double ms, bool ok = true, long bytes = 0, bool trackTimestamp = false)
        {
            if (ms < 0 || !double.IsFinite(ms)) ms = 0;
            lock (gate) RecordUnlocked(ms, ok, bytes, trackTimestamp);
        }

        public void RecordUnlocked(double ms, bool ok = true, long bytes = 0, bool trackTimestamp = false)
        {
            if (ms < 0 || !double.IsFinite(ms)) ms = 0;
            count++; if (!ok) errors++; sumMs += ms;
            if (ms < minMs) minMs = ms; if (ms > maxMs) maxMs = ms; lastMs = ms;
            if (ms >= 2.0) over2Ms++; if (ms >= 4.0) over4Ms++; if (ms >= 8.0) over8Ms++; if (ms >= 16.0) over16Ms++;
            if (bytes > 0) totalBytes += bytes;
            samples[sampleCursor] = ms; sampleCursor = (sampleCursor + 1) & (SampleWindow - 1);
            if (sampleCount < SampleWindow) sampleCount++;
            if (trackTimestamp) lastUtc = DateTime.UtcNow;
        }

        public void Reset() { lock (gate) ResetUnlocked(); }

        public void ResetUnlocked()
        {
            Array.Clear(samples); sampleCursor = sampleCount = 0;
            count = errors = over2Ms = over4Ms = over8Ms = over16Ms = totalBytes = 0;
            sumMs = maxMs = lastMs = 0; minMs = double.PositiveInfinity; lastUtc = default;
        }

        public JsonObject ToJson(bool includeHitchBuckets = false)
        {
            double[] copy; long c, err, o2, o4, o8, o16, bytes; double sum, min, max, last; DateTime ts;
            lock (gate)
            {
                (c, err, sum, min, max, last) = (count, errors, sumMs, double.IsPositiveInfinity(minMs) ? 0 : minMs, maxMs, lastMs);
                (o2, o4, o8, o16, bytes, ts) = (over2Ms, over4Ms, over8Ms, over16Ms, totalBytes, lastUtc);
                copy = samples[..sampleCount];
            }
            return FormatJson(copy, c, err, o2, o4, o8, o16, bytes, sum, min, max, last, ts, includeHitchBuckets);
        }

        public JsonObject ToJsonUnlocked(bool includeHitchBuckets = false) =>
            FormatJson(samples[..sampleCount], count, errors, over2Ms, over4Ms, over8Ms, over16Ms, totalBytes,
                sumMs, double.IsPositiveInfinity(minMs) ? 0 : minMs, maxMs, lastMs, lastUtc, includeHitchBuckets);

        private static JsonObject FormatJson(double[] copy, long c, long err, long o2, long o4, long o8, long o16, long bytes, double sum, double min, double max, double last, DateTime ts, bool includeHitchBuckets)
        {
            Array.Sort(copy);
            var obj = new JsonObject
            {
                ["count"] = c, ["avgMs"] = c > 0 ? R2(sum / c) : 0, ["p50Ms"] = R2(Percentile(copy, 0.50)), ["p95Ms"] = R2(Percentile(copy, 0.95)), ["p99Ms"] = R2(Percentile(copy, 0.99)),
                ["minMs"] = R2(min), ["maxMs"] = R2(max), ["lastMs"] = R2(last), ["totalMs"] = R1(sum),
            };
            if (err > 0) obj["errors"] = err;
            if (bytes > 0) obj["totalBytes"] = bytes;
            if (includeHitchBuckets) (obj["over2ms"], obj["over4ms"], obj["over8ms"], obj["over16ms"]) = (o2, o4, o8, o16);
            if (ts != default) obj["lastUtc"] = ts.ToString("O");
            return obj;
        }
    }

    public static double ElapsedMs(long startTicks) => Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;

    public static void RecordDrawFrame(double totalMs, double mediaMs, double blurMs, double hoverMs, double gamepadMs, double windowsMs, double popupsMs, int gen0Delta, int gen1Delta, int gen2Delta)
    {
        lock (DrawGate)
        {
            Slots[(int)Slot.DrawTotal].RecordUnlocked(totalMs);
            Slots[(int)Slot.DrawMedia].RecordUnlocked(mediaMs);
            Slots[(int)Slot.DrawBlur].RecordUnlocked(blurMs);
            Slots[(int)Slot.DrawHover].RecordUnlocked(hoverMs);
            Slots[(int)Slot.DrawGamepad].RecordUnlocked(gamepadMs);
            Slots[(int)Slot.DrawWindows].RecordUnlocked(windowsMs);
            Slots[(int)Slot.DrawPopups].RecordUnlocked(popupsMs);
            if (gen0Delta > 0) drawGen0Frames++;
            if (gen1Delta > 0) drawGen1Frames++;
            if (gen2Delta > 0) drawGen2Frames++;
        }
        if (totalMs >= SlowFrameThresholdMs || gen2Delta > 0) RecordSlowFrame(new(DateTime.UtcNow, "draw", totalMs, mediaMs, blurMs, hoverMs, gamepadMs, windowsMs, popupsMs, gen0Delta, gen1Delta, gen2Delta));
    }

    public static void RecordUpdate(string scope, double ms, int gen0Delta = 0, int gen1Delta = 0, int gen2Delta = 0)
    {
        var series = scope switch { "textCapture.update" => Slots[(int)Slot.UpdateTextCapture], "nativeHover.update" => Slots[(int)Slot.UpdateNativeHover], _ => GetOrAddSeries(ExtraUpdates, scope) };
        series?.Record(ms);
        if (ms >= SlowFrameThresholdMs || gen2Delta > 0) RecordSlowFrame(new(DateTime.UtcNow, scope, ms, 0, 0, 0, 0, 0, 0, gen0Delta, gen1Delta, gen2Delta));
    }

    public static void RecordOp(string name, double ms, bool ok = true, long bytes = 0) => GetOrAddSeries(Operations, name)?.Record(ms, ok, bytes, trackTimestamp: true);
    public static long GetCounter(string name) => Counters.TryGetValue(name, out var cell) ? Interlocked.Read(ref cell.Value) : 0;

    public static void Increment(string name, long delta = 1)
    {
        if (string.IsNullOrEmpty(name) || delta == 0) return;
        if (!Counters.TryGetValue(name, out var cell)) { if (Counters.Count >= MaxDynamicBuckets) return; cell = Counters.GetOrAdd(name, static _ => new CounterCell()); }
        Interlocked.Add(ref cell.Value, delta);
    }

    private static TimingSeries? GetOrAddSeries(ConcurrentDictionary<string, TimingSeries> map, string name) =>
        string.IsNullOrEmpty(name) ? null : map.TryGetValue(name, out var existing) ? existing : map.Count >= MaxDynamicBuckets ? null : map.GetOrAdd(name, static _ => new TimingSeries());

    private static void RecordSlowFrame(SlowFrame frame)
    {
        lock (SlowGate) { totalSlowFrames++; SlowRing[slowHead] = frame; slowHead = (slowHead + 1) % SlowFrameCapacity; if (slowCount < SlowFrameCapacity) slowCount++; }
    }

    public static JsonObject Snapshot()
    {
        var (updates, drawPhases, ops, counters, slowFrames) = (new JsonObject(), new JsonObject(), new JsonObject(), new JsonObject(), new JsonArray());
        foreach (var (slot, name) in UpdateSlotNames) if (Slots[(int)slot].Count > 0) updates[name] = Slots[(int)slot].ToJson(true);
        foreach (var kv in ExtraUpdates.OrderBy(k => k.Key, StringComparer.Ordinal)) if (kv.Value.Count > 0) updates[kv.Key] = kv.Value.ToJson(true);
        JsonObject drawTotal;
        long g0Frames, g1Frames, g2Frames;
        lock (DrawGate)
        {
            drawTotal = Slots[(int)Slot.DrawTotal].ToJsonUnlocked(true);
            foreach (var (slot, name) in DrawPhaseNames) if (Slots[(int)slot].CountUnlocked > 0) drawPhases[name] = Slots[(int)slot].ToJsonUnlocked();
            (g0Frames, g1Frames, g2Frames) = (drawGen0Frames, drawGen1Frames, drawGen2Frames);
        }

        long slowTotal;
        lock (SlowGate)
        {
            slowTotal = totalSlowFrames;
            var start = slowCount < SlowFrameCapacity ? 0 : slowHead;
            for (var i = 0; i < slowCount; i++)
            {
                var f = SlowRing[(start + i) % SlowFrameCapacity];
                var item = new JsonObject { ["t"] = f.Utc.ToString("O"), ["phase"] = f.Phase, ["totalMs"] = R2(f.TotalMs) };
                if (f.Phase == "draw") (item["mediaMs"], item["blurMs"], item["hoverMs"], item["gamepadMs"], item["windowsMs"], item["popupsMs"]) = (R2(f.MediaMs), R2(f.BlurMs), R2(f.HoverMs), R2(f.GamepadMs), R2(f.WindowsMs), R2(f.PopupsMs));
                if (f.Gen0Delta > 0 || f.Gen1Delta > 0 || f.Gen2Delta > 0) item["gcDelta"] = new JsonObject { ["gen0"] = f.Gen0Delta, ["gen1"] = f.Gen1Delta, ["gen2"] = f.Gen2Delta };
                slowFrames.Add(item);
            }
        }

        foreach (var kv in Operations.OrderBy(k => k.Key, StringComparer.Ordinal)) if (kv.Value.Count > 0) ops[kv.Key] = kv.Value.ToJson();
        foreach (var kv in Counters.OrderBy(k => k.Key, StringComparer.Ordinal)) counters[kv.Key] = Interlocked.Read(ref kv.Value.Value);

        return new JsonObject
        {
            ["sessionUptimeSeconds"] = R1((DateTime.UtcNow - StartedUtc).TotalSeconds), ["slowFrameThresholdMs"] = SlowFrameThresholdMs, ["runtime"] = CaptureRuntimeSnapshot(),
            ["frames"] = new JsonObject
            {
                ["draw"] = drawTotal, ["drawPhases"] = drawPhases, ["updates"] = updates,
                ["gcDuringDraw"] = new JsonObject { ["gen0Frames"] = g0Frames, ["gen1Frames"] = g1Frames, ["gen2Frames"] = g2Frames },
                ["slowFrameCount"] = slowTotal, ["slowFrames"] = slowFrames,
            },
            ["operations"] = ops, ["counters"] = counters,
        };
    }

    internal static JsonObject CaptureRuntimeSnapshot()
    {
        JsonNode procNode;
        try
        {
            using var p = Process.GetCurrentProcess();
            p.Refresh();
            double? uptime = null; try { uptime = R1((DateTime.UtcNow - p.StartTime.ToUniversalTime()).TotalSeconds); } catch { }
            var procObj = (JsonObject)JsonSerializer.SerializeToNode(new { pid = p.Id, workingSetMb = Mb(p.WorkingSet64), peakWorkingSetMb = Mb(p.PeakWorkingSet64), privateMb = Mb(p.PrivateMemorySize64), pagedMb = Mb(p.PagedMemorySize64), threads = p.Threads.Count, handles = p.HandleCount, cpuTotalSeconds = R2(p.TotalProcessorTime.TotalSeconds), cpuUserSeconds = R2(p.UserProcessorTime.TotalSeconds), cpuPrivilegedSeconds = R2(p.PrivilegedProcessorTime.TotalSeconds) })!;
            if (uptime is { } u) procObj["processUptimeSeconds"] = u;
            procNode = procObj;
        }
        catch (Exception ex) { procNode = new JsonObject { ["error"] = ex.GetType().Name }; }

        var gc = GC.GetGCMemoryInfo();
        string[] genNames = ["gen0", "gen1", "gen2", "loh", "poh"];
        var gens = Enumerable.Range(0, gc.GenerationInfo.Length).Select(i => new { name = i < genNames.Length ? genNames[i] : $"gen{i}", sizeAfterMb = Mb(gc.GenerationInfo[i].SizeAfterBytes), fragmentationAfterMb = Mb(gc.GenerationInfo[i].FragmentationAfterBytes), sizeBeforeMb = Mb(gc.GenerationInfo[i].SizeBeforeBytes) }).ToArray();
        ThreadPool.GetAvailableThreads(out var availW, out var availIo); ThreadPool.GetMaxThreads(out var maxW, out var maxIo); ThreadPool.GetMinThreads(out var minW, out var minIo);

        var runtime = new JsonObject
        {
            ["process"] = procNode,
            ["gc"] = JsonSerializer.SerializeToNode(new { managedHeapMb = Mb(GC.GetTotalMemory(false)), heapSizeMb = Mb(gc.HeapSizeBytes), totalCommittedMb = Mb(gc.TotalCommittedBytes), fragmentedMb = Mb(gc.FragmentedBytes), totalAllocatedMb = Mb(GC.GetTotalAllocatedBytes(false)), pauseTimePercent = R2(gc.PauseTimePercentage), memoryLoadMb = Mb(gc.MemoryLoadBytes), highMemoryLoadThresholdMb = Mb(gc.HighMemoryLoadThresholdBytes), totalAvailableMemoryMb = Mb(gc.TotalAvailableMemoryBytes), isServerGc = GCSettings.IsServerGC, latencyMode = GCSettings.LatencyMode.ToString(), gen0Collections = GC.CollectionCount(0), gen1Collections = GC.CollectionCount(1), gen2Collections = GC.CollectionCount(2), lastGcIndex = gc.Index, lastGcGeneration = gc.Generation, lastGcCompacted = gc.Compacted, lastGcConcurrent = gc.Concurrent, generations = gens }),
            ["threadPool"] = JsonSerializer.SerializeToNode(new { threadCount = ThreadPool.ThreadCount, pendingWorkItems = ThreadPool.PendingWorkItemCount, completedWorkItems = ThreadPool.CompletedWorkItemCount, workerActive = maxW - availW, workerMin = minW, workerMax = maxW, ioActive = maxIo - availIo, ioMin = minIo, ioMax = maxIo }),
            ["hardware"] = JsonSerializer.SerializeToNode(new { processorCount = Environment.ProcessorCount, osArchitecture = RuntimeInformation.OSArchitecture.ToString(), processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(), framework = RuntimeInformation.FrameworkDescription, avx2 = Avx2.IsSupported, ssse3 = Ssse3.IsSupported, sse2 = Sse2.IsSupported }),
        };
        if (PlatformInfo.Current.SupportsWebView2Overlay) runtime["webView2Processes"] = CaptureWebView2Processes();
        return runtime;
    }

    /// <summary>The browser processes behind the popup. Other programs run WebView2 too, so they cannot be found by name.</summary>
    internal static IReadOnlyList<int> PopupProcesses { get; set; } = [];

    private static JsonObject CaptureWebView2Processes()
    {
        int count = 0; long ws = 0, priv = 0;
        foreach (var id in PopupProcesses)
            try { using var p = Process.GetProcessById(id); count++; ws += p.WorkingSet64; priv += p.PrivateMemorySize64; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        return new JsonObject { ["count"] = count, ["workingSetMb"] = Mb(ws), ["privateMb"] = Mb(priv) };
    }

    internal static void Reset()
    {
        lock (DrawGate)
        {
            for (var i = 0; i <= (int)Slot.DrawPopups; i++) Slots[i].ResetUnlocked();
            drawGen0Frames = drawGen1Frames = drawGen2Frames = 0;
        }
        Slots[(int)Slot.UpdateTextCapture].Reset();
        Slots[(int)Slot.UpdateNativeHover].Reset();
        ExtraUpdates.Clear(); Operations.Clear(); Counters.Clear();
        lock (SlowGate) { Array.Clear(SlowRing); slowHead = slowCount = 0; totalSlowFrames = 0; }
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var pos = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static double Mb(long bytes) => Math.Round(bytes / (1024.0 * 1024.0), 2);
    private static double R1(double v) => Math.Round(v, 1);
    private static double R2(double v) => Math.Round(v, 2);
}
