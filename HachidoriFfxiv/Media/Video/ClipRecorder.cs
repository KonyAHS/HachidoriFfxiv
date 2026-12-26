namespace HachidoriFfxiv.Media;

/// <summary>Bounded byte[] pool for animation frames to avoid Large Object Heap churn during continuous capture.</summary>
internal sealed class FrameBufferPool(int maxBuffers = 96)
{
    private readonly object gate = new();
    private readonly Stack<byte[]> buffers = new(maxBuffers);
    private int currentLength;

    public byte[] Rent(int length)
    {
        lock (gate)
        {
            if (currentLength != length)
            {
                buffers.Clear();
                currentLength = length;
            }
            if (buffers.Count > 0) return buffers.Pop();
        }
        return new byte[length];
    }

    public void Return(byte[] buffer)
    {
        if (buffer is null) return;
        lock (gate)
        {
            if (buffer.Length == currentLength && buffers.Count < maxBuffers) buffers.Push(buffer);
        }
    }

    public void Clear() { lock (gate) buffers.Clear(); }
    public (int Count, long Bytes) Stats() { lock (gate) return (buffers.Count, (long)buffers.Count * currentLength); }
}

public readonly record struct CapturedClip(long StartTicks, List<GifFrame> Frames, double Fps)
{
    internal void Retain() { foreach (var f in Frames) f.Retain(); }
    internal void Release() { foreach (var f in Frames) f.Release(); }
}
public readonly record struct LineClipStopInfo(bool Ended, long? EndTicks);

/// <summary>Memory and frame-rate budget helpers for whole-line animated clips.</summary>
public static class ClipBudget
{
    public const long MaxWholeLineClipBytes = 192L * 1024 * 1024, MaxCachedRawClipBytes = 96L * 1024 * 1024;
    public const int MaxWholeLineClipFrames = 160, MinWholeLineClipFrames = 24;
    public const double VoiceEndSettleSeconds = 0.5;

    public static int ClampMaxSeconds(int seconds) => Math.Clamp(seconds, 5, 30);

    /// <summary>Frame limit for uncompressed frames of this size.</summary>
    public static int MaxFramesFor(int width, int height) => MaxFramesFor((long)Math.Max(1, width) * Math.Max(1, height) * 4L);

    public static int MaxFramesFor(long frameBytes)
    {
        return Math.Clamp((int)Math.Min(int.MaxValue, MaxWholeLineClipBytes / Math.Max(1L, frameBytes)), MinWholeLineClipFrames, MaxWholeLineClipFrames) & ~1;
    }

    public static double ComputeEffectiveFps(IReadOnlyList<(long Ticks, GifFrame Frame)> frames, long ticksPerSecond, double fallbackFps)
    {
        var safe = double.IsFinite(fallbackFps) ? Math.Clamp(fallbackFps, 1.0, 30.0) : 12.0;
        if (frames.Count < 2 || ticksPerSecond <= 0) return safe;
        var dur = (frames[^1].Ticks - frames[0].Ticks) / (double)ticksPerSecond;
        return dur < 0.05 ? safe : (frames.Count - 1) / dur is var m && double.IsFinite(m) ? Math.Clamp(m, 1.0, 30.0) : safe;
    }
}

/// <summary>Accumulates frames for the active dialogue line in whole-line mode with 2x thinning on budget overflow.</summary>
public sealed class WholeLineClipRecorder(long ticksPerSecond = 0)
{
    private readonly long ticksPerSecond = ticksPerSecond > 0 ? ticksPerSecond : Stopwatch.Frequency;
    private readonly List<(long Ticks, GifFrame Frame)> frames = [];
    private bool active;
    private long lineId, startTicks, maxEndTicks;
    private double nominalFps = 12.0;
    private int stride = 1, sampleIndex;

    public bool IsActive => active;
    public long ActiveLineId => active ? lineId : 0;
    public long ActiveStartTicks => active ? startTicks : 0;
    public int CurrentStride => stride;
    public int FrameCount => frames.Count;

    public CapturedClip? StartLine(long lineId, long startTicks, int maxSeconds, int nominalFps)
    {
        var completed = active ? FinalizeInternal(startTicks) : null;
        ReleaseAllFrames();
        (active, this.lineId, this.startTicks) = (true, lineId, startTicks);
        maxEndTicks = startTicks + ticksPerSecond * ClipBudget.ClampMaxSeconds(maxSeconds);
        (this.nominalFps, stride, sampleIndex) = (Math.Clamp(nominalFps, 2, 24), 1, 0);
        return completed;
    }

    public CapturedClip? AddFrame(long ticks, GifFrame frame, LineClipStopInfo stopInfo)
    {
        if (!active || ticks < startTicks) return null;
        if (stopInfo.Ended) { if (stopInfo.EndTicks is null || ticks <= stopInfo.EndTicks.Value) AppendFrame(ticks, frame); return FinalizeInternal(stopInfo.EndTicks); }
        if (ticks >= maxEndTicks) { if (ticks <= maxEndTicks + (long)(ticksPerSecond / Math.Max(1.0, nominalFps))) AppendFrame(ticks, frame); return FinalizeInternal(maxEndTicks); }
        AppendFrame(ticks, frame);
        return null;
    }

    public CapturedClip? PollStop(long nowTicks, LineClipStopInfo stopInfo) =>
        !active ? null : stopInfo.Ended ? FinalizeInternal(stopInfo.EndTicks) : nowTicks >= maxEndTicks ? FinalizeInternal(maxEndTicks) : null;

    public CapturedClip? Snapshot(long targetLineId) => active && lineId == targetLineId && frames.Count >= 2 ? BuildClip(frames) : null;

    public void AccumulateUniqueStats(HashSet<GifFrame> seen, ref int count, ref long bytes)
    {
        if (active) foreach (var (_, f) in frames) if (seen.Add(f)) { count++; bytes += f.Data.Length; }
    }

    public void Clear() { ReleaseAllFrames(); (active, lineId, startTicks, maxEndTicks, stride, sampleIndex) = (false, 0, 0, 0, 1, 0); }

    private void ReleaseAllFrames()
    {
        for (var i = 0; i < frames.Count; i++) frames[i].Frame.Release();
        frames.Clear();
    }

    private void AppendFrame(long ticks, GifFrame frame)
    {
        if (frames.Count > 0 && (frames[^1].Frame.Width != frame.Width || frames[^1].Frame.Height != frame.Height)) { ReleaseAllFrames(); stride = 1; sampleIndex = 0; }
        var idx = sampleIndex++;
        if (idx % stride != 0) return;
        if (frames.Count >= ClipBudget.MaxFramesFor(frame.Data.Length))
        {
            var write = 0;
            for (var read = 0; read < frames.Count; read++)
            {
                if ((read & 1) == 0) frames[write++] = frames[read];
                else frames[read].Frame.Release();
            }
            frames.RemoveRange(write, frames.Count - write);
            stride *= 2;
            if (idx % stride != 0) return;
        }
        frame.Retain();
        frames.Add((ticks, frame));
    }

    private CapturedClip? FinalizeInternal(long? endTicks)
    {
        if (!active) return null;
        if (endTicks is { } limit)
            while (frames.Count > 0 && frames[^1].Ticks > limit) { frames[^1].Frame.Release(); frames.RemoveAt(frames.Count - 1); }
        CapturedClip? clip = frames.Count >= 2 ? BuildClip(frames) : null;
        Clear();
        return clip;
    }

    private CapturedClip BuildClip(List<(long Ticks, GifFrame Frame)> src)
    {
        var list = new List<GifFrame>(src.Count);
        for (var i = 0; i < src.Count; i++) { src[i].Frame.Retain(); list.Add(src[i].Frame); }
        return new(startTicks, list, ClipBudget.ComputeEffectiveFps(src, ticksPerSecond, nominalFps / Math.Max(1, stride)));
    }
}
