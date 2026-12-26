namespace HachidoriFfxiv.Media;

public enum AnimationFormat { Avif, Webp, Gif }

/// <summary>Encodes frames as AVIF or WebP (FFmpeg) or GIF (built in), falling back down that list.</summary>
public static class AnimationEncoder
{
    public static async Task<(byte[] Data, string Extension, string? Note)> EncodeAsync(
        IReadOnlyList<GifFrame> frames, double fps, AnimationFormat format, string? ffmpeg, int avifCrf, int webpQuality, CancellationToken ct = default)
    {
        if (frames.Count == 0) throw new ArgumentException("No frames to encode.", nameof(frames));
        var clampedFps = double.IsFinite(fps) ? Math.Clamp(fps, 1.0, 30.0) : 12.0;
        if (frames.Count > 1 && frames[^1] is var target && frames.Any(f => f.Width != target.Width || f.Height != target.Height))
            frames = frames.Where(f => f.Width == target.Width && f.Height == target.Height).ToList();

        var caps = ffmpeg is null ? default : Ffmpeg.Capabilities(ffmpeg);
        string? note = null;
        if (format == AnimationFormat.Avif)
        {
            if (caps.Av1 is { } av1)
            {
                try { return (await RunAsync(frames, clampedFps, ffmpeg!, AvifArguments(av1, avifCrf), "avif", ct).ConfigureAwait(false), "avif", null); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { note = $"AVIF failed ({ex.Message})"; }
            }
            else note = ffmpeg is null ? "FFmpeg not found" : "this FFmpeg has no AV1 encoder";
            format = AnimationFormat.Webp;
        }
        if (format == AnimationFormat.Webp)
        {
            if (caps.Webp)
            {
                try
                {
                    var webp = await RunAsync(frames, clampedFps, ffmpeg!, ["-c:v", "libwebp_anim", "-quality", Math.Clamp(webpQuality, 30, 100).ToString(), "-lossless", "0", "-compression_level", "4"], "webp", ct).ConfigureAwait(false);
                    return (webp, "webp", note is null ? null : $"{note}, saved WebP");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { note = $"{(note is null ? "" : note + "; ")}WebP failed ({ex.Message})"; }
            }
            else note ??= ffmpeg is null ? "FFmpeg not found" : "this FFmpeg has no WebP encoder";
        }
        return (GifEncoder.Encode(frames, Math.Max(20, (int)Math.Round(1000.0 / clampedFps))), "gif", note is null ? null : $"{note}, saved GIF");
    }

    private static string[] AvifArguments(string encoder, int crf) => encoder switch
    {
        "libsvtav1" => ["-c:v", "libsvtav1", "-preset", "8", "-crf", crf.ToString()],
        "libaom-av1" => ["-c:v", "libaom-av1", "-cpu-used", "6", "-row-mt", "1", "-crf", crf.ToString(), "-b:v", "0"],
        _ => ["-c:v", encoder, "-qp", Math.Clamp(crf * 4, 0, 255).ToString()],
    };

    private static async Task<byte[]> RunAsync(IReadOnlyList<GifFrame> frames, double fps, string ffmpeg, string[] codec, string container, CancellationToken ct)
    {
        int width = frames[0].Width & ~1, height = frames[0].Height & ~1;
        var rate = fps.ToString("0.###", CultureInfo.InvariantCulture);
        // Compressed frames go to FFmpeg as they are; it decodes them itself.
        var jpeg = frames.All(static f => f.IsJpeg);
        string[] input = jpeg
            ? ["-f", "image2pipe", "-c:v", "mjpeg", "-framerate", rate, "-i", "-", "-vf", $"crop={width}:{height}:0:0"]
            : ["-f", "rawvideo", "-pix_fmt", "rgba", "-s", $"{width}x{height}", "-framerate", rate, "-i", "-"];
        string tempDir = Path.GetTempPath(), fileName = $"hachidori-ffxiv-{Guid.NewGuid():N}.{container}", output = Path.Combine(tempDir, fileName);
        string[] args = ["-hide_banner", "-loglevel", "error", "-y", .. input, .. codec, "-pix_fmt", "yuv420p", "-loop", "0", "-f", container, fileName];
        try
        {
            var res = await ProcessRunner.RunAsync(ffmpeg, args, TimeSpan.FromSeconds(Math.Clamp(60 + frames.Count / 3, 60, 180)), ct,
                writeStdinAsync: async (stdin, token) =>
                {
                    int row = width * 4, full = height * row;
                    foreach (var frame in frames)
                    {
                        if (jpeg) { await stdin.WriteAsync(frame.Data, token).ConfigureAwait(false); continue; }
                        var rgba = frame.Rgba;
                        if (frame.Width == width) await stdin.WriteAsync(rgba.AsMemory(0, full), token).ConfigureAwait(false);
                        else for (var y = 0; y < height; y++) await stdin.WriteAsync(rgba.AsMemory(y * frame.Width * 4, row), token).ConfigureAwait(false);
                    }
                }, captureStdoutBytes: false, belowNormalPriority: true, workingDirectory: tempDir, label: "FFmpeg").ConfigureAwait(false);
            if (res.ExitCode != 0 || !File.Exists(output))
            {
                var msg = res.Stderr.Split('\n').LastOrDefault(static l => l.Trim().Length > 0 && !l.StartsWith("Svt[", StringComparison.Ordinal)) ?? "unknown error";
                throw new InvalidOperationException($"FFmpeg exited with {res.ExitCode}: {msg.Trim()}");
            }
            return await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
        }
        finally { SafeIo.TryDeleteFile(output); }
    }
}
