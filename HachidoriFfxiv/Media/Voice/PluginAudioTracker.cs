namespace HachidoriFfxiv.Media;

/// <summary>Tracks Stopwatch intervals when the plugin itself plays pronunciation audio to detect WASAPI loopback overlap.</summary>
public sealed class PluginAudioTracker(long? ticksPerSecond = null) : Audio.IAudioPlaybackObserver
{
    private const double LeadMarginSeconds = 0.10, TailMarginSeconds = 0.25, MaxOpenIntervalSeconds = 30.0, RetainWindowSeconds = 300.0;
    private sealed class Interval(long handle, long startTicks) { public long Handle { get; } = handle; public long StartTicks { get; } = startTicks; public long? EndTicks { get; set; } }

    private readonly object gate = new();
    private readonly long ticksPerSecond = ticksPerSecond is > 0 ? ticksPerSecond.Value : Stopwatch.Frequency;
    private readonly List<Interval> intervals = [];
    private long nextHandle, externalHandle;

    long Audio.IAudioPlaybackObserver.BeginPlayback() => BeginPlayback();
    void Audio.IAudioPlaybackObserver.EndPlayback(long handle) => EndPlayback(handle);

    public long BeginPlayback(long? nowTicks = null)
    {
        var now = nowTicks ?? Stopwatch.GetTimestamp();
        lock (gate) { var h = ++nextHandle; intervals.Add(new(h, now)); PruneLocked(now); return h; }
    }

    public void EndPlayback(long handle, long? nowTicks = null)
    {
        if (handle <= 0) return;
        var now = nowTicks ?? Stopwatch.GetTimestamp();
        lock (gate) { CloseHandleLocked(handle, now); PruneLocked(now); }
    }

    public void SetExternalPlaying(bool playing, long? nowTicks = null)
    {
        var now = nowTicks ?? Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (playing) { if (externalHandle != 0) return; intervals.Add(new(externalHandle = ++nextHandle, now)); }
            else if (externalHandle != 0) { CloseHandleLocked(externalHandle, now); externalHandle = 0; }
            else return;
            PruneLocked(now);
        }
    }

    private void CloseHandleLocked(long handle, long now)
    {
        var tail = (long)(TailMarginSeconds * ticksPerSecond);
        for (var i = intervals.Count - 1; i >= 0; i--)
            if (intervals[i].Handle == handle) { intervals[i].EndTicks ??= Math.Max(intervals[i].StartTicks, now) + tail; return; }
    }

    public bool Overlaps(long fromTicks, long toTicks, long? nowTicks = null)
    {
        if (toTicks <= fromTicks) return false;
        long now = nowTicks ?? Stopwatch.GetTimestamp(), lead = (long)(LeadMarginSeconds * ticksPerSecond), maxOpen = (long)(MaxOpenIntervalSeconds * ticksPerSecond), tail = (long)(TailMarginSeconds * ticksPerSecond);
        lock (gate)
        {
            for (var i = intervals.Count - 1; i >= 0; i--)
                if ((intervals[i].EndTicks ?? Math.Min(now + tail, intervals[i].StartTicks + maxOpen)) >= fromTicks && intervals[i].StartTicks - lead <= toTicks) return true;
            return false;
        }
    }

    public void MaskOverlappingSamples(float[] samples, long bufferStartTicks, int sampleRate, long? nowTicks = null)
    {
        if (samples.Length == 0 || sampleRate <= 0) return;
        long now = nowTicks ?? Stopwatch.GetTimestamp(), bufferEndTicks = bufferStartTicks + (long)(samples.Length * (double)ticksPerSecond / sampleRate);
        long lead = (long)(LeadMarginSeconds * ticksPerSecond), maxOpen = (long)(MaxOpenIntervalSeconds * ticksPerSecond), tail = (long)(TailMarginSeconds * ticksPerSecond);
        lock (gate)
            for (var i = intervals.Count - 1; i >= 0; i--)
            {
                long start = intervals[i].StartTicks - lead, end = intervals[i].EndTicks ?? Math.Min(now + tail, intervals[i].StartTicks + maxOpen);
                if (end <= bufferStartTicks || start >= bufferEndTicks) continue;
                int s0 = (int)Math.Clamp(Math.Floor((start - bufferStartTicks) * (double)sampleRate / ticksPerSecond), 0, samples.Length);
                int s1 = (int)Math.Clamp(Math.Ceiling((end - bufferStartTicks) * (double)sampleRate / ticksPerSecond), s0, samples.Length);
                if (s1 > s0) Array.Clear(samples, s0, s1 - s0);
            }
    }

    private void PruneLocked(long nowTicks)
    {
        long cutoff = nowTicks - (long)(RetainWindowSeconds * ticksPerSecond), maxOpen = (long)(MaxOpenIntervalSeconds * ticksPerSecond);
        for (var i = intervals.Count - 1; i >= 0; i--) if ((intervals[i].EndTicks ?? (intervals[i].StartTicks + maxOpen)) < cutoff) intervals.RemoveAt(i);
    }
}
