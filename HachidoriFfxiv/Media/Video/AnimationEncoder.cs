using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HachidoriFfxiv.Media;

public enum AnimationFormat
{
    /// <summary>Animated AVIF (AV1) through FFmpeg: the smallest files at the best quality.</summary>
    Avif,
    /// <summary>Animated lossy WebP through FFmpeg.</summary>
    Webp,
    /// <summary>GIF, built in: plays everywhere, largest files, 256 colours.</summary>
    Gif,
}

/// <summary>Encodes a line's frames as AVIF or WebP (FFmpeg) or GIF (built in), falling back down that list.</summary>
public static class AnimationEncoder
{
    /// <summary>Returns the bytes, the file extension and a note when a fallback format was used.</summary>
    public static async Task<(byte[] Data, string Extension, string? Note)> EncodeAsync(
        IReadOnlyList<GifFrame> frames, double fps, AnimationFormat format, string? ffmpeg, int avifCrf, int webpQuality, CancellationToken ct = default)
    {
        if (frames.Count == 0)
            throw new ArgumentException("No frames to encode.", nameof(frames));
        var clampedFps = double.IsFinite(fps) ? Math.Clamp(fps, 1.0, 30.0) : 12.0;
        // Guard against mixed-resolution frames (e.g. GifWidth changed mid-capture or game window resized).
        if (frames.Count > 1)
        {
            var target = frames[^1];
            if (frames.Any(f => f.Width != target.Width || f.Height != target.Height))
                frames = frames.Where(f => f.Width == target.Width && f.Height == target.Height).ToList();
        }
        var caps = ffmpeg is null ? default : Ffmpeg.Capabilities(ffmpeg);
        string? note = null;
        if (format == AnimationFormat.Avif)
        {
            if (caps.Av1 is { } av1)
            {
                try
                {
                    return (await RunAsync(frames, clampedFps, ffmpeg!, AvifArguments(av1, avifCrf), "avif", ct).ConfigureAwait(false), "avif", null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    note = $"AVIF failed ({ex.Message})";
                }
            }
            else
            {
                note = ffmpeg is null ? "FFmpeg not found" : "this FFmpeg has no AV1 encoder";
            }

            format = AnimationFormat.Webp;
        }

        if (format == AnimationFormat.Webp)
        {
            if (caps.Webp)
            {
                try
                {
                    var webp = await RunAsync(frames, clampedFps, ffmpeg!,
                        ["-c:v", "libwebp_anim", "-quality", Math.Clamp(webpQuality, 30, 100).ToString(), "-lossless", "0", "-compression_level", "4"],
                        "webp", ct).ConfigureAwait(false);
                    return (webp, "webp", note is null ? null : $"{note}, saved WebP");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    note = $"{(note is null ? string.Empty : note + "; ")}WebP failed ({ex.Message})";
                }
            }
            else
            {
                note ??= ffmpeg is null ? "FFmpeg not found" : "this FFmpeg has no WebP encoder";
            }
        }

        var gif = GifEncoder.Encode(frames, Math.Max(20, (int)Math.Round(1000.0 / clampedFps)));
        return (gif, "gif", note is null ? null : $"{note}, saved GIF");
    }

    private static string[] AvifArguments(string encoder, int crf) => encoder switch
    {
        "libsvtav1" => ["-c:v", "libsvtav1", "-preset", "8", "-crf", crf.ToString()],
        "libaom-av1" => ["-c:v", "libaom-av1", "-cpu-used", "6", "-row-mt", "1", "-crf", crf.ToString(), "-b:v", "0"],
        _ => ["-c:v", encoder, "-qp", Math.Clamp(crf * 4, 0, 255).ToString()],
    };

    /// <summary>Raw RGBA frames piped into FFmpeg, written to a temporary file of the given container.</summary>
    private static async Task<byte[]> RunAsync(IReadOnlyList<GifFrame> frames, double fps, string ffmpeg, string[] codec, string container, CancellationToken ct)
    {
        var width = frames[0].Width & ~1;
        var height = frames[0].Height & ~1;
        var tempDir = Path.GetTempPath();
        var fileName = $"hachidori-ffxiv-{Guid.NewGuid():N}.{container}";
        var output = Path.Combine(tempDir, fileName);
        var start = new ProcessStartInfo(ffmpeg)
        {
            // Run in tempDir with a bare output filename so native Linux/macOS FFmpeg binaries invoked
            // under Wine/Proton write directly to the translated temp folder without Windows drive-letter issues.
            WorkingDirectory = tempDir,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", "rgba", "-s", $"{width}x{height}", "-framerate", fps.ToString("0.###", CultureInfo.InvariantCulture), "-i", "-",
            .. codec,
            "-pix_fmt", "yuv420p", "-loop", "0", "-f", container, fileName,
        ];
        foreach (var arg in arguments)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* Wine or restricted permissions */ }
        var errors = process.StandardError.ReadToEndAsync(ct);
        _ = process.StandardOutput.ReadToEndAsync(ct);
        try
        {
            using (var input = process.StandardInput.BaseStream)
            {
                var row = width * 4;
                var fullFrameBytes = height * row;
                foreach (var frame in frames)
                {
                    if (frame.Width == width)
                    {
                        // Fast path: rows are contiguous (even width matches), send entire frame in 1 write.
                        await input.WriteAsync(frame.Rgba.AsMemory(0, fullFrameBytes), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        for (var y = 0; y < height; y++)
                            await input.WriteAsync(frame.Rgba.AsMemory(y * frame.Width * 4, row), ct).ConfigureAwait(false);
                    }
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(60 + frames.Count / 3, 60, 180)));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(output))
            {
                var message = (await errors.ConfigureAwait(false)).Split('\n')
                    .LastOrDefault(l => l.Trim().Length > 0 && !l.StartsWith("Svt[", StringComparison.Ordinal)) ?? "unknown error";
                throw new InvalidOperationException($"FFmpeg exited with {process.ExitCode}: {message.Trim()}");
            }

            return await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(true); } catch { /* already gone */ }
                try { process.WaitForExit(3_000); } catch { /* best effort */ }
            }

            try { File.Delete(output); } catch { /* best effort */ }
        }
    }
}
