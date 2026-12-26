namespace HachidoriFfxiv;

public enum PerformancePreset { Low, Balanced, High, Custom }
public enum SetupStyle { Unset, KeepGsm, Lightweight, FullMedia }
public enum DictionarySource { Auto, BuiltIn, HachidoriBrowser }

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

[Serializable]
public sealed class YomitanDictionaryHint
{
    public string Name { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public readonly record struct PerformancePresetValues(
    bool UseWebViewPopup, bool CaptureGif, bool EagerEncodeClips, int VoiceBufferSeconds,
    int LookupCacheSize, int SegmentCacheSize, int AudioCacheSize,
    bool CacheLineScreenshots, int MaxCachedScreenshots, bool CacheReplayAudio, int MaxCachedReplayAudio,
    int MaxCachedClips, int MaxConcurrentEncodes, int HistorySize, int GifWidth, int GifFps, int GifSeconds);

public readonly record struct MemoryEstimate(
    int WebViewMb, int VoiceBufferMb, int AnimationBufferMb, int LineCachesMb, int LookupCachesMb)
{
    public int PluginProcessMb => VoiceBufferMb + AnimationBufferMb + LineCachesMb + LookupCachesMb;
    public int TotalMb => WebViewMb + PluginProcessMb;
}

/// <summary>Pure, Dalamud-free definitions for premade performance presets and live memory estimation.</summary>
public static class PerformanceModel
{
    public static PerformancePresetValues ValuesFor(PerformancePreset preset, bool supportsWebView2) => preset switch
    {
        PerformancePreset.Low => new(false, false, false, 45, 32, 64, 16, true, 8, true, 8, 2, 1, 50, 480, 8, 2),
        PerformancePreset.High => new(supportsWebView2, true, false, 240, 128, 256, 128, true, 60, true, 60, 20, 2, 250, 960, 15, 4),
        _ => new(supportsWebView2, true, false, 120, 64, 128, 64, true, 24, true, 24, 4, 1, 100, 720, 12, 3),
    };

    /// <summary>One parsed lookup reply takes about a third of a megabyte with many dictionaries, so only recent ones are worth keeping.</summary>
    public const int MaxLookupCache = 128;
    private const double LookupReplyMb = 0.35;

    public static PerformancePreset Detect(
        bool useWebViewPopup, bool eagerEncodeClips, int voiceBufferSeconds,
        int lookupCacheSize, int segmentCacheSize, int audioCacheSize,
        int maxCachedScreenshots, int maxCachedReplayAudio, int maxCachedClips,
        bool? captureGif = null, int? maxConcurrentEncodes = null,
        int? gifWidth = null, int? gifFps = null, int? gifSeconds = null)
    {
        if (!useWebViewPopup && !eagerEncodeClips && captureGif != true
            && voiceBufferSeconds <= 60 && lookupCacheSize <= 32 && maxCachedScreenshots <= 10
            && (maxConcurrentEncodes is null or <= 1))
            return PerformancePreset.Low;

        if (!eagerEncodeClips && voiceBufferSeconds >= 200 && lookupCacheSize >= MaxLookupCache && maxCachedClips >= 16
            && (maxConcurrentEncodes is null or >= 2)
            && (captureGif != true || ((gifWidth is null or >= 960) && (gifFps is null or >= 15) && (gifSeconds is null or >= 4))))
            return PerformancePreset.High;

        if (!eagerEncodeClips && voiceBufferSeconds == 120 && lookupCacheSize == 64 && segmentCacheSize == 128
            && audioCacheSize == 64 && maxCachedScreenshots == 24 && maxCachedReplayAudio == 24 && maxCachedClips == 4
            && (maxConcurrentEncodes is null or 1)
            && (captureGif != true || ((gifWidth is null or 720) && (gifFps is null or 12) && (gifSeconds is null or 3))))
            return PerformancePreset.Balanced;

        return PerformancePreset.Custom;
    }

    public static MemoryEstimate Estimate(
        bool platformSupportsWebView2, bool useWebViewPopup, bool followTheme,
        bool recordVoiceLines, int voiceBufferSeconds, bool captureGif, bool eagerEncodeClips,
        int gifWidth, int gifFps, int gifSeconds, int maxCachedClips,
        bool captureScreenshot, bool cacheLineScreenshots, int maxCachedScreenshots,
        bool cacheReplayAudio, int maxCachedReplayAudio,
        int lookupCacheSize, int segmentCacheSize, int audioCacheSize,
        int maxConcurrentEncodes = 1, double encodedClipBaselineMb = 0.10,
        int screenshotMaxWidth = 1600, float screenshotQuality = 0.85f,
        bool gifWholeLine = false, int gifMaxSeconds = 15,
        double? viewportAspectRatio = null)
    {
        var aspect = viewportAspectRatio is > 0.5 and < 5.0 ? viewportAspectRatio.Value : 16.0 / 9.0;
        var webViewMb = platformSupportsWebView2 && useWebViewPopup && followTheme ? 300 : 0;
        var voiceMb = recordVoiceLines
            ? (int)Math.Ceiling(Math.Clamp(voiceBufferSeconds, 30, 300) * 48000.0 * sizeof(short) / (1024.0 * 1024.0))
            : 0;

        var animMb = 0;
        if (captureGif)
        {
            var width = Math.Clamp(gifWidth, 160, 1280);
            var height = Math.Max(2, (int)Math.Round(width / aspect) & ~1);
            var frameBytes = width * (double)height * Media.JpegFrames.TypicalBytesPerPixel;
            var fps = Math.Clamp(gifFps, 2, 24);
            var secs = Math.Clamp(gifSeconds, 1, 10);
            var ringFrames = (secs + 1) * fps;
            var clampedClips = Math.Clamp(maxCachedClips, 0, 40);
            var maxConcurrent = Math.Clamp(maxConcurrentEncodes, 1, 4);

            double rawClipBytes, activeExtraBytes = 0.0, encodedClipFrames;
            if (gifWholeLine)
            {
                var clampedMaxSecs = Media.ClipBudget.ClampMaxSeconds(gifMaxSeconds);
                var maxClipFrames = Math.Min(clampedMaxSecs * fps, Media.ClipBudget.MaxFramesFor((long)frameBytes));
                var perClipBytes = maxClipFrames * frameBytes;
                activeExtraBytes = clampedClips > 0 ? Math.Max(0, maxClipFrames - ringFrames) * frameBytes : 0.0;
                var typicalWholeLineFrames = Math.Min(maxClipFrames, Math.Min(clampedMaxSecs, 2.0 + 0.25 * clampedMaxSecs) * fps);
                encodedClipFrames = typicalWholeLineFrames;

                if (eagerEncodeClips)
                {
                    // Eager encodes start immediately on line end (~0.3s) and share recent frames with the live ring.
                    var inFlight = Math.Min(clampedClips, maxConcurrent);
                    var inFlightFrames = inFlight == 0 ? 0.0 : Math.Min(typicalWholeLineFrames, fps) + (inFlight - 1) * (0.5 * typicalWholeLineFrames);
                    rawClipBytes = Math.Min(inFlightFrames * frameBytes, Media.ClipBudget.MaxCachedRawClipBytes);
                }
                else
                {
                    rawClipBytes = clampedClips == 0 ? 0.0 : Math.Min(clampedClips * perClipBytes, Math.Max(perClipBytes, (double)Media.ClipBudget.MaxCachedRawClipBytes));
                }
            }
            else
            {
                var perClipFrames = secs * fps;
                encodedClipFrames = perClipFrames;
                if (eagerEncodeClips)
                {
                    var inFlight = Math.Min(clampedClips, maxConcurrent);
                    var inFlightFrames = inFlight == 0 ? 0.0 : Math.Min(perClipFrames, fps) + (inFlight - 1) * (0.5 * perClipFrames);
                    rawClipBytes = inFlightFrames * frameBytes;
                }
                else
                {
                    var perClipBytes = perClipFrames * frameBytes;
                    rawClipBytes = Math.Min(clampedClips * perClipBytes, Math.Max(perClipBytes, (double)Media.ClipBudget.MaxCachedRawClipBytes));
                }
            }

            var encodedClipMb = 0.0;
            if (eagerEncodeClips && clampedClips > 0)
            {
                var clipPixelFrames = width * (double)height * encodedClipFrames;
                var scale = Math.Pow(Math.Max(0.05, clipPixelFrames / (720.0 * 404.0 * 12.0 * 3.0)), 0.85);
                encodedClipMb = clampedClips * Math.Max(0.05, encodedClipBaselineMb) * scale;
            }
            animMb = (int)Math.Ceiling((ringFrames * frameBytes + activeExtraBytes + rawClipBytes) / (1024.0 * 1024.0) + encodedClipMb);
        }

        var shotsMb = 0.0;
        if (captureScreenshot && cacheLineScreenshots)
        {
            var clampedShotQ = Math.Clamp(Math.Round(screenshotQuality, 3), 0.4, 1.0);
            var aspectScale = (16.0 / 9.0) / aspect;
            var widthScale = Math.Pow(Math.Clamp(screenshotMaxWidth, 480, 3840) / 1600.0, 1.6);
            var qualityScale = clampedShotQ <= 0.85 ? 0.5 + 0.5 * (clampedShotQ - 0.4) / 0.45 : 1.0 + 1.2 * (clampedShotQ - 0.85) / 0.15;
            shotsMb = Math.Clamp(maxCachedScreenshots, 0, 100) * (0.15 * aspectScale * widthScale * qualityScale);
        }
        var replayMb = cacheReplayAudio ? Math.Clamp(maxCachedReplayAudio, 0, 100) * 0.05 : 0;
        var lineCachesMb = (int)Math.Ceiling(Math.Max(0.0, shotsMb + replayMb - 1e-9));
        var lookupMb = (int)Math.Ceiling(Math.Clamp(lookupCacheSize, 0, MaxLookupCache) * LookupReplyMb + Math.Clamp(segmentCacheSize, 0, 512) * 0.005 + Math.Clamp(audioCacheSize, 0, 256) * 0.06);
        return new MemoryEstimate(webViewMb, voiceMb, animMb, lineCachesMb, lookupMb);
    }
}
