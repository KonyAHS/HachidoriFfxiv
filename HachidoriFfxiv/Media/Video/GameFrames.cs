using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace HachidoriFfxiv.Media;

/// <summary>
/// Pre-ImGui viewport capture for JPEG screenshots, animation frame sampling, and dialogue blur. Frames are only
/// sampled while a clip needs them, and the capture texture is freed shortly after the last one.
/// </summary>
public sealed class GameFrames(Configuration config) : IDisposable
{
    private static readonly Guid JpegContainer = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    private const double KeepWarmSeconds = 10, LineGraceSeconds = 5, RecentFrameSeconds = 1;

    private sealed class ViewportLease(IDalamudTextureWrap texture)
    {
        private int refs = 1;
        public IDalamudTextureWrap Texture => texture;
        public bool TryAcquire() { while (true) { var cur = Volatile.Read(ref refs); if (cur <= 0) return false; if (Interlocked.CompareExchange(ref refs, cur + 1, cur) == cur) return true; } }
        public void Release() { if (Interlocked.Decrement(ref refs) == 0) texture.Dispose(); }
    }

    private readonly LinkedList<(long Ticks, GifFrame Frame)> frames = new();
    private readonly List<long> pendingLines = new();
    private readonly WholeLineClipRecorder wholeLine = new();
    private readonly List<TaskCompletionSource<ViewportLease>> oneShotWaiters = new();
    private readonly FrameBufferPool bufferPool = new();
    private readonly D3D11FrameReadback readback = new();
    private readonly object gate = new();
    private Task<IDalamudTextureWrap>? viewport;
    private volatile ViewportLease? viewportLease;
    private Task finalizing = Task.CompletedTask;
    private long lastFrameTicks, retryAfter, lastWantedTicks, recordUntilTicks;
    private int drawFrameCount;
    private double lastViewportAspect;
    private volatile bool readingFrame, capturingLineShot, hasBufferedFrames, hasPendingLineShot, hasPendingScaled, hasOneShotWaiters, disposed;
    private volatile bool skipWicQualityOnWine;
    private (long LineId, long ReadyAtTicks)? pendingLineShot;
    private (IDalamudTextureWrap Texture, long Ticks, long StartedTicks)? pendingScaled;

    public event Action<CapturedClip>? ClipReady;
    public event Action<long, byte[]>? LineScreenshotReady;
    public Func<long, bool>? IsLineStillOpen { get; set; }
    public Func<long, LineClipStopInfo>? GetLineStopInfo { get; set; }
    public string? Error { get; private set; }
    public IDalamudTextureWrap? LiveViewportTexture => viewportLease?.Texture;
    public double? ViewportAspectRatio => Volatile.Read(ref lastViewportAspect) is > 0.5 and < 5.0 and var a ? a : null;
    private long ClipLength => (long)(Stopwatch.Frequency * Math.Clamp(config.GifSeconds, 1, 10));
    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    public (string ViewportState, int BufferedFrames, long BufferedBytes, int PooledFrames, long PooledBytes, int PendingLines, bool ReadingFrame, bool CapturingLineShot) DiagnosticStats()
    {
        var vpState = viewportLease is not null ? "ready" : viewport is null ? "off" : viewport.IsFaulted ? "faulted" : "initializing";
        var (pooledCount, pooledBytes) = bufferPool.Stats();
        lock (gate)
        {
            var seen = new HashSet<GifFrame>(ReferenceEqualityComparer.Instance);
            int count = 0; long bytes = 0;
            foreach (var f in frames) if (seen.Add(f.Frame)) { count++; bytes += f.Frame.Data.Length; }
            wholeLine.AccumulateUniqueStats(seen, ref count, ref bytes);
            return (vpState, count, bytes, pooledCount, pooledBytes, pendingLines.Count + (wholeLine.IsActive ? 1 : 0), readingFrame || readback.HasInFlight, capturingLineShot);
        }
    }

    public void ApplyPerformanceSettings()
    {
        var wantedWidth = Math.Clamp(config.GifWidth, 160, 1280);
        IDalamudTextureWrap? staleScaled = null;
        lock (gate)
        {
            if (!config.CaptureGif || (frames.First is { } first && first.Value.Frame.Width != wantedWidth))
            {
                ClearFramesLocked();
                pendingLines.Clear();
                wholeLine.Clear();
                staleScaled = TakePendingScaledLocked();
                bufferPool.Clear();
                readback.Reset();
            }
            else if (config.GifWholeLine) pendingLines.Clear();
            else wholeLine.Clear();
            UpdateBufferedFlagLocked();
        }
        staleScaled?.Dispose();
        if (!config.CaptureScreenshot && !config.CaptureGif && !config.BlurVoicedDialogue) Release();
        else if (!config.CaptureGif && !config.BlurVoicedDialogue) ReleaseContinuousViewport();
    }

    /// <summary>True while a dialogue line is being filmed or a clip was asked for.</summary>
    private bool WantsFrames(long now)
    {
        if (!config.CaptureGif || (!hasBufferedFrames && now >= Volatile.Read(ref recordUntilTicks))) return false;
        lock (gate)
        {
            if (pendingLines.Count > 0)
            {
                pendingLines.RemoveAll(start => now > start + ClipLength + Ticks(LineGraceSeconds));
                UpdateBufferedFlagLocked();
            }
            return pendingLines.Count > 0 || wholeLine.IsActive || now < recordUntilTicks;
        }
    }

    /// <summary>Drops frames nobody can use any more, so nothing stays in memory between conversations.</summary>
    private void DropIdleFrames(long now)
    {
        IDalamudTextureWrap? staleScaled;
        lock (gate)
        {
            if (frames.Last is { } newest && now - newest.Value.Ticks <= ClipLength + Ticks(RecentFrameSeconds)) return;
            ClearFramesLocked();
            staleScaled = TakePendingScaledLocked();
            UpdateBufferedFlagLocked();
        }
        staleScaled?.Dispose();
        readback.Reset();
        bufferPool.Clear();
    }

    private static ImGuiViewportTextureArgs ViewportArgs(bool autoUpdate) => new() { ViewportId = ImGui.GetMainViewport().ID, TakeBeforeImGuiRender = true, AutoUpdate = autoUpdate, KeepTransparency = false };

    public void Draw()
    {
        drawFrameCount++;
        var enabled = config.CaptureGif || config.BlurVoicedDialogue;
        if (!enabled && !config.CaptureScreenshot) { if (viewport is not null || viewportLease is not null || hasBufferedFrames || hasPendingLineShot || hasPendingScaled || hasOneShotWaiters || readback.HasInFlight) Release(); return; }
        if (!config.CaptureGif && (hasBufferedFrames || hasPendingScaled || readback.HasInFlight))
        {
            IDalamudTextureWrap? staleScaled;
            lock (gate) { ClearFramesLocked(); pendingLines.Clear(); wholeLine.Clear(); staleScaled = TakePendingScaledLocked(); hasBufferedFrames = false; }
            staleScaled?.Dispose();
            readback.Reset();
            bufferPool.Clear();
        }

        var now = Stopwatch.GetTimestamp();
        var wantsFrames = WantsFrames(now);
        if (wantsFrames) lastWantedTicks = now;
        // Blur samples the live picture all the time. Clips only need it around dialogue; a short tail avoids recreating it between lines.
        var needsContinuous = config.BlurVoicedDialogue || (config.CaptureGif && lastWantedTicks > 0 && now - lastWantedTicks < Ticks(KeepWarmSeconds));
        if (needsContinuous) EnsureContinuousViewport(now);
        else if (viewport is not null || viewportLease is not null) ReleaseContinuousViewport();
        DispatchOneShotWaiters();
        if (!wantsFrames && hasBufferedFrames) DropIdleFrames(now);

        if (hasPendingLineShot && config.CaptureScreenshot && config.CacheLineScreenshots && config.MaxCachedScreenshots > 0 && (!needsContinuous || viewportLease is not null) && !capturingLineShot)
        {
            long? shotLineId = null;
            lock (gate) if (pendingLineShot is { } p && now >= p.ReadyAtTicks) { shotLineId = p.LineId; pendingLineShot = null; hasPendingLineShot = false; }
            if (shotLineId is { } lineId && (IsLineStillOpen is null || IsLineStillOpen(lineId))) { capturingLineShot = true; _ = Task.Run(() => CaptureLineScreenshotAsync(lineId)); }
        }

        if (!config.CaptureGif) return;

        // 1. Poll oldest completed D3D11 staging slot without blocking the GPU.
        if (readback.HasInFlight && readback.TryPollReady(drawFrameCount, bufferPool, out var readyFrame))
            // One after another: compression times vary, and clips need their frames in order.
            finalizing = finalizing.ContinueWith(_ => FinalizeReadyFrame(readyFrame), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        // 2. Enqueue async GPU CopyResource for any completed downscaled texture.
        if (hasPendingScaled)
        {
            (IDalamudTextureWrap Texture, long Ticks, long StartedTicks)? readyScaled;
            lock (gate) { readyScaled = pendingScaled; pendingScaled = null; hasPendingScaled = false; }
            if (readyScaled is { } s)
            {
                if (readback.TryEnqueueCopy(s.Texture, s.Ticks, drawFrameCount))
                    s.Texture.Dispose();
                else
                    _ = Task.Run(() => ReadbackFallbackAsync(s.Texture, s.Ticks, s.StartedTicks));
            }
        }

        // 3. Kick off the next GPU downscale at GifFps off the Draw thread.
        if (!wantsFrames || viewportLease is not { } activeLease) return;
        if (now - lastFrameTicks < Stopwatch.Frequency / Math.Clamp(config.GifFps, 2, 24)) return;
        if (readingFrame || (readback.Available && !readback.HasFreeSlot)) { PerfTelemetry.Increment("media.frames.skipped_busy"); return; }
        if (!activeLease.TryAcquire()) return;
        (lastFrameTicks, readingFrame) = (now, true);
        if (readback.Available) _ = Task.Run(() => ScaleForReadbackAsync(activeLease, now));
        else _ = Task.Run(() => SampleFallbackAsync(activeLease, now));
    }

    private void EnsureContinuousViewport(long now)
    {
        if (viewportLease is not null || (viewport is null && now < retryAfter)) return;
        viewport ??= DalamudServices.TextureProvider.CreateFromImGuiViewportAsync(ViewportArgs(true), "Hachidori game frame");
        if (viewport.IsFaulted || viewport.IsCanceled) { Error = viewport.IsFaulted ? $"Screen capture is unavailable: {viewport.Exception?.GetBaseException().Message}" : "Screen capture was cancelled."; viewport = null; retryAfter = now + Stopwatch.Frequency * 10; }
        else if (viewport.IsCompletedSuccessfully) { RecordViewportAspect(viewport.Result); viewportLease = new ViewportLease(viewport.Result); viewport = null; Error = null; }
    }

    private void RecordViewportAspect(IDalamudTextureWrap tex)
    {
        if (tex.Width > 0 && tex.Height > 0) Volatile.Write(ref lastViewportAspect, tex.Width / (double)tex.Height);
    }

    private void DispatchOneShotWaiters()
    {
        if (!hasOneShotWaiters) return;
        List<TaskCompletionSource<ViewportLease>>? pendingShots = null;
        lock (gate) if (oneShotWaiters.Count > 0) { pendingShots = [.. oneShotWaiters]; oneShotWaiters.Clear(); hasOneShotWaiters = false; }
        if (pendingShots is null) return;
        if (viewportLease is { } live)
        {
            foreach (var w in pendingShots) if (live.TryAcquire()) { if (!w.TrySetResult(live)) live.Release(); } else w.TrySetException(new InvalidOperationException("The game picture is not ready yet."));
            return;
        }
        try
        {
            _ = DalamudServices.TextureProvider.CreateFromImGuiViewportAsync(ViewportArgs(false), "Hachidori one-shot screenshot").ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) { Error = null; RecordViewportAspect(t.Result); var lease = new ViewportLease(t.Result); foreach (var w in pendingShots) if (lease.TryAcquire() && !w.TrySetResult(lease)) lease.Release(); lease.Release(); }
                else if (t.IsCanceled) foreach (var w in pendingShots) w.TrySetCanceled();
                else { var ex = t.Exception?.GetBaseException() ?? new InvalidOperationException("One-shot screenshot capture failed."); Error = $"Screen capture is unavailable: {ex.Message}"; foreach (var w in pendingShots) w.TrySetException(ex); }
            }, TaskScheduler.Default);
        }
        catch (Exception ex) { Error = $"Screen capture is unavailable: {ex.Message}"; foreach (var w in pendingShots) w.TrySetException(ex); }
    }

    private async Task CaptureLineScreenshotAsync(long lineId)
    {
        var started = DiagnosticLog.Now();
        try { var jpeg = await ScreenshotAsync().ConfigureAwait(false); PerfTelemetry.RecordOp("media.line_screenshot", PerfTelemetry.ElapsedMs(started), ok: jpeg.Length > 0, bytes: jpeg.Length); if (jpeg.Length > 0) LineScreenshotReady?.Invoke(lineId, jpeg); }
        catch (Exception ex) { PerfTelemetry.RecordOp("media.line_screenshot", PerfTelemetry.ElapsedMs(started), ok: false); DiagnosticLog.Write("screenshot", $"Per-line screenshot failed for line {lineId}: {ex.Message}"); }
        finally { capturingLineShot = false; }
    }

    private async Task ScaleForReadbackAsync(ViewportLease lease, long ticks)
    {
        var started = DiagnosticLog.Now();
        IDalamudTextureWrap? scaled = null;
        try
        {
            var (source, width) = (lease.Texture, Math.Clamp(config.GifWidth, 160, 1280));
            var height = Math.Max(2, (int)Math.Round(width * source.Height / (double)Math.Max(1, source.Width)) & ~1);
            scaled = await DalamudServices.TextureProvider.CreateFromExistingTextureAsync(
                source, new TextureModificationArgs { NewWidth = width, NewHeight = height, MakeOpaque = true },
                leaveWrapOpen: true, "Hachidori gif frame").ConfigureAwait(false);

            IDalamudTextureWrap? replaced = null;
            lock (gate)
            {
                if (disposed || !config.CaptureGif) { replaced = scaled; scaled = null; }
                else { replaced = TakePendingScaledLocked(); pendingScaled = (scaled, ticks, started); hasPendingScaled = true; scaled = null; }
            }
            replaced?.Dispose();
        }
        catch (Exception ex)
        {
            scaled?.Dispose();
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: false);
            Error = $"GIF frames: {ex.GetBaseException().Message}";
        }
        finally { lease.Release(); readingFrame = false; }
    }

    private void FinalizeReadyFrame(D3D11FrameReadback.ReadyFrame ready)
    {
        var started = DiagnosticLog.Now();
        var pooled = false;
        try
        {
            GifFrame frame;
            if (JpegFrames.TryEncode(ready.Data, ready.Width, ready.Height, ready.Width * 4, IsBgra(ready.DxgiFormat)) is { } jpeg)
            {
                (pooled, frame) = (true, new GifFrame(jpeg, ready.Width, ready.Height, IsJpeg: true));
                bufferPool.Return(ready.Data);
            }
            else
            {
                PackRgbaInPlace(ready.Width, ready.Height, ready.Width * 4, ready.DxgiFormat, ready.Data);
                (pooled, frame) = (true, GifFrame.CreatePooled(ready.Data, ready.Width, ready.Height, bufferPool.Return));
            }
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: true, bytes: frame.Data.Length);
            RecordSampledFrame(frame, ready.CaptureTicks);
        }
        catch (Exception ex)
        {
            if (!pooled) bufferPool.Return(ready.Data);
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: false);
            Error = $"GIF frames: {ex.GetBaseException().Message}";
        }
    }

    private async Task ReadbackFallbackAsync(IDalamudTextureWrap scaled, long ticks, long started)
    {
        try
        {
            var (spec, data) = await DalamudServices.TextureReadback.GetRawImageAsync(scaled, default, leaveWrapOpen: false).ConfigureAwait(false);
            var frame = Compress(spec.Width, spec.Height, spec.Pitch, spec.DxgiFormat, data);
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: true, bytes: frame.Data.Length);
            RecordSampledFrame(frame, ticks);
        }
        catch (Exception ex)
        {
            try { scaled.Dispose(); } catch { }
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: false);
            Error = $"GIF frames: {ex.GetBaseException().Message}";
        }
    }

    private async Task SampleFallbackAsync(ViewportLease lease, long ticks)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var (source, width) = (lease.Texture, Math.Clamp(config.GifWidth, 160, 1280));
            var height = Math.Max(2, (int)Math.Round(width * source.Height / (double)Math.Max(1, source.Width)) & ~1);
            var (spec, data) = await DalamudServices.TextureReadback.GetRawImageAsync(source, new TextureModificationArgs { NewWidth = width, NewHeight = height, MakeOpaque = true }, true).ConfigureAwait(false);
            var frame = Compress(spec.Width, spec.Height, spec.Pitch, spec.DxgiFormat, data);
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: true, bytes: frame.Data.Length);
            RecordSampledFrame(frame, ticks);
        }
        catch (Exception ex) { PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: false); Error = $"GIF frames: {ex.GetBaseException().Message}"; }
        finally { lease.Release(); readingFrame = false; }
    }

    private void RecordSampledFrame(GifFrame frame, long ticks)
    {
        if (disposed || !config.CaptureGif) { frame.Release(); return; }
        long activeWholeLineId; lock (gate) activeWholeLineId = config.GifWholeLine ? wholeLine.ActiveLineId : 0;
        var stopInfo = activeWholeLineId > 0 && GetLineStopInfo is { } stopQuery ? stopQuery(activeWholeLineId) : default;
        List<CapturedClip>? ready = null;
        var nominalFps = Math.Clamp(config.GifFps, 2, 24);
        lock (gate)
        {
            if (disposed || !config.CaptureGif) { frame.Release(); return; }
            if (frames.Last is { } prev && (prev.Value.Frame.Width != frame.Width || prev.Value.Frame.Height != frame.Height)) { ClearFramesLocked(); pendingLines.Clear(); wholeLine.Clear(); }
            frames.AddLast((ticks, frame));
            var length = ClipLength;
            if (config.GifWholeLine)
            {
                if (wholeLine.IsActive && wholeLine.ActiveLineId == activeWholeLineId && wholeLine.AddFrame(ticks, frame, stopInfo) is { } fin)
                    (ready ??= new(1)).Add(fin);
                pendingLines.Clear();
            }
            else
            {
                for (var i = pendingLines.Count - 1; i >= 0; i--)
                {
                    var start = pendingLines[i];
                    if (ticks < start + length) continue;
                    var slice = new List<(long Ticks, GifFrame Frame)>();
                    for (var n = frames.First; n is not null; n = n.Next)
                        if (n.Value.Ticks >= start && n.Value.Ticks <= start + length) slice.Add(n.Value);
                    if (slice.Count >= 2)
                    {
                        var list = new List<GifFrame>(slice.Count);
                        for (var k = 0; k < slice.Count; k++) { slice[k].Frame.Retain(); list.Add(slice[k].Frame); }
                        (ready ??= new(1)).Add(new(start, list, ClipBudget.ComputeEffectiveFps(slice, Stopwatch.Frequency, nominalFps)));
                    }
                    pendingLines.RemoveAt(i);
                }
            }
            while (frames.First is { } first && ticks - first.Value.Ticks > length + Stopwatch.Frequency)
            {
                first.Value.Frame.Release();
                frames.RemoveFirst();
            }
            UpdateBufferedFlagLocked();
        }
        if (ready is not null)
        {
            var handler = ClipReady;
            foreach (var clip in ready)
            {
                if (clip.Frames.Count >= 2 && handler is not null) handler.Invoke(clip);
                else clip.Release();
            }
        }
    }

    private static bool IsBgra(int dxgiFormat) => dxgiFormat is 87 or 88 or 91 or 93;

    private static GifFrame Compress(int width, int height, int pitch, int dxgiFormat, byte[] data)
    {
        if (JpegFrames.TryEncode(data, width, height, pitch, IsBgra(dxgiFormat)) is { } jpeg) return new GifFrame(jpeg, width, height, IsJpeg: true);
        PackRgbaInPlace(width, height, pitch, dxgiFormat, data);
        return new GifFrame(data, width, height);
    }

    internal static unsafe void PackRgbaInPlace(int width, int height, int pitch, int dxgiFormat, byte[] data)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Frame dimensions must be positive.");
        var rowBytes = checked(width * 4);
        if (pitch < rowBytes) throw new ArgumentOutOfRangeException(nameof(pitch), "Frame pitch is smaller than row byte width.");
        if (data.Length < checked((long)(height - 1) * pitch + rowBytes)) throw new ArgumentException("Frame buffer is smaller than the declared dimensions and pitch.", nameof(data));

        var bgra = IsBgra(dxgiFormat);
        var shuf256 = Vector256.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15, 2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        var shuf128 = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        var (alpha256, alpha128) = (Vector256.Create(0xFF000000u).AsByte(), Vector128.Create(0xFF000000u).AsByte());
        int red = bgra ? 2 : 0, blue = bgra ? 0 : 2;
        bool useAvx2 = Avx2.IsSupported, useSsse3 = bgra && Ssse3.IsSupported;

        fixed (byte* basePtr = data)
            for (var y = 0; y < height; y++)
            {
                byte* s = basePtr + (nuint)(y * pitch), d = basePtr + (nuint)(y * rowBytes);
                var off = 0;
                if (useAvx2)
                {
                    for (; off <= rowBytes - 32; off += 32) { var v = Avx.LoadVector256(s + off); Avx.Store(d + off, Avx2.Or(bgra ? Avx2.Shuffle(v, shuf256) : v, alpha256)); }
                    for (; off <= rowBytes - 16; off += 16) { var v = Sse2.LoadVector128(s + off); Sse2.Store(d + off, Sse2.Or(bgra ? Ssse3.Shuffle(v, shuf128) : v, alpha128)); }
                }
                else if (useSsse3) for (; off <= rowBytes - 16; off += 16) Sse2.Store(d + off, Sse2.Or(Ssse3.Shuffle(Sse2.LoadVector128(s + off), shuf128), alpha128));
                for (; off < rowBytes; off += 4) { byte r = s[off + red], g = s[off + 1], b = s[off + blue]; d[off] = r; d[off + 1] = g; d[off + 2] = b; d[off + 3] = 255; }
            }
    }

    public void OnLineStarted(long ticks, long lineId = 0)
    {
        CapturedClip? completed = null;
        lock (gate)
        {
            if (config.CaptureScreenshot && config.CacheLineScreenshots && config.MaxCachedScreenshots > 0 && lineId > 0) { pendingLineShot = (lineId, ticks + Stopwatch.Frequency / 5); hasPendingLineShot = true; }
            if (config.CaptureGif && config.MaxCachedClips > 0)
            {
                if (config.GifWholeLine && lineId > 0) { completed = wholeLine.StartLine(lineId, ticks, config.GifMaxSeconds, config.GifFps); pendingLines.Clear(); }
                else { wholeLine.Clear(); pendingLines.Add(ticks); if (pendingLines.Count > 8) pendingLines.RemoveAt(0); }
                UpdateBufferedFlagLocked();
            }
        }
        if (completed is { } clip)
        {
            if (clip.Frames.Count >= 2 && ClipReady is { } handler) handler.Invoke(clip);
            else clip.Release();
        }
    }

    public void PollActiveLine(long nowTicks)
    {
        if (!config.CaptureGif || !config.GifWholeLine || !hasBufferedFrames) return;
        long activeId; lock (gate) activeId = wholeLine.ActiveLineId;
        if (activeId <= 0) return;
        var stopInfo = GetLineStopInfo is { } stopQuery ? stopQuery(activeId) : default;
        CapturedClip? completed = null;
        lock (gate) if (wholeLine.ActiveLineId == activeId) { completed = wholeLine.PollStop(nowTicks, stopInfo); UpdateBufferedFlagLocked(); }
        if (completed is { } clip)
        {
            if (clip.Frames.Count >= 2 && ClipReady is { } handler) handler.Invoke(clip);
            else clip.Release();
        }
    }

    public CapturedClip? SnapshotActiveLine(long lineId) { if (lineId <= 0) return null; lock (gate) return wholeLine.Snapshot(lineId); }

    public void ClearBuffers()
    {
        IDalamudTextureWrap? staleScaled;
        lock (gate) { ClearFramesLocked(); pendingLines.Clear(); wholeLine.Clear(); pendingLineShot = null; hasPendingLineShot = false; staleScaled = TakePendingScaledLocked(); hasBufferedFrames = false; }
        staleScaled?.Dispose();
        bufferPool.Clear();
    }

    /// <summary>Films the next few seconds, for text that is not a dialogue line and so was not being recorded.</summary>
    public async Task<CapturedClip?> RecordNowAsync(CancellationToken ct)
    {
        if (!config.CaptureGif) return null;
        var from = Stopwatch.GetTimestamp();
        var until = from + ClipLength;
        lock (gate) Volatile.Write(ref recordUntilTicks, Math.Max(recordUntilTicks, until + Ticks(RecentFrameSeconds)));
        while (Stopwatch.GetTimestamp() < until + Ticks(LineGraceSeconds))
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            lock (gate) if (frames.Last is { } newest && newest.Value.Ticks >= until) break;
        }
        return FramesFromWithFps(from, allowLatestFallback: false);
    }

    public CapturedClip? FramesFromWithFps(long fromTicks, bool allowLatestFallback = true)
    {
        var (length, nominalFps) = (ClipLength, Math.Clamp(config.GifFps, 2, 24));
        lock (gate)
        {
            var slice = new List<(long Ticks, GifFrame Frame)>();
            for (var n = frames.First; n is not null; n = n.Next)
                if (n.Value.Ticks >= fromTicks && n.Value.Ticks <= fromTicks + length) slice.Add(n.Value);
            if (slice.Count < 2)
            {
                if (!allowLatestFallback) return null;
                slice.Clear();
                var latest = frames.Last is { } last ? last.Value.Ticks : 0L;
                if (Stopwatch.GetTimestamp() - latest > Ticks(RecentFrameSeconds)) return null;
                for (var n = frames.First; n is not null; n = n.Next)
                    if (n.Value.Ticks >= latest - length) slice.Add(n.Value);
            }
            if (slice.Count < 2) return null;
            var list = new List<GifFrame>(slice.Count);
            for (var i = 0; i < slice.Count; i++) { slice[i].Frame.Retain(); list.Add(slice[i].Frame); }
            return new(fromTicks, list, ClipBudget.ComputeEffectiveFps(slice, Stopwatch.Frequency, nominalFps));
        }
    }

    public async Task<byte[]> ScreenshotAsync()
    {
        var started = DiagnosticLog.Now();
        ViewportLease? lease = null;
        if (viewportLease is { } live && live.TryAcquire()) lease = live;
        else if (config.CaptureScreenshot)
        {
            var tcs = new TaskCompletionSource<ViewportLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate) { oneShotWaiters.Add(tcs); hasOneShotWaiters = true; }
            try { lease = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { if (!tcs.TrySetCanceled() && tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Release(); throw; }
        }
        else { PerfTelemetry.RecordOp("media.screenshot", PerfTelemetry.ElapsedMs(started), ok: false); throw new InvalidOperationException(Error ?? "The game picture is not ready yet."); }

        var (source, maxWidth) = (lease.Texture, Math.Clamp(config.ScreenshotMaxWidth, 480, 3840));
        IDalamudTextureWrap? scaled = null;
        try
        {
            if (source.Width > maxWidth)
                scaled = await DalamudServices.TextureProvider.CreateFromExistingTextureAsync(source, new TextureModificationArgs { NewWidth = maxWidth, NewHeight = (int)Math.Round(maxWidth * source.Height / (double)source.Width), MakeOpaque = true }, true, "Hachidori screenshot").ConfigureAwait(false);

            using var stream = new MemoryStream();
            var target = scaled ?? source;
            if (skipWicQualityOnWine) await DalamudServices.TextureReadback.SaveToStreamAsync(target, JpegContainer, stream, leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false);
            else
            {
                try { await DalamudServices.TextureReadback.SaveToStreamAsync(target, JpegContainer, stream, new Dictionary<string, object> { ["ImageQuality"] = Math.Clamp(config.ScreenshotQuality, 0.4f, 1f) }, true, true).ConfigureAwait(false); }
                catch when (PlatformInfo.Current.IsWine) { skipWicQualityOnWine = true; stream.SetLength(0); await DalamudServices.TextureReadback.SaveToStreamAsync(target, JpegContainer, stream, leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false); }
            }
            var bytes = stream.ToArray();
            PerfTelemetry.RecordOp("media.screenshot", PerfTelemetry.ElapsedMs(started), ok: true, bytes: bytes.Length);
            return bytes;
        }
        catch { PerfTelemetry.RecordOp("media.screenshot", PerfTelemetry.ElapsedMs(started), ok: false); throw; }
        finally { scaled?.Dispose(); lease.Release(); }
    }

    private void ClearFramesLocked()
    {
        for (var n = frames.First; n is not null; n = n.Next) n.Value.Frame.Release();
        frames.Clear();
    }

    private IDalamudTextureWrap? TakePendingScaledLocked()
    {
        var tex = pendingScaled?.Texture;
        pendingScaled = null;
        hasPendingScaled = false;
        return tex;
    }

    private void UpdateBufferedFlagLocked() => hasBufferedFrames = frames.Count > 0 || pendingLines.Count > 0 || wholeLine.IsActive;

    private void ReleaseContinuousViewport()
    {
        Interlocked.Exchange(ref viewportLease, null)?.Release();
        var init = viewport; viewport = null;
        if (init is null) return;
        if (init.IsCompletedSuccessfully) init.Result.Dispose();
        else _ = init.ContinueWith(static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else if (t.IsFaulted) _ = t.Exception; }, TaskScheduler.Default);
    }

    private void Release()
    {
        ReleaseContinuousViewport();
        List<TaskCompletionSource<ViewportLease>>? pending = null;
        IDalamudTextureWrap? staleScaled;
        lock (gate)
        {
            if (oneShotWaiters.Count > 0) { pending = [.. oneShotWaiters]; oneShotWaiters.Clear(); hasOneShotWaiters = false; }
            ClearFramesLocked(); pendingLines.Clear(); wholeLine.Clear(); pendingLineShot = null; hasPendingLineShot = false;
            staleScaled = TakePendingScaledLocked(); hasBufferedFrames = false;
        }
        staleScaled?.Dispose();
        readback.Reset();
        bufferPool.Clear();
        if (pending is not null) foreach (var p in pending) p.TrySetCanceled();
    }

    public void Dispose() { disposed = true; Release(); readback.Dispose(); }
}
