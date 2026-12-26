using NAudio.Wave;

namespace HachidoriFfxiv.Media;

public enum GameAudioCaptureMode { None, ProcessLoopback, SystemLoopback }

/// <summary>Rolling mono buffer addressed by an absolute sample index on the Stopwatch clock. Stored as 16-bit, like the captured audio.</summary>
public sealed class AudioRing(int sampleRate, double seconds)
{
    private readonly object gate = new();
    private readonly short[] samples = new short[Math.Max(sampleRate, (int)(sampleRate * seconds))];
    private long written, origin = -1;

    public int SampleRate { get; } = sampleRate;
    public int Capacity => samples.Length;
    public long Written { get { lock (gate) return written; } }
    public long IndexAt(long stopwatchTicks) { lock (gate) return origin < 0 ? 0 : (long)Math.Round((stopwatchTicks - origin) * (double)SampleRate / Stopwatch.Frequency); }

    public void Write(ReadOnlySpan<float> packet, long stopwatchTicks)
    {
        lock (gate)
        {
            if (origin < 0) origin = stopwatchTicks;
            var start = (long)Math.Round((stopwatchTicks - origin) * (double)SampleRate / Stopwatch.Frequency);
            if (start < written || start - written < SampleRate / 50) start = written;
            int cap = samples.Length;
            var gap = start - written;
            if (gap >= cap) Array.Clear(samples, 0, cap);
            else if (gap > 0)
            {
                var pos = (int)(written % cap);
                var first = (int)Math.Min(gap, cap - pos);
                Array.Clear(samples, pos, first);
                if (gap > first) Array.Clear(samples, 0, (int)gap - first);
            }
            if (packet.Length > 0)
            {
                var src = packet.Length >= cap ? packet.Slice(packet.Length - cap, cap) : packet;
                var pos = (int)((packet.Length >= cap ? start + packet.Length - cap : start) % cap);
                var first = Math.Min(src.Length, cap - pos);
                Store(src[..first], samples.AsSpan(pos, first));
                if (src.Length > first) Store(src[first..], samples.AsSpan(0, src.Length - first));
            }
            written = start + packet.Length;
        }
    }

    public float[] Read(long from, long to)
    {
        if (to <= from) return [];
        var result = new float[to - from];
        lock (gate)
        {
            var cap = samples.Length;
            var copyFrom = Math.Max(from, Math.Max(0, written - cap));
            var count = (int)(Math.Min(to, written) - copyFrom);
            if (count > 0)
            {
                int dstOff = (int)(copyFrom - from), srcPos = (int)(copyFrom % cap), first = Math.Min(count, cap - srcPos);
                Load(samples.AsSpan(srcPos, first), result.AsSpan(dstOff, first));
                if (count > first) Load(samples.AsSpan(0, count - first), result.AsSpan(dstOff + first, count - first));
            }
        }
        return result;
    }

    private static void Store(ReadOnlySpan<float> from, Span<short> to)
    {
        for (var i = 0; i < from.Length; i++) to[i] = (short)Math.Clamp(MathF.Round(from[i] * 32768f), short.MinValue, short.MaxValue);
    }

    private static void Load(ReadOnlySpan<short> from, Span<float> to)
    {
        for (var i = 0; i < from.Length; i++) to[i] = from[i] / 32768f;
    }
}

/// <summary>Records FFXIV's audio into an AudioRing via Windows 10 2004+ per-process loopback or WASAPI system loopback fallback.</summary>
public sealed class GameAudioRecorder(double bufferSeconds) : IDisposable
{
    private const int SampleRate = 48000, Channels = 2;
    private static readonly Guid KsdDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private Thread? thread;
    private volatile bool stopping, running;
    private volatile GameAudioCaptureMode mode;

    public AudioRing Ring { get; } = new(SampleRate, bufferSeconds);
    public bool Running => running && !stopping;
    public GameAudioCaptureMode Mode => mode;
    public string? Error { get; private set; }

    public void Start()
    {
        if (thread is not null) return;
        stopping = false;
        thread = new Thread(Run) { IsBackground = true, Name = "Hachidori game audio" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Dispose() { stopping = true; thread?.Join(2000); thread = null; }

    private void Run()
    {
        var quickFails = 0;
        while (!stopping)
        {
            var start = Stopwatch.GetTimestamp();
            string? procErr = null;
            if (PlatformInfo.Current.SupportsProcessAudioLoopback)
            {
                if (RunProcessLoopback(out procErr) || stopping) return;
                DiagnosticLog.Milestone("audio", $"Process loopback unavailable ({procErr}); trying system loopback fallback.", DiagLevel.Warn);
            }
            if (RunSystemLoopback(out var sysErr) || stopping) return;
            if (Stopwatch.GetElapsedTime(start).TotalSeconds >= 5.0)
            {
                quickFails = 0;
                DiagnosticLog.Milestone("audio", $"Audio loopback interrupted ({sysErr ?? procErr ?? "device changed"}); reconnecting…", DiagLevel.Warn);
                WaitBeforeReconnect(500);
                continue;
            }
            if (PlatformInfo.Current.HostOs != HostOsKind.MacOs && ++quickFails <= 3) { WaitBeforeReconnect(500 * quickFails); continue; }
            mode = GameAudioCaptureMode.None;
            Error = PlatformInfo.Current.HostOs == HostOsKind.MacOs
                ? "Game audio loopback is unavailable on macOS (CoreAudio has no built-in loopback); clean game-file voice extraction and TTS still work."
                : $"Game audio recording is unavailable: {sysErr ?? procErr ?? "no loopback audio device found"}. You can still use TTS below for sentence audio.";
            DiagnosticLog.Milestone("audio", Error, DiagLevel.Warn);
            return;
        }
    }

    private void WaitBeforeReconnect(int ms)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms / 1000;
        while (!stopping && Stopwatch.GetTimestamp() < deadline) Thread.Sleep(50);
    }

    private bool RunProcessLoopback(out string? error)
    {
        error = null; IAudioClient? client = null; IAudioCaptureClient? capture = null;
        using var ready = new AutoResetEvent(false);
        try
        {
            client = Activate(Environment.ProcessId);
            var format = new WaveFormatEx { FormatTag = 1, Channels = Channels, SamplesPerSec = SampleRate, BitsPerSample = 16, BlockAlign = Channels * 2, AvgBytesPerSec = SampleRate * Channels * 2 };
            Check(client.Initialize(0, 0x88060000u, 200_0000, 0, ref format, IntPtr.Zero), "Initialize");
            Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            var captureId = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref captureId, out var svc), "GetService");
            capture = (IAudioCaptureClient)svc;
            Check(client.Start(), "Start");
            (Error, mode, running) = (null, GameAudioCaptureMode.ProcessLoopback, true);
            DiagnosticLog.Milestone("audio", "Started Windows per-process loopback recording (FFXIV only).");

            var mono = new float[SampleRate];
            while (!stopping)
            {
                ready.WaitOne(100);
                while (capture.GetNextPacketSize(out var packet) == 0 && packet > 0)
                {
                    if (capture.GetBuffer(out var data, out var frames, out var flags, out _, out var qpc) != 0) break;
                    var count = (int)Math.Min(frames, (uint)mono.Length);
                    var silent = (flags & 0x2) != 0;
                    unsafe { var pcm = (short*)data; for (var i = 0; i < count; i++) mono[i] = silent ? 0 : (pcm[i * 2] + pcm[i * 2 + 1]) / 65536f; }
                    capture.ReleaseBuffer(frames);
                    var ticks = qpc != 0 ? (long)(qpc * (Stopwatch.Frequency / 1e7)) : Stopwatch.GetTimestamp() - (long)(count * (double)Stopwatch.Frequency / SampleRate);
                    Ring.Write(mono.AsSpan(0, count), ticks);
                }
            }
            client.Stop();
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
        finally { running = false; if (capture is not null) Marshal.ReleaseComObject(capture); if (client is not null) Marshal.ReleaseComObject(client); }
    }

    private bool RunSystemLoopback(out string? error)
    {
        error = null; WasapiLoopbackCapture? capture = null; Exception? asyncFailure = null;
        using var stopped = new ManualResetEventSlim(false);
        try
        {
            capture = new WasapiLoopbackCapture();
            var format = capture.WaveFormat;
            float[] scratch = [];
            capture.DataAvailable += (_, e) =>
            {
                if (stopping || e.BytesRecorded <= 0) return;
                var n = ConvertToMono48k(e.Buffer.AsSpan(0, e.BytesRecorded), format, ref scratch);
                if (n > 0) Ring.Write(scratch.AsSpan(0, n), Stopwatch.GetTimestamp() - (long)(n * (double)Stopwatch.Frequency / SampleRate));
            };
            capture.RecordingStopped += (_, e) => { asyncFailure = e.Exception; stopped.Set(); };
            capture.StartRecording();
            (Error, mode, running) = (null, GameAudioCaptureMode.SystemLoopback, true);
            DiagnosticLog.Milestone("audio", $"Started system WASAPI loopback fallback ({format.SampleRate} Hz, {format.Channels} ch, {format.Encoding}) on {PlatformInfo.Current.DisplayName}.");
            while (!stopping && !stopped.IsSet) stopped.Wait(100);
            try { capture.StopRecording(); } catch { }
            stopped.Wait(500);
            if (!stopping) { error = asyncFailure?.Message; return false; }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
        finally { running = false; try { capture?.Dispose(); } catch { } }
    }

    internal static int ConvertToMono48k(ReadOnlySpan<byte> bytes, WaveFormat format, ref float[] output)
    {
        int channels = Math.Max(1, format.Channels), bps = format.BitsPerSample / 8, frameBytes = channels * bps;
        if (frameBytes <= 0 || bytes.Length < frameBytes || format.SampleRate <= 0) return 0;
        var srcFrames = bytes.Length / frameBytes;
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32 && format is WaveFormatExtensible ext && ext.SubFormat == KsdDataFormatSubtypeIeeeFloat);
        var monoSrc = srcFrames <= 4096 ? stackalloc float[srcFrames] : new float[srcFrames];
        var invCh = 1f / channels;
        for (var i = 0; i < srcFrames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++) sum += ReadSample(bytes.Slice(i * frameBytes + c * bps, bps), isFloat);
            monoSrc[i] = sum * invCh;
        }
        if (format.SampleRate == SampleRate) { if (output.Length < srcFrames) output = new float[srcFrames]; monoSrc.CopyTo(output); return srcFrames; }
        var dstFrames = Math.Max(1, (int)Math.Round(srcFrames * (double)SampleRate / format.SampleRate));
        if (output.Length < dstFrames) output = new float[dstFrames];
        ScdAudio.ResampleLinear(monoSrc, format.SampleRate, output.AsSpan(0, dstFrames), SampleRate);
        return dstFrames;
    }

    private static float ReadSample(ReadOnlySpan<byte> s, bool isFloat) =>
        isFloat && s.Length == 4 ? MemoryMarshal.Read<float>(s)
        : s.Length switch { 2 => MemoryMarshal.Read<short>(s) / 32768f, 3 => (s[0] | (s[1] << 8) | ((sbyte)s[2] << 16)) / 8388608f, 4 => MemoryMarshal.Read<int>(s) / 2147483648f, 1 => (s[0] - 128) / 128f, _ => 0f };

    private static void Check(int hr, string step) { if (hr < 0) throw new COMException($"{step} failed (0x{hr:X8}). Process audio recording needs Windows 10 version 2004 or later.", hr); }

    private static IAudioClient Activate(int processId)
    {
        int size = Marshal.SizeOf<ActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(size), variant = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(new ActivationParams { ActivationType = 1, TargetProcessId = (uint)processId }, paramsPtr, false);
            Marshal.StructureToPtr(new PropVariantBlob { Vt = 65, Size = (uint)size, Data = paramsPtr }, variant, false);
            var handler = new Completion();
            var clientId = typeof(IAudioClient).GUID;
            ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref clientId, variant, handler, out _);
            if (!handler.Done.Wait(TimeSpan.FromSeconds(5))) { handler.Abandon(); throw new TimeoutException("Windows did not activate process audio recording."); }
            handler.Done.Dispose();
            Check(handler.Result, "Activate");
            return (IAudioClient)handler.Interface!;
        }
        finally { Marshal.FreeHGlobal(variant); Marshal.FreeHGlobal(paramsPtr); }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, ref Guid riid, IntPtr activationParams, IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation operation);

    [StructLayout(LayoutKind.Sequential)] private struct ActivationParams { public int ActivationType; public uint TargetProcessId; public int ProcessLoopbackMode; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariantBlob { public ushort Vt, Reserved1, Reserved2, Reserved3; public uint Size; public IntPtr Data; }
    [StructLayout(LayoutKind.Sequential, Pack = 2)] private struct WaveFormatEx { public ushort FormatTag, Channels; public int SamplesPerSec, AvgBytesPerSec; public ushort BlockAlign, BitsPerSample, Size; }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler { void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation); }
    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation { void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activated); }
    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int Result;
        public object? Interface;
        private int abandoned;

        public void Abandon() { if (Interlocked.Exchange(ref abandoned, 1) == 0 && Done.IsSet) { ReleaseLateInterface(); Done.Dispose(); } }

        private void ReleaseLateInterface()
        {
            if (Interlocked.Exchange(ref Interface, null) is { } com && Marshal.IsComObject(com)) try { Marshal.ReleaseComObject(com); } catch { }
        }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try { operation.GetActivateResult(out Result, out var activated); Interface = activated; }
            catch (Exception ex) { Result = ex.HResult; }
            finally
            {
                if (Volatile.Read(ref abandoned) != 0) { ReleaseLateInterface(); try { Done.Dispose(); } catch { } }
                else { try { Done.Set(); } catch (ObjectDisposedException) { } if (Volatile.Read(ref abandoned) != 0) ReleaseLateInterface(); }
            }
        }
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, ref WaveFormatEx format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start(); [PreserveSig] int Stop(); [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
