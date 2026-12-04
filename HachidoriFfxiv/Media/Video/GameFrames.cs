using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace HachidoriFfxiv.Media;

/// <summary>
/// The game picture without plugin windows: a live copy of the main viewport taken before ImGui
/// renders. Keeps a few seconds of small frames for GIFs and encodes JPEG screenshots on demand.
/// </summary>
public sealed class GameFrames : IDisposable
{
    private static readonly Guid JpegContainer = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");

    private readonly Configuration config;
    private readonly LinkedList<(long Ticks, GifFrame Frame)> frames = new();
    private readonly List<long> pendingLines = new();
    private readonly WholeLineClipRecorder wholeLine = new();

    /// <summary>A line's animation clip is complete. Raised outside internal locks.</summary>
    public event Action<CapturedClip>? ClipReady;
    /// <summary>A per-line still JPEG was captured while that line was visible: (line id, jpeg bytes).</summary>
    public event Action<long, byte[]>? LineScreenshotReady;

    private sealed class ViewportLease(IDalamudTextureWrap texture)
    {
        private int refs = 1;
        public IDalamudTextureWrap Texture => texture;

        public bool TryAcquire()
        {
            while (true)
            {
                var current = System.Threading.Volatile.Read(ref refs);
                if (current <= 0) return false;
                if (System.Threading.Interlocked.CompareExchange(ref refs, current + 1, current) == current)
                    return true;
            }
        }

        public void Release()
        {
            if (System.Threading.Interlocked.Decrement(ref refs) == 0)
                texture.Dispose();
        }
    }

    private readonly object gate = new();
    private Task<IDalamudTextureWrap>? viewport;
    private volatile ViewportLease? viewportLease;
    private readonly List<TaskCompletionSource<ViewportLease>> oneShotWaiters = new();
    private long lastFrameTicks;
    private long retryAfter;
    private bool readingFrame;
    private bool capturingLineShot;
    private volatile bool skipWicQualityOnWine;
    private (long LineId, long ReadyAtTicks)? pendingLineShot;

    public GameFrames(Configuration config) => this.config = config;

    public string? Error { get; private set; }

    /// <summary>Live pre-ImGui game viewport texture when ready, shared by screenshots, clips, and dialogue blur.</summary>
    public IDalamudTextureWrap? LiveViewportTexture => viewportLease?.Texture;

    public (string ViewportState, int BufferedFrames, long BufferedBytes, int PendingLines, bool ReadingFrame, bool CapturingLineShot) DiagnosticStats()
    {
        var vpState = viewportLease is not null
            ? "ready"
            : viewport is null
                ? "off"
                : viewport.IsFaulted
                    ? "faulted"
                    : "initializing";
        lock (gate)
        {
            var seen = new HashSet<GifFrame>(ReferenceEqualityComparer.Instance);
            var count = 0;
            long bytes = 0;
            foreach (var f in frames)
            {
                if (seen.Add(f.Frame))
                {
                    count++;
                    bytes += f.Frame.Rgba.Length;
                }
            }
            wholeLine.AccumulateUniqueStats(seen, ref count, ref bytes);
            var pending = pendingLines.Count + (wholeLine.IsActive ? 1 : 0);
            return (vpState, count, bytes, pending, readingFrame, capturingLineShot);
        }
    }

    /// <summary>Optional predicate checking whether a scheduled line is still open on screen.</summary>
    public Func<long, bool>? IsLineStillOpen { get; set; }

    /// <summary>Optional callback reporting whether the active whole-line animation should finalize and at what timestamp.</summary>
    public Func<long, LineClipStopInfo>? GetLineStopInfo { get; set; }

    /// <summary>Releases animation buffers immediately when animated capture is disabled or dimensions changed.</summary>
    public void ApplyPerformanceSettings()
    {
        var wantedWidth = Math.Clamp(config.GifWidth, 160, 1280);
        lock (gate)
        {
            var widthChanged = frames.First is { } first && first.Value.Frame.Width != wantedWidth;
            if (!config.CaptureGif || widthChanged)
            {
                frames.Clear();
                pendingLines.Clear();
                wholeLine.Clear();
            }
            else if (config.GifWholeLine)
            {
                pendingLines.Clear();
            }
            else
            {
                wholeLine.Clear();
            }
        }
        if (!config.CaptureScreenshot && !config.CaptureGif && !config.BlurVoicedDialogue)
            Release();
        else if (!config.CaptureGif && !config.BlurVoicedDialogue)
            ReleaseContinuousViewport();
    }

    /// <summary>Call from UiBuilder.Draw: starts the viewport copy and samples GIF frames.</summary>
    public void Draw()
    {
        var needsContinuous = config.CaptureGif || config.BlurVoicedDialogue;
        var wanted = needsContinuous || config.CaptureScreenshot;
        if (!wanted)
        {
            Release();
            return;
        }

        if (!config.CaptureGif)
        {
            lock (gate)
            {
                if (frames.Count > 0) frames.Clear();
                if (pendingLines.Count > 0) pendingLines.Clear();
                if (wholeLine.IsActive) wholeLine.Clear();
            }
        }

        var now = Stopwatch.GetTimestamp();
        if (needsContinuous)
        {
            if (viewportLease is null)
            {
                if (viewport is null && now < retryAfter)
                    return;
                viewport ??= DalamudServices.TextureProvider.CreateFromImGuiViewportAsync(new ImGuiViewportTextureArgs
                {
                    ViewportId = ImGui.GetMainViewport().ID,
                    TakeBeforeImGuiRender = true,
                    AutoUpdate = true,
                    KeepTransparency = false,
                }, "Hachidori game frame");

                if (viewport.IsFaulted || viewport.IsCanceled)
                {
                    Error = viewport.IsFaulted
                        ? $"Screen capture is unavailable: {viewport.Exception?.GetBaseException().Message}"
                        : "Screen capture was cancelled.";
                    viewport = null;
                    retryAfter = now + Stopwatch.Frequency * 10;
                    return;
                }

                if (viewport.IsCompletedSuccessfully)
                {
                    viewportLease = new ViewportLease(viewport.Result);
                    viewport = null;
                    Error = null;
                }
            }
        }
        else
        {
            // Screenshot-only mode (e.g. Low preset): avoid per-frame GPU backbuffer copies.
            // Release any continuous AutoUpdate texture and take one-shot captures only when needed.
            if (viewport is not null || viewportLease is not null)
                ReleaseContinuousViewport();

            List<TaskCompletionSource<ViewportLease>>? pendingShots = null;
            lock (gate)
            {
                if (oneShotWaiters.Count > 0)
                {
                    pendingShots = new List<TaskCompletionSource<ViewportLease>>(oneShotWaiters);
                    oneShotWaiters.Clear();
                }
            }
            if (pendingShots is not null)
            {
                try
                {
                    var task = DalamudServices.TextureProvider.CreateFromImGuiViewportAsync(new ImGuiViewportTextureArgs
                    {
                        ViewportId = ImGui.GetMainViewport().ID,
                        TakeBeforeImGuiRender = true,
                        AutoUpdate = false,
                        KeepTransparency = false,
                    }, "Hachidori one-shot screenshot");
                    _ = task.ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            Error = null;
                            var lease = new ViewportLease(t.Result);
                            foreach (var waiter in pendingShots)
                            {
                                if (lease.TryAcquire() && !waiter.TrySetResult(lease))
                                    lease.Release();
                            }
                            lease.Release();
                        }
                        else if (t.IsCanceled)
                        {
                            foreach (var waiter in pendingShots)
                                waiter.TrySetCanceled();
                        }
                        else
                        {
                            var ex = t.Exception?.GetBaseException() ?? new InvalidOperationException("One-shot screenshot capture failed.");
                            Error = $"Screen capture is unavailable: {ex.Message}";
                            foreach (var waiter in pendingShots)
                                waiter.TrySetException(ex);
                        }
                    }, TaskScheduler.Default);
                }
                catch (Exception ex)
                {
                    Error = $"Screen capture is unavailable: {ex.Message}";
                    foreach (var waiter in pendingShots)
                        waiter.TrySetException(ex);
                }
            }
        }

        if (config.CaptureScreenshot && config.CacheLineScreenshots && config.MaxCachedScreenshots > 0
            && (!needsContinuous || viewportLease is not null) && !capturingLineShot)
        {
            long? shotLineId = null;
            lock (gate)
            {
                if (pendingLineShot is { } pending && now >= pending.ReadyAtTicks)
                {
                    shotLineId = pending.LineId;
                    pendingLineShot = null;
                }
            }
            if (shotLineId is { } lineId && (IsLineStillOpen is null || IsLineStillOpen(lineId)))
            {
                capturingLineShot = true;
                _ = CaptureLineScreenshotAsync(lineId);
            }
        }

        if (!config.CaptureGif || viewportLease is not { } activeLease)
            return;
        var interval = Stopwatch.Frequency / Math.Clamp(config.GifFps, 2, 24);
        if (now - lastFrameTicks < interval)
            return;
        if (readingFrame)
        {
            PerfTelemetry.Increment("media.frames.skipped_busy");
            return;
        }
        if (!activeLease.TryAcquire())
            return;
        lastFrameTicks = now;
        readingFrame = true;
        _ = SampleAsync(activeLease, now);
    }

    private async Task CaptureLineScreenshotAsync(long lineId)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var jpeg = await ScreenshotAsync().ConfigureAwait(false);
            PerfTelemetry.RecordOp("media.line_screenshot", PerfTelemetry.ElapsedMs(started), ok: jpeg.Length > 0, bytes: jpeg.Length);
            if (jpeg.Length > 0)
                LineScreenshotReady?.Invoke(lineId, jpeg);
        }
        catch (Exception ex)
        {
            PerfTelemetry.RecordOp("media.line_screenshot", PerfTelemetry.ElapsedMs(started), ok: false);
            DiagnosticLog.Write("screenshot", $"Per-line screenshot failed for line {lineId}: {ex.Message}");
        }
        finally
        {
            capturingLineShot = false;
        }
    }

    private async Task SampleAsync(ViewportLease lease, long ticks)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var source = lease.Texture;
            var width = Math.Clamp(config.GifWidth, 160, 1280);
            var height = Math.Max(2, (int)Math.Round(width * source.Height / (double)Math.Max(1, source.Width)) & ~1);
            var (spec, data) = await DalamudServices.TextureReadback.GetRawImageAsync(source, new TextureModificationArgs
            {
                NewWidth = width,
                NewHeight = height,
                MakeOpaque = true,
            }, true).ConfigureAwait(false);
            var frame = await Task.Run(() => ToRgba(spec.Width, spec.Height, spec.Pitch, spec.DxgiFormat, data)).ConfigureAwait(false);
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: true, bytes: frame.Rgba.Length);
            long activeWholeLineId;
            lock (gate)
                activeWholeLineId = config.GifWholeLine ? wholeLine.ActiveLineId : 0;
            var stopInfo = activeWholeLineId > 0 && GetLineStopInfo is { } stopQuery
                ? stopQuery(activeWholeLineId)
                : default;

            var ready = new List<CapturedClip>();
            var nominalFps = Math.Clamp(config.GifFps, 2, 24);
            lock (gate)
            {
                // Flush stale frames if resolution changed (GifWidth slider, preset switch, or window resize).
                if (frames.Last is { } prev && (prev.Value.Frame.Width != frame.Width || prev.Value.Frame.Height != frame.Height))
                {
                    frames.Clear();
                    pendingLines.Clear();
                    wholeLine.Clear();
                }
                frames.AddLast((ticks, frame));
                var length = ClipLength;

                if (config.GifWholeLine)
                {
                    if (wholeLine.IsActive && wholeLine.ActiveLineId == activeWholeLineId)
                    {
                        if (wholeLine.AddFrame(ticks, frame, stopInfo) is { } finished)
                            ready.Add(finished);
                    }
                    pendingLines.Clear();
                }
                else
                {
                    // Each new line's first seconds are kept as a clip of their own; the rolling buffer
                    // only covers the current moment. Memory stays at a few clips however long you read.
                    for (var i = pendingLines.Count - 1; i >= 0; i--)
                    {
                        var start = pendingLines[i];
                        if (ticks < start + length)
                            continue;
                        var slice = frames.Where(f => f.Ticks >= start && f.Ticks <= start + length).ToList();
                        if (slice.Count >= 2)
                        {
                            var fps = ClipBudget.ComputeEffectiveFps(slice, Stopwatch.Frequency, nominalFps);
                            ready.Add(new CapturedClip(start, slice.Select(f => f.Frame).ToList(), fps));
                        }
                        pendingLines.RemoveAt(i);
                    }
                }

                var keep = length + Stopwatch.Frequency;
                while (frames.First is { } first && ticks - first.Value.Ticks > keep)
                    frames.RemoveFirst();
            }

            foreach (var clip in ready)
            {
                if (clip.Frames.Count >= 2)
                    ClipReady?.Invoke(clip);
            }
        }
        catch (Exception ex)
        {
            PerfTelemetry.RecordOp("media.frame_sample", PerfTelemetry.ElapsedMs(started), ok: false);
            Error = $"GIF frames: {ex.GetBaseException().Message}";
        }
        finally
        {
            lease.Release();
            readingFrame = false;
        }
    }

    /// <summary>
    /// Packs a readback into tight RGBA, whatever the swap chain's channel order. It works in place:
    /// each frame is over a megabyte, and a second copy a dozen times a second churns the large
    /// object heap, which makes the garbage collector pause the game. Rows only move towards the
    /// start, so converting front to back never overwrites a pixel before it is read.
    /// </summary>
    internal static unsafe GifFrame ToRgba(int width, int height, int pitch, int dxgiFormat, byte[] data)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Frame dimensions must be positive.");
        var rowBytes = checked(width * 4);
        if (pitch < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(pitch), "Frame pitch is smaller than row byte width.");
        var requiredBytes = checked((long)(height - 1) * pitch + rowBytes);
        if (data.Length < requiredBytes)
            throw new ArgumentException("Frame buffer is smaller than the declared dimensions and pitch.", nameof(data));

        // 87/91: B8G8R8A8 (UNORM/SRGB); 28/29: R8G8B8A8.
        var bgra = dxgiFormat is 87 or 88 or 91 or 93;
        fixed (byte* basePtr = data)
        {
            if (bgra && Avx2.IsSupported)
            {
                var shuffle256 = Vector256.Create(
                    (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                    2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                var alpha256 = Vector256.Create(0xFF000000u).AsByte();
                var shuffle128 = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                var alpha128 = Vector128.Create(0xFF000000u).AsByte();

                for (var y = 0; y < height; y++)
                {
                    var s = basePtr + (nuint)(y * pitch);
                    var d = basePtr + (nuint)(y * rowBytes);
                    var off = 0;
                    var lim32 = rowBytes - 32;
                    for (; off <= lim32; off += 32)
                    {
                        var v = Avx.LoadVector256(s + off);
                        Avx.Store(d + off, Avx2.Or(Avx2.Shuffle(v, shuffle256), alpha256));
                    }
                    var lim16 = rowBytes - 16;
                    for (; off <= lim16; off += 16)
                    {
                        var v = Sse2.LoadVector128(s + off);
                        Sse2.Store(d + off, Sse2.Or(Ssse3.Shuffle(v, shuffle128), alpha128));
                    }
                    for (; off < rowBytes; off += 4)
                    {
                        byte r = s[off + 2], g = s[off + 1], b = s[off];
                        d[off] = r;
                        d[off + 1] = g;
                        d[off + 2] = b;
                        d[off + 3] = 255;
                    }
                }
            }
            else if (bgra && Ssse3.IsSupported)
            {
                var shuffle128 = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                var alpha128 = Vector128.Create(0xFF000000u).AsByte();
                for (var y = 0; y < height; y++)
                {
                    var s = basePtr + (nuint)(y * pitch);
                    var d = basePtr + (nuint)(y * rowBytes);
                    var off = 0;
                    var lim16 = rowBytes - 16;
                    for (; off <= lim16; off += 16)
                    {
                        var v = Sse2.LoadVector128(s + off);
                        Sse2.Store(d + off, Sse2.Or(Ssse3.Shuffle(v, shuffle128), alpha128));
                    }
                    for (; off < rowBytes; off += 4)
                    {
                        byte r = s[off + 2], g = s[off + 1], b = s[off];
                        d[off] = r;
                        d[off + 1] = g;
                        d[off + 2] = b;
                        d[off + 3] = 255;
                    }
                }
            }
            else if (!bgra && Avx2.IsSupported)
            {
                var alpha256 = Vector256.Create(0xFF000000u).AsByte();
                var alpha128 = Vector128.Create(0xFF000000u).AsByte();
                for (var y = 0; y < height; y++)
                {
                    var s = basePtr + (nuint)(y * pitch);
                    var d = basePtr + (nuint)(y * rowBytes);
                    var off = 0;
                    var lim32 = rowBytes - 32;
                    for (; off <= lim32; off += 32)
                        Avx.Store(d + off, Avx2.Or(Avx.LoadVector256(s + off), alpha256));
                    var lim16 = rowBytes - 16;
                    for (; off <= lim16; off += 16)
                        Sse2.Store(d + off, Sse2.Or(Sse2.LoadVector128(s + off), alpha128));
                    for (; off < rowBytes; off += 4)
                    {
                        byte r = s[off], g = s[off + 1], b = s[off + 2];
                        d[off] = r;
                        d[off + 1] = g;
                        d[off + 2] = b;
                        d[off + 3] = 255;
                    }
                }
            }
            else
            {
                var red = bgra ? 2 : 0;
                var blue = bgra ? 0 : 2;
                for (var y = 0; y < height; y++)
                {
                    var src = y * pitch;
                    var dst = y * rowBytes;
                    for (var x = 0; x < width; x++, src += 4, dst += 4)
                    {
                        byte r = data[src + red], g = data[src + 1], b = data[src + blue];
                        data[dst] = r;
                        data[dst + 1] = g;
                        data[dst + 2] = b;
                        data[dst + 3] = 255;
                    }
                }
            }
        }

        return new GifFrame(data, width, height);
    }

    private long ClipLength => (long)(Stopwatch.Frequency * Math.Clamp(config.GifSeconds, 1, 10));

    /// <summary>A dialogue line appeared: start tracking its animation and schedule a still capture.</summary>
    public void OnLineStarted(long ticks, long lineId = 0)
    {
        CapturedClip? completed = null;
        lock (gate)
        {
            if (config.CaptureScreenshot && config.CacheLineScreenshots && config.MaxCachedScreenshots > 0 && lineId > 0)
                pendingLineShot = (lineId, ticks + Stopwatch.Frequency / 5); // ~200 ms so cutscene/dialog fade settles
            if (config.CaptureGif && config.MaxCachedClips > 0)
            {
                if (config.GifWholeLine && lineId > 0)
                {
                    completed = wholeLine.StartLine(lineId, ticks, config.GifMaxSeconds, config.GifFps);
                    pendingLines.Clear();
                }
                else
                {
                    wholeLine.Clear();
                    pendingLines.Add(ticks);
                    if (pendingLines.Count > 8)
                        pendingLines.RemoveAt(0);
                }
            }
        }
        if (completed is { Frames.Count: >= 2 } clip)
            ClipReady?.Invoke(clip);
    }

    /// <summary>Finalizes the active whole-line clip immediately when its dialogue window closes, voice finishes, or max duration hits.</summary>
    public void PollActiveLine(long nowTicks)
    {
        if (!config.CaptureGif || !config.GifWholeLine)
            return;
        long activeId;
        lock (gate)
            activeId = wholeLine.ActiveLineId;
        if (activeId <= 0)
            return;

        var stopInfo = GetLineStopInfo is { } stopQuery ? stopQuery(activeId) : default;
        CapturedClip? completed = null;
        lock (gate)
        {
            if (wholeLine.ActiveLineId == activeId)
                completed = wholeLine.PollStop(nowTicks, stopInfo);
        }
        if (completed is { Frames.Count: >= 2 } clip)
            ClipReady?.Invoke(clip);
    }

    /// <summary>Returns a non-destructive snapshot of the frames captured so far for the currently active whole-line clip.</summary>
    public CapturedClip? SnapshotActiveLine(long lineId)
    {
        if (lineId <= 0)
            return null;
        lock (gate)
            return wholeLine.Snapshot(lineId);
    }

    /// <summary>Drops buffered animation frames and pending capture queues.</summary>
    public void ClearBuffers()
    {
        lock (gate)
        {
            frames.Clear();
            pendingLines.Clear();
            wholeLine.Clear();
            pendingLineShot = null;
        }
    }

    /// <summary>Buffered frames from <paramref name="fromTicks"/> with measured effective FPS, optionally falling back to the latest ones.</summary>
    public CapturedClip? FramesFromWithFps(long fromTicks, bool allowLatestFallback = true)
    {
        var length = ClipLength;
        var nominalFps = Math.Clamp(config.GifFps, 2, 24);
        lock (gate)
        {
            var slice = frames.Where(f => f.Ticks >= fromTicks && f.Ticks <= fromTicks + length).ToList();
            if (slice.Count < 2)
            {
                if (!allowLatestFallback)
                    return null;
                var latest = frames.LastOrDefault().Ticks;
                slice = frames.Where(f => f.Ticks >= latest - length).ToList();
            }
            if (slice.Count < 2)
                return null;
            var fps = ClipBudget.ComputeEffectiveFps(slice, Stopwatch.Frequency, nominalFps);
            return new CapturedClip(fromTicks, slice.Select(f => f.Frame).ToList(), fps);
        }
    }

    /// <summary>Buffered frames from <paramref name="fromTicks"/>, optionally falling back to the latest ones.</summary>
    public List<GifFrame> FramesFrom(long fromTicks, bool allowLatestFallback = true) =>
        FramesFromWithFps(fromTicks, allowLatestFallback)?.Frames ?? [];

    /// <summary>A JPEG of the current game picture, at most the configured width.</summary>
    public async Task<byte[]> ScreenshotAsync()
    {
        var started = DiagnosticLog.Now();
        ViewportLease? lease = null;
        if (viewportLease is { } live && live.TryAcquire())
        {
            lease = live;
        }
        else if (!config.CaptureGif && !config.BlurVoicedDialogue && config.CaptureScreenshot)
        {
            // Screenshot-only mode (e.g. Low preset): request a single pre-ImGui snapshot on the next draw frame.
            var tcs = new TaskCompletionSource<ViewportLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
                oneShotWaiters.Add(tcs);
            try
            {
                lease = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                if (!tcs.TrySetCanceled() && tcs.Task.IsCompletedSuccessfully)
                    tcs.Task.Result.Release();
                throw;
            }
        }
        else
        {
            PerfTelemetry.RecordOp("media.screenshot", PerfTelemetry.ElapsedMs(started), ok: false);
            throw new InvalidOperationException(Error ?? "The game picture is not ready yet.");
        }

        var source = lease.Texture;
        var maxWidth = Math.Clamp(config.ScreenshotMaxWidth, 480, 3840);
        IDalamudTextureWrap? scaled = null;
        try
        {
            if (source.Width > maxWidth)
            {
                scaled = await DalamudServices.TextureProvider.CreateFromExistingTextureAsync(source, new TextureModificationArgs
                {
                    NewWidth = maxWidth,
                    NewHeight = (int)Math.Round(maxWidth * source.Height / (double)source.Width),
                    MakeOpaque = true,
                }, true, "Hachidori screenshot").ConfigureAwait(false);
            }

            using var stream = new MemoryStream();
            var target = scaled ?? source;
            if (skipWicQualityOnWine)
            {
                await DalamudServices.TextureReadback.SaveToStreamAsync(target, JpegContainer, stream,
                    leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await DalamudServices.TextureReadback.SaveToStreamAsync(target, JpegContainer, stream,
                        new Dictionary<string, object> { ["ImageQuality"] = Math.Clamp(config.ScreenshotQuality, 0.4f, 1f) },
                        true, true).ConfigureAwait(false);
                }
                catch when (PlatformInfo.Current.IsWine)
                {
                    // Some Wine windowscodecs builds reject WIC PROPBAG2 ImageQuality options; retry with defaults.
                    skipWicQualityOnWine = true;
                    stream.SetLength(0);
                    await DalamudServices.TextureReadback.SaveToStreamAsync(target, JpegContainer, stream,
                        leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false);
                }
            }
            var bytes = stream.ToArray();
            PerfTelemetry.RecordOp("media.screenshot", PerfTelemetry.ElapsedMs(started), ok: true, bytes: bytes.Length);
            return bytes;
        }
        catch
        {
            PerfTelemetry.RecordOp("media.screenshot", PerfTelemetry.ElapsedMs(started), ok: false);
            throw;
        }
        finally
        {
            scaled?.Dispose();
            lease.Release();
        }
    }

    private void ReleaseContinuousViewport()
    {
        var active = System.Threading.Interlocked.Exchange(ref viewportLease, null);
        active?.Release();
        var init = viewport;
        viewport = null;
        if (init is not null)
        {
            if (init.IsCompletedSuccessfully)
                init.Result.Dispose();
            else
                _ = init.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else if (t.IsFaulted) _ = t.Exception; }, TaskScheduler.Default);
        }
    }

    private void Release()
    {
        ReleaseContinuousViewport();
        List<TaskCompletionSource<ViewportLease>>? pending = null;
        lock (gate)
        {
            if (oneShotWaiters.Count > 0)
            {
                pending = new List<TaskCompletionSource<ViewportLease>>(oneShotWaiters);
                oneShotWaiters.Clear();
            }
            frames.Clear();
            pendingLines.Clear();
            wholeLine.Clear();
            pendingLineShot = null;
        }
        if (pending is not null)
        {
            foreach (var p in pending)
                p.TrySetCanceled();
        }
    }

    public void Dispose() => Release();
}
