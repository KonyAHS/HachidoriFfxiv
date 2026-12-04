using NAudio.Wave;

namespace HachidoriFfxiv.Audio;

/// <summary>Minimal winmm.dll waveOut player for short pronunciation clips when WASAPI fails.</summary>
internal sealed class WinMmWaveOut : IDisposable
{
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;

    private readonly nint handle;
    private readonly GCHandle pcmPin;
    private readonly GCHandle headerPin;
    private readonly AutoResetEvent doneEvent;
    private readonly Thread watcher;
    private readonly Action? onFinished;
    private int disposed;

    private WinMmWaveOut(nint handle, GCHandle pcmPin, GCHandle headerPin, AutoResetEvent doneEvent, Action<string>? onError, Action? onFinished)
    {
        (this.handle, this.pcmPin, this.headerPin, this.doneEvent, this.onFinished) = (handle, pcmPin, headerPin, doneEvent, onFinished);
        watcher = new Thread(() =>
        {
            try
            {
                while (Volatile.Read(ref disposed) == 0)
                {
                    doneEvent.WaitOne(100);
                    if (Volatile.Read(ref disposed) != 0 || (Marshal.PtrToStructure<WaveHdr>(headerPin.AddrOfPinnedObject()).DwFlags & WhdrDone) != 0)
                        break;
                }
            }
            catch (Exception ex) { if (Volatile.Read(ref disposed) == 0) onError?.Invoke(ex.Message); }
            finally { Dispose(); }
        }) { IsBackground = true, Name = "Hachidori WinMM Audio" };
        watcher.Start();
    }

    public static WinMmWaveOut Start(ISampleProvider source, Action<string>? onError = null, Action? onFinished = null)
    {
        var channels = Math.Clamp(source.WaveFormat.Channels, 1, 2);
        var sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
        var pcm = ReadPcm16(source, channels);
        if (pcm.Length == 0) throw new InvalidDataException("Audio clip contained no playable samples.");

        var fmt = new WaveFormatEx { FormatTag = 1, Channels = (ushort)channels, SamplesPerSec = sampleRate, BitsPerSample = 16, BlockAlign = (ushort)(channels * 2), AvgBytesPerSec = sampleRate * channels * 2 };
        var doneEvent = new AutoResetEvent(false);
        var mm = waveOutOpen(out var handle, WaveMapper, ref fmt, doneEvent.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
        if (mm != 0 || handle == 0) { doneEvent.Dispose(); throw new InvalidOperationException($"waveOutOpen failed (MMRESULT {mm})."); }

        var pcmPin = GCHandle.Alloc(pcm, GCHandleType.Pinned);
        var headerPin = GCHandle.Alloc(new WaveHdr { LpData = pcmPin.AddrOfPinnedObject(), DwBufferLength = (uint)pcm.Length }, GCHandleType.Pinned);
        try
        {
            var hdrSize = (uint)Marshal.SizeOf<WaveHdr>();
            if ((mm = waveOutPrepareHeader(handle, headerPin.AddrOfPinnedObject(), hdrSize)) != 0)
                throw new InvalidOperationException($"waveOutPrepareHeader failed (MMRESULT {mm}).");
            if ((mm = waveOutWrite(handle, headerPin.AddrOfPinnedObject(), hdrSize)) != 0)
                throw new InvalidOperationException($"waveOutWrite failed (MMRESULT {mm}).");
            return new WinMmWaveOut(handle, pcmPin, headerPin, doneEvent, onError, onFinished);
        }
        catch
        {
            try { waveOutReset(handle); } catch { }
            try { waveOutUnprepareHeader(handle, headerPin.AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>()); } catch { }
            try { waveOutClose(handle); } catch { }
            if (headerPin.IsAllocated) headerPin.Free();
            if (pcmPin.IsAllocated) pcmPin.Free();
            doneEvent.Dispose();
            throw;
        }
    }

    internal static byte[] ReadPcm16(ISampleProvider source, int maxChannels)
    {
        var srcChannels = Math.Max(1, source.WaveFormat.Channels);
        var buf = new float[4096 * srcChannels];
        using var ms = new MemoryStream();
        const long maxBytes = 48000L * 2 * 2 * 120;
        int read;
        while ((read = source.Read(buf, 0, buf.Length)) > 0 && ms.Length < maxBytes)
        {
            for (var f = 0; f < read / srcChannels; f++)
            {
                var baseIdx = f * srcChannels;
                if (maxChannels == 1)
                {
                    float sum = 0;
                    for (var c = 0; c < srcChannels; c++) sum += buf[baseIdx + c];
                    WriteSample(ms, sum / srcChannels);
                }
                else
                {
                    WriteSample(ms, buf[baseIdx]);
                    WriteSample(ms, buf[baseIdx + Math.Min(1, srcChannels - 1)]);
                }
            }
        }
        return ms.ToArray();
    }

    private static void WriteSample(MemoryStream ms, float sample)
    {
        var s = (short)Math.Clamp(MathF.Round(sample * 32767f), short.MinValue, short.MaxValue);
        ms.WriteByte((byte)(s & 0xFF));
        ms.WriteByte((byte)((s >> 8) & 0xFF));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { doneEvent.Set(); } catch { }
        try { waveOutReset(handle); } catch { }
        if (Thread.CurrentThread != watcher) watcher.Join(1000);
        try { waveOutUnprepareHeader(handle, headerPin.AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>()); } catch { }
        uint closeResult;
        try { closeResult = waveOutClose(handle); } catch { closeResult = uint.MaxValue; }
        if (closeResult == 0)
        {
            if (headerPin.IsAllocated) headerPin.Free();
            if (pcmPin.IsAllocated) pcmPin.Free();
        }
        try { doneEvent.Dispose(); } catch { }
        try { onFinished?.Invoke(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx { public ushort FormatTag, Channels; public int SamplesPerSec, AvgBytesPerSec; public ushort BlockAlign, BitsPerSample, Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr { public nint LpData; public uint DwBufferLength, DwBytesRecorded; public nint DwUser; public uint DwFlags, DwLoops; public nint LpNext, Reserved; }

    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out nint hWaveOut, uint uDeviceID, ref WaveFormatEx lpFormat, nint dwCallback, nint dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(nint hWaveOut, nint lpWaveOutHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(nint hWaveOut, nint lpWaveOutHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(nint hWaveOut, nint lpWaveOutHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(nint hWaveOut);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(nint hWaveOut);
}
