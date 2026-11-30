using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text.Json.Nodes;
using System.Threading;

namespace HachidoriFfxiv;

/// <summary>
/// Lightweight, zero-allocation-on-hot-path performance telemetry for exported debug logs.
/// Collects main-thread frame timings, slow-frame hitches (with GC Gen0/1/2 correlation),
/// async operation latency percentiles, monotonic counters, and process/GC/ThreadPool/WebView2
/// runtime health. Dalamud-free so regression checks compile and verify it directly.
/// </summary>
internal static class PerfTelemetry
{
    public const double SlowFrameThresholdMs = 4.0;
    private const int SampleWindow = 256;
    private const int SlowFrameCapacity = 64;
    private const int MaxDynamicBuckets = 128;

    private static readonly DateTime StartedUtc = DateTime.UtcNow;

    // Pre-allocated frame timing buckets: zero dictionary lookups or heap allocations on every game frame.
    private static readonly TimingSeries DrawTotal = new();
    private static readonly TimingSeries DrawMedia = new();
    private static readonly TimingSeries DrawBlur = new();
    private static readonly TimingSeries DrawHover = new();
    private static readonly TimingSeries DrawGamepad = new();
    private static readonly TimingSeries DrawWindows = new();
    private static readonly TimingSeries DrawPopups = new();
    private static readonly TimingSeries UpdateTextCapture = new();
    private static readonly TimingSeries UpdateNativeHover = new();

    private static readonly ConcurrentDictionary<string, TimingSeries> ExtraUpdates = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, TimingSeries> Operations = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, CounterCell> Counters = new(StringComparer.Ordinal);

    private static readonly object SlowGate = new();
    private static readonly SlowFrame[] SlowRing = new SlowFrame[SlowFrameCapacity];
    private static int slowHead;
    private static int slowCount;
    private static long totalSlowFrames;

    private static long drawGen0Frames;
    private static long drawGen1Frames;
    private static long drawGen2Frames;

    private sealed class CounterCell
    {
        public long Value;
    }

    private readonly record struct SlowFrame(
        DateTime Utc,
        string Phase,
        double TotalMs,
        double MediaMs,
        double BlurMs,
        double HoverMs,
        double GamepadMs,
        double WindowsMs,
        double PopupsMs,
        int Gen0Delta,
        int Gen1Delta,
        int Gen2Delta);

    private sealed class TimingSeries
    {
        private readonly object gate = new();
        private readonly double[] samples = new double[SampleWindow];
        private int sampleCursor;
        private int sampleCount;
        private long count;
        private long errors;
        private double sumMs;
        private double minMs = double.PositiveInfinity;
        private double maxMs;
        private double lastMs;
        private long over2Ms;
        private long over4Ms;
        private long over8Ms;
        private long over16Ms;
        private long totalBytes;
        private DateTime lastUtc;

        public long Count
        {
            get { lock (gate) return count; }
        }

        public void Record(double ms, bool ok = true, long bytes = 0, bool trackTimestamp = false)
        {
            if (ms < 0 || !double.IsFinite(ms)) ms = 0;
            lock (gate)
            {
                count++;
                if (!ok) errors++;
                sumMs += ms;
                if (ms < minMs) minMs = ms;
                if (ms > maxMs) maxMs = ms;
                lastMs = ms;
                if (ms >= 2.0) over2Ms++;
                if (ms >= 4.0) over4Ms++;
                if (ms >= 8.0) over8Ms++;
                if (ms >= 16.0) over16Ms++;
                if (bytes > 0) totalBytes += bytes;
                samples[sampleCursor] = ms;
                sampleCursor = (sampleCursor + 1) & (SampleWindow - 1);
                if (sampleCount < SampleWindow) sampleCount++;
                if (trackTimestamp) lastUtc = DateTime.UtcNow;
            }
        }

        public void Reset()
        {
            lock (gate)
            {
                Array.Clear(samples, 0, samples.Length);
                sampleCursor = 0;
                sampleCount = 0;
                count = 0;
                errors = 0;
                sumMs = 0;
                minMs = double.PositiveInfinity;
                maxMs = 0;
                lastMs = 0;
                over2Ms = 0;
                over4Ms = 0;
                over8Ms = 0;
                over16Ms = 0;
                totalBytes = 0;
                lastUtc = default;
            }
        }

        public JsonObject ToJson(bool includeHitchBuckets = false)
        {
            double[] copy;
            long c, err, o2, o4, o8, o16, bytes;
            double sum, min, max, last;
            DateTime ts;
            lock (gate)
            {
                c = count;
                err = errors;
                sum = sumMs;
                min = double.IsPositiveInfinity(minMs) ? 0 : minMs;
                max = maxMs;
                last = lastMs;
                o2 = over2Ms;
                o4 = over4Ms;
                o8 = over8Ms;
                o16 = over16Ms;
                bytes = totalBytes;
                ts = lastUtc;
                copy = new double[sampleCount];
                Array.Copy(samples, copy, sampleCount);
            }

            Array.Sort(copy);
            var obj = new JsonObject
            {
                ["count"] = c,
                ["avgMs"] = c > 0 ? Round2(sum / c) : 0,
                ["p50Ms"] = Round2(Percentile(copy, 0.50)),
                ["p95Ms"] = Round2(Percentile(copy, 0.95)),
                ["p99Ms"] = Round2(Percentile(copy, 0.99)),
                ["minMs"] = Round2(min),
                ["maxMs"] = Round2(max),
                ["lastMs"] = Round2(last),
                ["totalMs"] = Round1(sum),
            };
            if (err > 0) obj["errors"] = err;
            if (bytes > 0) obj["totalBytes"] = bytes;
            if (includeHitchBuckets)
            {
                obj["over2ms"] = o2;
                obj["over4ms"] = o4;
                obj["over8ms"] = o8;
                obj["over16ms"] = o16;
            }
            if (ts != default) obj["lastUtc"] = ts.ToString("O");
            return obj;
        }
    }

    public static double ElapsedMs(long startTicks) =>
        Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;

    public static void RecordDrawFrame(
        double totalMs,
        double mediaMs,
        double blurMs,
        double hoverMs,
        double gamepadMs,
        double windowsMs,
        double popupsMs,
        int gen0Delta,
        int gen1Delta,
        int gen2Delta)
    {
        DrawTotal.Record(totalMs);
        DrawMedia.Record(mediaMs);
        DrawBlur.Record(blurMs);
        DrawHover.Record(hoverMs);
        DrawGamepad.Record(gamepadMs);
        DrawWindows.Record(windowsMs);
        DrawPopups.Record(popupsMs);

        if (gen0Delta > 0) Interlocked.Increment(ref drawGen0Frames);
        if (gen1Delta > 0) Interlocked.Increment(ref drawGen1Frames);
        if (gen2Delta > 0) Interlocked.Increment(ref drawGen2Frames);

        if (totalMs >= SlowFrameThresholdMs || gen2Delta > 0)
        {
            RecordSlowFrame(new SlowFrame(
                DateTime.UtcNow, "draw", totalMs, mediaMs, blurMs, hoverMs, gamepadMs, windowsMs, popupsMs,
                gen0Delta, gen1Delta, gen2Delta));
        }
    }

    public static void RecordUpdate(string scope, double ms, int gen0Delta = 0, int gen1Delta = 0, int gen2Delta = 0)
    {
        TimingSeries? series = scope switch
        {
            "textCapture.update" => UpdateTextCapture,
            "nativeHover.update" => UpdateNativeHover,
            _ => GetOrAddSeries(ExtraUpdates, scope),
        };
        series?.Record(ms);

        if (ms >= SlowFrameThresholdMs || gen2Delta > 0)
        {
            RecordSlowFrame(new SlowFrame(
                DateTime.UtcNow, scope, ms, 0, 0, 0, 0, 0, 0,
                gen0Delta, gen1Delta, gen2Delta));
        }
    }

    public static void RecordOp(string name, double ms, bool ok = true, long bytes = 0)
    {
        var series = GetOrAddSeries(Operations, name);
        series?.Record(ms, ok, bytes, trackTimestamp: true);
    }

    public static void Increment(string name, long delta = 1)
    {
        if (string.IsNullOrEmpty(name) || delta == 0) return;
        if (!Counters.TryGetValue(name, out var cell))
        {
            if (Counters.Count >= MaxDynamicBuckets) return;
            cell = Counters.GetOrAdd(name, static _ => new CounterCell());
        }
        Interlocked.Add(ref cell.Value, delta);
    }

    public static long GetCounter(string name) =>
        Counters.TryGetValue(name, out var cell) ? Interlocked.Read(ref cell.Value) : 0;

    private static TimingSeries? GetOrAddSeries(ConcurrentDictionary<string, TimingSeries> map, string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (map.TryGetValue(name, out var existing)) return existing;
        if (map.Count >= MaxDynamicBuckets) return null;
        return map.GetOrAdd(name, static _ => new TimingSeries());
    }

    private static void RecordSlowFrame(SlowFrame frame)
    {
        lock (SlowGate)
        {
            totalSlowFrames++;
            SlowRing[slowHead] = frame;
            slowHead = (slowHead + 1) % SlowFrameCapacity;
            if (slowCount < SlowFrameCapacity) slowCount++;
        }
    }

    /// <summary>Builds the full performance telemetry snapshot (runtime, frames, slow frames, operations, counters).</summary>
    public static JsonObject Snapshot()
    {
        var updates = new JsonObject();
        if (UpdateTextCapture.Count > 0) updates["textCapture.update"] = UpdateTextCapture.ToJson(includeHitchBuckets: true);
        if (UpdateNativeHover.Count > 0) updates["nativeHover.update"] = UpdateNativeHover.ToJson(includeHitchBuckets: true);
        foreach (var kv in ExtraUpdates.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (kv.Value.Count > 0) updates[kv.Key] = kv.Value.ToJson(includeHitchBuckets: true);
        }

        var drawPhases = new JsonObject();
        if (DrawMedia.Count > 0) drawPhases["media"] = DrawMedia.ToJson();
        if (DrawBlur.Count > 0) drawPhases["voicedBlur"] = DrawBlur.ToJson();
        if (DrawHover.Count > 0) drawPhases["nativeHover"] = DrawHover.ToJson();
        if (DrawGamepad.Count > 0) drawPhases["gamepad"] = DrawGamepad.ToJson();
        if (DrawWindows.Count > 0) drawPhases["windows"] = DrawWindows.ToJson();
        if (DrawPopups.Count > 0) drawPhases["popups"] = DrawPopups.ToJson();

        var slowFrames = new JsonArray();
        long slowTotal;
        lock (SlowGate)
        {
            slowTotal = totalSlowFrames;
            var start = slowCount < SlowFrameCapacity ? 0 : slowHead;
            for (var i = 0; i < slowCount; i++)
            {
                var f = SlowRing[(start + i) % SlowFrameCapacity];
                var item = new JsonObject
                {
                    ["t"] = f.Utc.ToString("O"),
                    ["phase"] = f.Phase,
                    ["totalMs"] = Round2(f.TotalMs),
                };
                if (f.Phase == "draw")
                {
                    item["mediaMs"] = Round2(f.MediaMs);
                    item["blurMs"] = Round2(f.BlurMs);
                    item["hoverMs"] = Round2(f.HoverMs);
                    item["gamepadMs"] = Round2(f.GamepadMs);
                    item["windowsMs"] = Round2(f.WindowsMs);
                    item["popupsMs"] = Round2(f.PopupsMs);
                }
                if (f.Gen0Delta > 0 || f.Gen1Delta > 0 || f.Gen2Delta > 0)
                {
                    item["gcDelta"] = new JsonObject
                    {
                        ["gen0"] = f.Gen0Delta,
                        ["gen1"] = f.Gen1Delta,
                        ["gen2"] = f.Gen2Delta,
                    };
                }
                slowFrames.Add(item);
            }
        }

        var ops = new JsonObject();
        foreach (var kv in Operations.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (kv.Value.Count > 0) ops[kv.Key] = kv.Value.ToJson();
        }

        var counters = new JsonObject();
        foreach (var kv in Counters.OrderBy(k => k.Key, StringComparer.Ordinal))
            counters[kv.Key] = Interlocked.Read(ref kv.Value.Value);

        return new JsonObject
        {
            ["sessionUptimeSeconds"] = Round1((DateTime.UtcNow - StartedUtc).TotalSeconds),
            ["slowFrameThresholdMs"] = SlowFrameThresholdMs,
            ["runtime"] = CaptureRuntimeSnapshot(),
            ["frames"] = new JsonObject
            {
                ["draw"] = DrawTotal.ToJson(includeHitchBuckets: true),
                ["drawPhases"] = drawPhases,
                ["updates"] = updates,
                ["gcDuringDraw"] = new JsonObject
                {
                    ["gen0Frames"] = Interlocked.Read(ref drawGen0Frames),
                    ["gen1Frames"] = Interlocked.Read(ref drawGen1Frames),
                    ["gen2Frames"] = Interlocked.Read(ref drawGen2Frames),
                },
                ["slowFrameCount"] = slowTotal,
                ["slowFrames"] = slowFrames,
            },
            ["operations"] = ops,
            ["counters"] = counters,
        };
    }

    internal static JsonObject CaptureRuntimeSnapshot()
    {
        var procObj = new JsonObject();
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            procObj["pid"] = proc.Id;
            procObj["workingSetMb"] = BytesToMb(proc.WorkingSet64);
            procObj["peakWorkingSetMb"] = BytesToMb(proc.PeakWorkingSet64);
            procObj["privateMb"] = BytesToMb(proc.PrivateMemorySize64);
            procObj["pagedMb"] = BytesToMb(proc.PagedMemorySize64);
            procObj["threads"] = proc.Threads.Count;
            procObj["handles"] = proc.HandleCount;
            procObj["cpuTotalSeconds"] = Round2(proc.TotalProcessorTime.TotalSeconds);
            procObj["cpuUserSeconds"] = Round2(proc.UserProcessorTime.TotalSeconds);
            procObj["cpuPrivilegedSeconds"] = Round2(proc.PrivilegedProcessorTime.TotalSeconds);
            try { procObj["processUptimeSeconds"] = Round1((DateTime.UtcNow - proc.StartTime.ToUniversalTime()).TotalSeconds); }
            catch { /* best effort */ }
        }
        catch (Exception ex)
        {
            procObj["error"] = ex.GetType().Name;
        }

        var gcInfo = GC.GetGCMemoryInfo();
        var gens = new JsonArray();
        var genNames = new[] { "gen0", "gen1", "gen2", "loh", "poh" };
        var genSpan = gcInfo.GenerationInfo;
        for (var i = 0; i < genSpan.Length; i++)
        {
            var g = genSpan[i];
            gens.Add(new JsonObject
            {
                ["name"] = i < genNames.Length ? genNames[i] : $"gen{i}",
                ["sizeAfterMb"] = BytesToMb(g.SizeAfterBytes),
                ["fragmentationAfterMb"] = BytesToMb(g.FragmentationAfterBytes),
                ["sizeBeforeMb"] = BytesToMb(g.SizeBeforeBytes),
            });
        }

        var gcObj = new JsonObject
        {
            ["managedHeapMb"] = BytesToMb(GC.GetTotalMemory(false)),
            ["heapSizeMb"] = BytesToMb(gcInfo.HeapSizeBytes),
            ["totalCommittedMb"] = BytesToMb(gcInfo.TotalCommittedBytes),
            ["fragmentedMb"] = BytesToMb(gcInfo.FragmentedBytes),
            ["totalAllocatedMb"] = BytesToMb(GC.GetTotalAllocatedBytes(false)),
            ["pauseTimePercent"] = Round2(gcInfo.PauseTimePercentage),
            ["memoryLoadMb"] = BytesToMb(gcInfo.MemoryLoadBytes),
            ["highMemoryLoadThresholdMb"] = BytesToMb(gcInfo.HighMemoryLoadThresholdBytes),
            ["totalAvailableMemoryMb"] = BytesToMb(gcInfo.TotalAvailableMemoryBytes),
            ["isServerGc"] = GCSettings.IsServerGC,
            ["latencyMode"] = GCSettings.LatencyMode.ToString(),
            ["gen0Collections"] = GC.CollectionCount(0),
            ["gen1Collections"] = GC.CollectionCount(1),
            ["gen2Collections"] = GC.CollectionCount(2),
            ["lastGcIndex"] = gcInfo.Index,
            ["lastGcGeneration"] = gcInfo.Generation,
            ["lastGcCompacted"] = gcInfo.Compacted,
            ["lastGcConcurrent"] = gcInfo.Concurrent,
            ["generations"] = gens,
        };

        ThreadPool.GetAvailableThreads(out var availWorker, out var availIo);
        ThreadPool.GetMaxThreads(out var maxWorker, out var maxIo);
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        var tpObj = new JsonObject
        {
            ["threadCount"] = ThreadPool.ThreadCount,
            ["pendingWorkItems"] = ThreadPool.PendingWorkItemCount,
            ["completedWorkItems"] = ThreadPool.CompletedWorkItemCount,
            ["workerActive"] = maxWorker - availWorker,
            ["workerMin"] = minWorker,
            ["workerMax"] = maxWorker,
            ["ioActive"] = maxIo - availIo,
            ["ioMin"] = minIo,
            ["ioMax"] = maxIo,
        };

        var hwObj = new JsonObject
        {
            ["processorCount"] = Environment.ProcessorCount,
            ["osArchitecture"] = RuntimeInformation.OSArchitecture.ToString(),
            ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["framework"] = RuntimeInformation.FrameworkDescription,
            ["avx2"] = Avx2.IsSupported,
            ["ssse3"] = Ssse3.IsSupported,
            ["sse2"] = Sse2.IsSupported,
        };

        var runtime = new JsonObject
        {
            ["process"] = procObj,
            ["gc"] = gcObj,
            ["threadPool"] = tpObj,
            ["hardware"] = hwObj,
        };

        if (PlatformInfo.Current.SupportsWebView2Overlay)
            runtime["webView2Processes"] = CaptureWebView2Processes();

        return runtime;
    }

    private static JsonObject CaptureWebView2Processes()
    {
        var count = 0;
        long workingSet = 0;
        long privateBytes = 0;
        try
        {
            var procs = Process.GetProcessesByName("msedgewebview2");
            foreach (var p in procs)
            {
                try
                {
                    count++;
                    workingSet += p.WorkingSet64;
                    privateBytes += p.PrivateMemorySize64;
                }
                catch { /* process exited or inaccessible */ }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            return new JsonObject { ["error"] = ex.GetType().Name };
        }

        return new JsonObject
        {
            ["count"] = count,
            ["workingSetMb"] = BytesToMb(workingSet),
            ["privateMb"] = BytesToMb(privateBytes),
        };
    }

    internal static void Reset()
    {
        DrawTotal.Reset();
        DrawMedia.Reset();
        DrawBlur.Reset();
        DrawHover.Reset();
        DrawGamepad.Reset();
        DrawWindows.Reset();
        DrawPopups.Reset();
        UpdateTextCapture.Reset();
        UpdateNativeHover.Reset();
        ExtraUpdates.Clear();
        Operations.Clear();
        Counters.Clear();
        Interlocked.Exchange(ref drawGen0Frames, 0);
        Interlocked.Exchange(ref drawGen1Frames, 0);
        Interlocked.Exchange(ref drawGen2Frames, 0);
        lock (SlowGate)
        {
            Array.Clear(SlowRing, 0, SlowRing.Length);
            slowHead = 0;
            slowCount = 0;
            totalSlowFrames = 0;
        }
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var pos = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static double BytesToMb(long bytes) => Math.Round(bytes / (1024.0 * 1024.0), 2);
    private static double Round1(double value) => Math.Round(value, 1);
    private static double Round2(double value) => Math.Round(value, 2);
}
