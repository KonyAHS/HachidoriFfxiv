using System;
using System.Collections.Generic;

namespace HachidoriFfxiv;

public enum PerformancePreset
{
    Low,
    Balanced,
    High,
    Custom,
}

public enum SetupStyle
{
    Unset,
    KeepGsm,
    Lightweight,
    FullMedia,
}

public enum DictionarySource
{
    Auto,
    BuiltIn,
    HachidoriBrowser,
}

/// <summary>
/// Built-in Anki template used when mining standalone offline (without Chrome / Hachidori linked),
/// or when the user chooses to override Hachidori's template with a direct AnkiConnect mapping.
/// Pure POCO with zero Dalamud coupling so Offline/Anki layers and tests share it directly.
/// </summary>
[Serializable]
public sealed class StandaloneAnkiConfig
{
    public bool PreferStandalone { get; set; } = false;
    public string Deck { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string DuplicateBehavior { get; set; } = "prevent";
    public string DuplicateScope { get; set; } = "collection";
    public string Tags { get; set; } = "hachidori ffxiv";
    public Dictionary<string, string> Fields { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A dictionary entry imported from a Yomitan Settings JSON export, preserving
/// the user's priority order and enabled state so local .zip imports match it.
/// </summary>
[Serializable]
public sealed class YomitanDictionaryHint
{
    public string Name { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

/// <summary>Pure parameter values for a premade performance preset.</summary>
public readonly record struct PerformancePresetValues(
    bool UseWebViewPopup,
    bool CaptureGif,
    bool EagerEncodeClips,
    int VoiceBufferSeconds,
    int LookupCacheSize,
    int SegmentCacheSize,
    int AudioCacheSize,
    bool CacheLineScreenshots,
    int MaxCachedScreenshots,
    bool CacheReplayAudio,
    int MaxCachedReplayAudio,
    int MaxCachedClips,
    int MaxConcurrentEncodes,
    int HistorySize,
    int GifWidth,
    int GifFps,
    int GifSeconds);

/// <summary>Estimated RAM/VRAM cost of the current configuration, in megabytes.</summary>
public readonly record struct MemoryEstimate(
    int WebViewMb,
    int VoiceBufferMb,
    int AnimationBufferMb,
    int LineCachesMb,
    int LookupCachesMb)
{
    public int PluginProcessMb => VoiceBufferMb + AnimationBufferMb + LineCachesMb + LookupCachesMb;
    public int TotalMb => WebViewMb + PluginProcessMb;
}

/// <summary>
/// Pure, Dalamud-free definitions for premade performance presets and live memory estimation.
/// </summary>
public static class PerformanceModel
{
    public static PerformancePresetValues ValuesFor(PerformancePreset preset, bool supportsWebView2) => preset switch
    {
        PerformancePreset.Low => new(
            UseWebViewPopup: false,
            CaptureGif: false,
            EagerEncodeClips: false,
            VoiceBufferSeconds: 45,
            LookupCacheSize: 128,
            SegmentCacheSize: 64,
            AudioCacheSize: 16,
            CacheLineScreenshots: true,
            MaxCachedScreenshots: 8,
            CacheReplayAudio: true,
            MaxCachedReplayAudio: 8,
            MaxCachedClips: 2,
            MaxConcurrentEncodes: 1,
            HistorySize: 50,
            GifWidth: 480,
            GifFps: 8,
            GifSeconds: 2),

        PerformancePreset.High => new(
            UseWebViewPopup: supportsWebView2,
            CaptureGif: true,
            EagerEncodeClips: true,
            VoiceBufferSeconds: 240,
            LookupCacheSize: 1024,
            SegmentCacheSize: 256,
            AudioCacheSize: 128,
            CacheLineScreenshots: true,
            MaxCachedScreenshots: 60,
            CacheReplayAudio: true,
            MaxCachedReplayAudio: 60,
            MaxCachedClips: 20,
            MaxConcurrentEncodes: 2,
            HistorySize: 250,
            GifWidth: 960,
            GifFps: 15,
            GifSeconds: 4),

        _ => new(
            UseWebViewPopup: supportsWebView2,
            CaptureGif: true,
            EagerEncodeClips: false,
            VoiceBufferSeconds: 120,
            LookupCacheSize: 512,
            SegmentCacheSize: 128,
            AudioCacheSize: 64,
            CacheLineScreenshots: true,
            MaxCachedScreenshots: 24,
            CacheReplayAudio: true,
            MaxCachedReplayAudio: 24,
            MaxCachedClips: 4,
            MaxConcurrentEncodes: 1,
            HistorySize: 100,
            GifWidth: 720,
            GifFps: 12,
            GifSeconds: 3),
    };

    public static PerformancePreset Detect(
        bool useWebViewPopup,
        bool eagerEncodeClips,
        int voiceBufferSeconds,
        int lookupCacheSize,
        int segmentCacheSize,
        int audioCacheSize,
        int maxCachedScreenshots,
        int maxCachedReplayAudio,
        int maxCachedClips,
        bool? captureGif = null,
        int? maxConcurrentEncodes = null,
        int? gifWidth = null,
        int? gifFps = null,
        int? gifSeconds = null)
    {
        if (!useWebViewPopup
            && !eagerEncodeClips
            && captureGif != true
            && voiceBufferSeconds <= 60
            && lookupCacheSize <= 128
            && maxCachedScreenshots <= 10
            && (maxConcurrentEncodes is null || maxConcurrentEncodes <= 1))
            return PerformancePreset.Low;

        if (eagerEncodeClips
            && voiceBufferSeconds >= 200
            && lookupCacheSize >= 1024
            && maxCachedClips >= 16
            && (maxConcurrentEncodes is null || maxConcurrentEncodes >= 2)
            && (captureGif != true || (
                (gifWidth is null || gifWidth >= 960)
                && (gifFps is null || gifFps >= 15)
                && (gifSeconds is null || gifSeconds >= 4))))
            return PerformancePreset.High;

        if (!eagerEncodeClips
            && voiceBufferSeconds == 120
            && lookupCacheSize == 512
            && segmentCacheSize == 128
            && audioCacheSize == 64
            && maxCachedScreenshots == 24
            && maxCachedReplayAudio == 24
            && maxCachedClips == 4
            && (maxConcurrentEncodes is null || maxConcurrentEncodes == 1)
            && (captureGif != true || (
                (gifWidth is null || gifWidth == 720)
                && (gifFps is null || gifFps == 12)
                && (gifSeconds is null || gifSeconds == 3))))
            return PerformancePreset.Balanced;

        return PerformancePreset.Custom;
    }

    public static MemoryEstimate Estimate(
        bool platformSupportsWebView2,
        bool useWebViewPopup,
        bool followTheme,
        bool recordVoiceLines,
        int voiceBufferSeconds,
        bool captureGif,
        bool eagerEncodeClips,
        int gifWidth,
        int gifFps,
        int gifSeconds,
        int maxCachedClips,
        bool captureScreenshot,
        bool cacheLineScreenshots,
        int maxCachedScreenshots,
        bool cacheReplayAudio,
        int maxCachedReplayAudio,
        int lookupCacheSize,
        int segmentCacheSize,
        int audioCacheSize,
        int maxConcurrentEncodes = 1,
        double encodedClipBaselineMb = 0.35,
        int screenshotMaxWidth = 1600,
        float screenshotQuality = 0.85f,
        bool gifWholeLine = false,
        int gifMaxSeconds = 15)
    {
        var webViewMb = platformSupportsWebView2 && useWebViewPopup && followTheme ? 300 : 0;
        var voiceMb = recordVoiceLines
            ? (int)Math.Ceiling(Math.Clamp(voiceBufferSeconds, 30, 300) * 48000.0 * 4.0 / (1024.0 * 1024.0))
            : 0;

        var animMb = 0;
        if (captureGif)
        {
            var width = Math.Clamp(gifWidth, 160, 1280);
            // Match GameFrames.SampleAsync even-height rounding (& ~1).
            var height = Math.Max(2, (int)Math.Round(width * 9.0 / 16.0) & ~1);
            var frameBytes = width * (double)height * 4.0;
            var fps = Math.Clamp(gifFps, 2, 24);
            var secs = Math.Clamp(gifSeconds, 1, 10);
            var ringFrames = (secs + 1) * fps;
            var clampedClips = Math.Clamp(maxCachedClips, 0, 40);
            var clampedEncodes = Math.Clamp(maxConcurrentEncodes, 1, 4);

            // On-demand keeps up to maxCachedClips raw RGBA clips until mined.
            // Eager pre-encoding releases RawFrames once encoded, but holds up to
            // min(maxCachedClips, maxConcurrentEncodes) in-flight raw clips while FFmpeg runs.
            var rawClips = eagerEncodeClips
                ? Math.Min(clampedClips, clampedEncodes)
                : clampedClips;

            double rawClipBytes;
            double activeExtraBytes = 0.0;
            double clipPixelFrames;
            if (gifWholeLine)
            {
                var maxSecs = Media.ClipBudget.ClampMaxSeconds(gifMaxSeconds);
                var perClipFrames = Math.Min(maxSecs * fps, Media.ClipBudget.MaxFramesFor(width, height));
                var perClipBytes = perClipFrames * frameBytes;
                // Active open line shares frames within the rolling ring; only older frames add RAM.
                activeExtraBytes = Math.Max(0, perClipFrames - ringFrames) * frameBytes;
                // MediaMiner caps total cached raw RGBA clips at MaxCachedRawClipBytes (always keeping at least 1 clip).
                rawClipBytes = rawClips == 0
                    ? 0.0
                    : Math.Min(rawClips * perClipBytes, Math.Max(perClipBytes, (double)Media.ClipBudget.MaxCachedRawClipBytes));
                clipPixelFrames = width * (double)height * perClipFrames;
            }
            else
            {
                rawClipBytes = rawClips * secs * fps * frameBytes;
                clipPixelFrames = width * (double)height * fps * secs;
            }

            var encodedClipMb = 0.0;
            if (eagerEncodeClips && clampedClips > rawClips)
            {
                const double baselinePixelFrames = 720.0 * 404.0 * 12.0 * 3.0;
                var scale = Math.Pow(Math.Max(0.05, clipPixelFrames / baselinePixelFrames), 0.85);
                var perClipMb = Math.Max(0.05, encodedClipBaselineMb) * scale;
                encodedClipMb = (clampedClips - rawClips) * perClipMb;
            }

            animMb = (int)Math.Ceiling((ringFrames * frameBytes + activeExtraBytes + rawClipBytes) / (1024.0 * 1024.0) + encodedClipMb);
        }

        var shotsMb = 0.0;
        if (captureScreenshot && cacheLineScreenshots)
        {
            var clampedShotW = Math.Clamp(screenshotMaxWidth, 480, 3840);
            var clampedShotQ = Math.Clamp(screenshotQuality, 0.4f, 1.0f);
            var widthScale = Math.Pow(clampedShotW / 1600.0, 1.6);
            var qualityScale = clampedShotQ <= 0.85f
                ? 0.5 + 0.5 * (clampedShotQ - 0.4) / 0.45
                : 1.0 + 1.2 * (clampedShotQ - 0.85) / 0.15;
            shotsMb = Math.Clamp(maxCachedScreenshots, 0, 100) * (0.25 * widthScale * qualityScale);
        }
        // Cached replay clips are Ogg Opus (~48–64 kbps mono): ~50 KB average for a ~6–8 s line.
        var replayMb = cacheReplayAudio
            ? Math.Clamp(maxCachedReplayAudio, 0, 100) * 0.05
            : 0;
        var lineCachesMb = (int)Math.Ceiling(shotsMb + replayMb);

        var lookupMb = (int)Math.Ceiling(
            Math.Clamp(lookupCacheSize, 0, 2048) * 0.015
            + Math.Clamp(segmentCacheSize, 0, 512) * 0.005
            + Math.Clamp(audioCacheSize, 0, 256) * 0.06);

        return new MemoryEstimate(webViewMb, voiceMb, animMb, lineCachesMb, lookupMb);
    }
}
