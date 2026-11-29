using System;
using System.Diagnostics;

namespace HachidoriFfxiv.Media;

/// <summary>
/// The last minutes of the game's sound as mono float samples, addressed by an absolute sample
/// index on a clock shared with <see cref="Stopwatch"/>. Windows delivers no packets while the
/// game is silent, so gaps are filled with silence from each packet's timestamp.
/// </summary>
public sealed class AudioRing
{
    private readonly object gate = new();
    private readonly float[] samples;
    private long written;      // absolute index one past the newest sample
    private long origin = -1;  // Stopwatch ticks of absolute sample 0

    public AudioRing(int sampleRate, double seconds)
    {
        SampleRate = sampleRate;
        samples = new float[Math.Max(sampleRate, (int)(sampleRate * seconds))];
    }

    public int SampleRate { get; }
    public int Capacity => samples.Length;

    /// <summary>The absolute sample index of a <see cref="Stopwatch"/> timestamp.</summary>
    public long IndexAt(long stopwatchTicks)
    {
        lock (gate)
        {
            if (origin < 0)
                return 0;
            return (long)Math.Round((stopwatchTicks - origin) * (double)SampleRate / Stopwatch.Frequency);
        }
    }

    /// <summary>Stores a packet that started playing at <paramref name="stopwatchTicks"/>.</summary>
    public void Write(ReadOnlySpan<float> packet, long stopwatchTicks)
    {
        lock (gate)
        {
            if (origin < 0)
                origin = stopwatchTicks;
            var start = (long)Math.Round((stopwatchTicks - origin) * (double)SampleRate / Stopwatch.Frequency);
            // Timestamps jitter by a few ms; only a real gap (over 20 ms) is filled with silence.
            if (start < written || start - written < SampleRate / 50)
                start = written;

            var cap = samples.Length;
            var gap = start - written;
            if (gap > 0)
            {
                if (gap >= cap)
                {
                    // A long silent period (e.g. AFK / muted) overwrites the whole ring at most once.
                    Array.Clear(samples, 0, cap);
                }
                else
                {
                    var pos = (int)(written % cap);
                    var first = (int)Math.Min(gap, cap - pos);
                    Array.Clear(samples, pos, first);
                    var rem = (int)gap - first;
                    if (rem > 0)
                        Array.Clear(samples, 0, rem);
                }
            }

            var len = packet.Length;
            if (len > 0)
            {
                ReadOnlySpan<float> src = packet;
                var writeStart = start;
                if (len >= cap)
                {
                    // Packet alone exceeds ring capacity: only the trailing cap samples survive.
                    src = packet.Slice(len - cap, cap);
                    writeStart = start + len - cap;
                }
                var pos = (int)(writeStart % cap);
                var first = Math.Min(src.Length, cap - pos);
                src.Slice(0, first).CopyTo(samples.AsSpan(pos, first));
                var rem = src.Length - first;
                if (rem > 0)
                    src.Slice(first, rem).CopyTo(samples.AsSpan(0, rem));
            }

            written = start + len;
        }
    }

    /// <summary>Copies [from, to) in absolute samples; anything not recorded (too old, or not yet) is silence.</summary>
    public float[] Read(long from, long to)
    {
        if (to <= from)
            return [];
        var result = new float[to - from];
        lock (gate)
        {
            var cap = samples.Length;
            var oldest = Math.Max(0, written - cap);
            var copyFrom = Math.Max(from, oldest);
            var copyTo = Math.Min(to, written);
            var count = (int)(copyTo - copyFrom);
            if (count > 0)
            {
                var dstOffset = (int)(copyFrom - from);
                var srcPos = (int)(copyFrom % cap);
                var first = Math.Min(count, cap - srcPos);
                samples.AsSpan(srcPos, first).CopyTo(result.AsSpan(dstOffset, first));
                var rem = count - first;
                if (rem > 0)
                    samples.AsSpan(0, rem).CopyTo(result.AsSpan(dstOffset + first, rem));
            }
        }

        return result;
    }

    public long Written
    {
        get
        {
            lock (gate)
                return written;
        }
    }
}
