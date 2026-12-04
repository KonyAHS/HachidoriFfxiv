using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace HachidoriFfxiv.Media;

/// <summary>A captured animation clip with its start timestamp, frames, and effective playback FPS.</summary>
public readonly record struct CapturedClip(long StartTicks, List<GifFrame> Frames, double Fps);

/// <summary>Whether a dialogue line has finished capturing for whole-line animations, and its optional stop timestamp.</summary>
public readonly record struct LineClipStopInfo(bool Ended, long? EndTicks);

/// <summary>
/// Pure memory and frame-rate budget helpers for whole-line animated clips.
/// Keeps RAM, encode time, and output size bounded even when dialogue lines stay open for 15–30 seconds.
/// </summary>
public static class ClipBudget
{
    /// <summary>Maximum raw RGBA memory held for a single whole-line clip (~192 MB).</summary>
    public const long MaxWholeLineClipBytes = 192L * 1024 * 1024;

    /// <summary>Maximum raw RGBA frames kept for a single whole-line clip (must remain even for clean 2x thinning).</summary>
    public const int MaxWholeLineClipFrames = 160;

    /// <summary>Minimum frame cap even at maximum capture width (must remain even).</summary>
    public const int MinWholeLineClipFrames = 24;

    /// <summary>Total raw RGBA byte cap across unencoded cached clips in whole-line mode (~320 MB).</summary>
    public const long MaxCachedRawClipBytes = 320L * 1024 * 1024;

    /// <summary>Settle margin after a voice line finishes before stopping whole-line capture.</summary>
    public const double VoiceEndSettleSeconds = 0.5;

    /// <summary>Clamps configured whole-line max duration to a safe range (5–30 s).</summary>
    public static int ClampMaxSeconds(int seconds) => Math.Clamp(seconds, 5, 30);

    /// <summary>
    /// Computes the even per-clip frame cap for the given capture resolution so a single clip never
    /// exceeds <see cref="MaxWholeLineClipBytes"/> or <see cref="MaxWholeLineClipFrames"/>.
    /// </summary>
    public static int MaxFramesFor(int width, int height)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        var frameBytes = (long)w * h * 4L;
        var byBytes = (int)Math.Min(int.MaxValue, MaxWholeLineClipBytes / Math.Max(1L, frameBytes));
        var clamped = Math.Clamp(byBytes, MinWholeLineClipFrames, MaxWholeLineClipFrames);
        // Keep even so halving indices (0, 2, 4, ...) aligns seamlessly with SampleIndex % (stride * 2) == 0.
        return clamped & ~1;
    }

    /// <summary>
    /// Computes real-time playback FPS from captured frame timestamps, falling back to
    /// <paramref name="fallbackFps"/> if the span is too short to measure reliably.
    /// </summary>
    public static double ComputeEffectiveFps(IReadOnlyList<(long Ticks, GifFrame Frame)> frames, long ticksPerSecond, double fallbackFps)
    {
        var safeFallback = double.IsFinite(fallbackFps) ? Math.Clamp(fallbackFps, 1.0, 30.0) : 12.0;
        if (frames.Count < 2 || ticksPerSecond <= 0)
            return safeFallback;

        var spanTicks = frames[^1].Ticks - frames[0].Ticks;
        if (spanTicks <= 0)
            return safeFallback;

        var durationSeconds = spanTicks / (double)ticksPerSecond;
        if (durationSeconds < 0.05)
            return safeFallback;

        var measured = (frames.Count - 1) / durationSeconds;
        return double.IsFinite(measured) ? Math.Clamp(measured, 1.0, 30.0) : safeFallback;
    }
}

/// <summary>
/// Accumulates frames for the single currently active dialogue line in whole-line animation mode.
/// When a long line exceeds the per-clip frame/RAM budget, it thins stored frames in place by 2x
/// and doubles its sampling stride so frame spacing stays uniform and RAM stays strictly bounded.
/// Not internally locked: callers synchronize access.
/// </summary>
public sealed class WholeLineClipRecorder
{
    private readonly long ticksPerSecond;
    private readonly List<(long Ticks, GifFrame Frame)> frames = new();
    private bool active;
    private long lineId;
    private long startTicks;
    private long maxEndTicks;
    private double nominalFps = 12.0;
    private int stride = 1;
    private int sampleIndex;

    public WholeLineClipRecorder(long ticksPerSecond = 0)
    {
        this.ticksPerSecond = ticksPerSecond > 0 ? ticksPerSecond : Stopwatch.Frequency;
    }

    public bool IsActive => active;
    public long ActiveLineId => active ? lineId : 0;
    public long ActiveStartTicks => active ? startTicks : 0;
    public int CurrentStride => stride;
    public int FrameCount => frames.Count;

    /// <summary>Begins recording a new line, finalizing any previously active line at <paramref name="startTicks"/>.</summary>
    public CapturedClip? StartLine(long lineId, long startTicks, int maxSeconds, int nominalFps)
    {
        CapturedClip? completed = null;
        if (active)
            completed = FinalizeInternal(endTicks: startTicks);

        this.active = true;
        this.lineId = lineId;
        this.startTicks = startTicks;
        this.maxEndTicks = startTicks + ticksPerSecond * ClipBudget.ClampMaxSeconds(maxSeconds);
        this.nominalFps = Math.Clamp(nominalFps, 2, 24);
        this.stride = 1;
        this.sampleIndex = 0;
        frames.Clear();
        return completed;
    }

    /// <summary>
    /// Adds a sampled frame to the active line. Returns a finalized clip if the line reached
    /// its configured max duration or <paramref name="stopInfo"/> reports it has ended.
    /// </summary>
    public CapturedClip? AddFrame(long ticks, GifFrame frame, LineClipStopInfo stopInfo)
    {
        if (!active)
            return null;

        // Ignore late async readbacks from before this line began.
        if (ticks < startTicks)
            return null;

        if (stopInfo.Ended)
        {
            if (stopInfo.EndTicks is null || ticks <= stopInfo.EndTicks.Value)
                AppendFrame(ticks, frame);
            return FinalizeInternal(stopInfo.EndTicks);
        }

        if (ticks >= maxEndTicks)
        {
            if (ticks <= maxEndTicks + (long)(ticksPerSecond / Math.Max(1.0, nominalFps)))
                AppendFrame(ticks, frame);
            return FinalizeInternal(maxEndTicks);
        }

        AppendFrame(ticks, frame);
        return null;
    }

    /// <summary>Checks whether the active line has ended or hit its max duration without waiting for the next frame.</summary>
    public CapturedClip? PollStop(long nowTicks, LineClipStopInfo stopInfo)
    {
        if (!active)
            return null;
        if (stopInfo.Ended)
            return FinalizeInternal(stopInfo.EndTicks);
        if (nowTicks >= maxEndTicks)
            return FinalizeInternal(maxEndTicks);
        return null;
    }

    /// <summary>Returns a non-destructive snapshot of the frames captured so far for <paramref name="targetLineId"/>.</summary>
    public CapturedClip? Snapshot(long targetLineId)
    {
        if (!active || lineId != targetLineId || frames.Count < 2)
            return null;
        return BuildClip(frames);
    }

    /// <summary>Copies the active frame references into <paramref name="seen"/> for deduplicated memory diagnostics.</summary>
    public void AccumulateUniqueStats(HashSet<GifFrame> seen, ref int count, ref long bytes)
    {
        if (!active)
            return;
        foreach (var (_, frame) in frames)
        {
            if (seen.Add(frame))
            {
                count++;
                bytes += frame.Rgba.Length;
            }
        }
    }

    public void Clear()
    {
        active = false;
        lineId = 0;
        startTicks = 0;
        maxEndTicks = 0;
        stride = 1;
        sampleIndex = 0;
        frames.Clear();
    }

    private void AppendFrame(long ticks, GifFrame frame)
    {
        // Flush on resolution change (GifWidth change or game window resize).
        if (frames.Count > 0)
        {
            var prev = frames[^1].Frame;
            if (prev.Width != frame.Width || prev.Height != frame.Height)
            {
                frames.Clear();
                stride = 1;
                sampleIndex = 0;
            }
        }

        var idx = sampleIndex++;
        if (idx % stride != 0)
            return;

        var maxFrames = ClipBudget.MaxFramesFor(frame.Width, frame.Height);
        if (frames.Count >= maxFrames)
        {
            ThinInPlace();
            stride *= 2;
            if (idx % stride != 0)
                return;
        }

        frames.Add((ticks, frame));
    }

    private void ThinInPlace()
    {
        var write = 0;
        for (var read = 0; read < frames.Count; read += 2)
            frames[write++] = frames[read];
        frames.RemoveRange(write, frames.Count - write);
    }

    private CapturedClip? FinalizeInternal(long? endTicks)
    {
        if (!active)
            return null;

        if (endTicks is { } limit)
        {
            while (frames.Count > 0 && frames[^1].Ticks > limit)
                frames.RemoveAt(frames.Count - 1);
        }

        CapturedClip? clip = frames.Count >= 2 ? BuildClip(frames) : null;
        Clear();
        return clip;
    }

    private CapturedClip BuildClip(List<(long Ticks, GifFrame Frame)> source)
    {
        var list = new List<GifFrame>(source.Count);
        foreach (var (_, f) in source)
            list.Add(f);
        var fps = ClipBudget.ComputeEffectiveFps(source, ticksPerSecond, nominalFps / Math.Max(1, stride));
        return new CapturedClip(startTicks, list, fps);
    }
}
