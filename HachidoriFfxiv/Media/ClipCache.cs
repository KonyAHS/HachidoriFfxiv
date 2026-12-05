namespace HachidoriFfxiv.Media;

/// <summary>Bounded LRU cache and concurrency-limited background encode pool for animated dialogue clips.</summary>
internal sealed class ClipCache(Configuration config, Func<string?> getFfmpegPath, CancellationToken lifetimeToken) : IDisposable
{
    private sealed class Entry
    {
        public required long Start { get; init; }
        public double CaptureFps { get; init; }
        public AnimationFormat EncodedFormat { get; set; }
        public bool IsEager { get; init; }
        public List<GifFrame>? RawFrames;
        public Task<(byte[] Data, string Ext, string? Note)>? Encoded { get; set; }
        public CancellationTokenSource? Cancel { get; set; }
        public long ApproximateBytes() => Encoded is { IsCompletedSuccessfully: true } ? Encoded.Result.Data.Length : Volatile.Read(ref RawFrames) is { Count: > 0 } raw ? raw.Sum(static f => (long)f.Rgba.Length) : 0;
    }

    private readonly LinkedList<Entry> clips = new();
    private readonly object encodeGate = new();
    private readonly Queue<TaskCompletionSource> encodeWaiters = new();
    private int activeEncodes;

    public bool HasClipAt(long startTicks) { lock (clips) return clips.Any(c => c.Start == startTicks); }
    public (int Clips, long ClipBytes) Stats() { lock (clips) return (clips.Count, clips.Sum(static c => c.ApproximateBytes())); }

    public (int Total, int Encoded, int Raw, int InFlight, long TotalBytes, long EncodedBytes, long RawBytes, int ActiveEncodes, int QueuedEncodes) QueueStats()
    {
        int total, encoded = 0, raw = 0, inFlight = 0, active, queued;
        long totalBytes = 0, encodedBytes = 0, rawBytes = 0;
        lock (clips)
        {
            total = clips.Count;
            foreach (var c in clips)
                if (c.Encoded is { IsCompletedSuccessfully: true }) { encoded++; var len = c.Encoded.Result.Data.Length; encodedBytes += len; totalBytes += len; }
                else
                {
                    if (c.Encoded is { IsCompleted: false }) inFlight++;
                    if (c.RawFrames is { Count: > 0 } rf) { raw++; var len = rf.Sum(static f => (long)f.Rgba.Length); rawBytes += len; totalBytes += len; }
                }
        }
        lock (encodeGate) (active, queued) = (activeEncodes, encodeWaiters.Count);
        return (total, encoded, raw, inFlight, totalBytes, encodedBytes, rawBytes, active, queued);
    }

    public void Clear() { lock (clips) { foreach (var c in clips) CancelEntry(c); clips.Clear(); } }

    public void ApplySettings()
    {
        var cap = config.CaptureGif ? Math.Clamp(config.MaxCachedClips, 0, 40) : 0;
        lock (clips)
        {
            if (!config.EagerEncodeClips)
                for (var n = clips.First; n is not null;) { var next = n.Next; if (n.Value.IsEager && n.Value.Encoded is { IsCompleted: false }) { CancelEntry(n.Value); clips.Remove(n); } n = next; }
            EvictToCapLocked(cap);
            TrimRawToBudgetLocked();
        }
        lock (encodeGate) WakeEncodeWaitersLocked();
    }

    public void Add(CapturedClip clip)
    {
        var cap = Math.Clamp(config.MaxCachedClips, 0, 40);
        if (cap <= 0 || clip.Frames.Count < 2) { clip.Release(); return; }
        var fps = double.IsFinite(clip.Fps) ? Math.Clamp(clip.Fps, 1.0, 30.0) : Math.Clamp(config.GifFps, 2, 24);
        var entry = new Entry { Start = clip.StartTicks, CaptureFps = fps, IsEager = config.EagerEncodeClips, RawFrames = clip.Frames };
        if (config.EagerEncodeClips) { PerfTelemetry.Increment("media.clips.queued_eager"); StartEncode(entry, clip.Frames, fps); }
        else PerfTelemetry.Increment("media.clips.cached_raw");

        lock (clips)
        {
            if (config.EagerEncodeClips)
            {
                int maxQueuedRaw = Math.Max(3, Math.Clamp(config.MaxConcurrentEncodes, 1, 4) + 2), queuedRaw = 0;
                for (var n = clips.Last; n is not null;)
                {
                    var prev = n.Previous;
                    if (Volatile.Read(ref n.Value.RawFrames) is not null && ++queuedRaw >= maxQueuedRaw) { PerfTelemetry.Increment("media.clips.evicted_raw"); CancelEntry(n.Value); clips.Remove(n); }
                    n = prev;
                }
            }
            clips.AddLast(entry);
            EvictToCapLocked(cap);
            TrimRawToBudgetLocked();
        }
    }

    public Task<(byte[] Data, string Ext, string? Note)>? TryGetEncodeTask(long startTicks)
    {
        lock (clips)
        {
            var entry = clips.FirstOrDefault(c => c.Start == startTicks);
            if (entry is null) return null;
            if (entry.Encoded is { IsFaulted: true } or { IsCanceled: true } || (entry.Encoded is { IsCompletedSuccessfully: true } && entry.EncodedFormat != config.AnimationFormat))
                entry.Encoded = null;
            if (entry.Encoded is null && Volatile.Read(ref entry.RawFrames) is { Count: >= 2 } raw)
                StartEncode(entry, raw, entry.CaptureFps > 0 ? entry.CaptureFps : Math.Clamp(config.GifFps, 2, 24));
            return entry.Encoded;
        }
    }

    private void StartEncode(Entry entry, List<GifFrame> raw, double fps)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        (entry.Cancel, entry.EncodedFormat) = (cts, config.AnimationFormat);
        for (var i = 0; i < raw.Count; i++) raw[i].Retain();
        entry.Encoded = Task.Run(async () =>
        {
            try { return await EncodeGatedAsync(raw, fps, cts.Token).ConfigureAwait(false); }
            finally
            {
                for (var i = 0; i < raw.Count; i++) raw[i].Release();
                ReleaseRawFrames(entry);
            }
        });
    }

    public async Task<(byte[] Data, string Ext, string? Note)> EncodeGatedAsync(IReadOnlyList<GifFrame> frames, double fps, CancellationToken ct)
    {
        TaskCompletionSource? waiter = null;
        lock (encodeGate)
        {
            ct.ThrowIfCancellationRequested();
            if (activeEncodes < Math.Clamp(config.MaxConcurrentEncodes, 1, 4)) activeEncodes++;
            else encodeWaiters.Enqueue(waiter = new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        if (waiter is not null) { using var reg = ct.Register(static s => ((TaskCompletionSource)s!).TrySetCanceled(), waiter); await waiter.Task.ConfigureAwait(false); }
        try { return await EncodeAsync(frames, fps, ct).ConfigureAwait(false); }
        finally { lock (encodeGate) { activeEncodes = Math.Max(0, activeEncodes - 1); WakeEncodeWaitersLocked(); } }
    }

    private async Task<(byte[] Data, string Ext, string? Note)> EncodeAsync(IReadOnlyList<GifFrame> frames, double fps, CancellationToken ct)
    {
        var started = DiagnosticLog.Now();
        var ffmpeg = config.AnimationFormat != AnimationFormat.Gif ? getFfmpegPath() : null;
        var clampedFps = double.IsFinite(fps) ? Math.Clamp(fps, 1.0, 30.0) : Math.Clamp(config.GifFps, 2, 24);
        try
        {
            var res = await AnimationEncoder.EncodeAsync(frames, clampedFps, config.AnimationFormat, ffmpeg, Math.Clamp(config.AvifCrf, 10, 55), Math.Clamp(config.WebpQuality, 30, 100), ct).ConfigureAwait(false);
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("media.clip_encode", elapsed, ok: true, bytes: res.Data.Length);
            PerfTelemetry.Increment("media.clips.encoded");
            DiagnosticLog.Write("media", $"Encoded {frames.Count} frames ({frames[0].Width}x{frames[0].Height} @ {clampedFps:0.#} fps) -> {res.Extension} ({res.Data.Length / 1024} KB){(res.Note is not null ? $"; note={res.Note}" : "")}", res.Note is not null ? DiagLevel.Warn : DiagLevel.Debug, ms: Math.Round(elapsed, 1));
            return res;
        }
        catch (OperationCanceledException) { throw; }
        catch { PerfTelemetry.RecordOp("media.clip_encode", PerfTelemetry.ElapsedMs(started), ok: false); PerfTelemetry.Increment("media.clips.failed"); throw; }
    }

    private void EvictToCapLocked(int cap) { while (clips.Count > cap) { var e = clips.First!.Value; clips.RemoveFirst(); CancelEntry(e); } }

    private void TrimRawToBudgetLocked()
    {
        if (!config.GifWholeLine || clips.Count <= 1) return;
        long totalRaw = clips.Where(static c => c.RawFrames is { Count: > 0 }).Sum(static c => c.RawFrames!.Sum(static f => (long)f.Rgba.Length));
        for (var n = clips.First; n is not null && n != clips.Last && totalRaw > ClipBudget.MaxCachedRawClipBytes;)
        {
            var next = n.Next;
            if (n.Value.RawFrames is { Count: > 0 } rf)
            {
                totalRaw -= rf.Sum(static f => (long)f.Rgba.Length);
                PerfTelemetry.Increment("media.clips.evicted_raw");
                CancelEntry(n.Value); clips.Remove(n);
            }
            n = next;
        }
    }

    private static void ReleaseRawFrames(Entry entry)
    {
        if (Interlocked.Exchange(ref entry.RawFrames, null) is not { } raw) return;
        for (var i = 0; i < raw.Count; i++) raw[i].Release();
    }

    private static void CancelEntry(Entry entry)
    {
        ReleaseRawFrames(entry);
        if (entry.Cancel is not { } cts) return;
        PerfTelemetry.Increment("media.clips.canceled");
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        if (entry.Encoded is { } encoded) _ = encoded.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        else cts.Dispose();
    }

    private void WakeEncodeWaitersLocked()
    {
        var limit = Math.Clamp(config.MaxConcurrentEncodes, 1, 4);
        while (activeEncodes < limit && encodeWaiters.Count > 0) if (encodeWaiters.Dequeue().TrySetResult()) activeEncodes++;
    }

    public void Dispose() => Clear();
}
