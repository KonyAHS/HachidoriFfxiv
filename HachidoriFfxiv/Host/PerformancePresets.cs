namespace HachidoriFfxiv;

/// <summary>Applies <see cref="PerformanceModel"/> presets and setup styles onto <see cref="Configuration"/>.</summary>
public static class PerformancePresets
{
    public static void Apply(Configuration config, PerformancePreset preset)
    {
        config.PerformancePreset = preset;
        if (preset == PerformancePreset.Custom)
            return;

        var v = PerformanceModel.ValuesFor(preset, PlatformInfo.Current.SupportsWebView2Overlay);
        config.UseWebViewPopup = v.UseWebViewPopup;
        if (v.UseWebViewPopup)
            config.FollowHachidoriTheme = true;
        if (preset == PerformancePreset.Low)
            config.CaptureGif = v.CaptureGif;
        else if (config.SetupStyle is not (SetupStyle.KeepGsm or SetupStyle.Lightweight))
            config.CaptureGif = v.CaptureGif;
        config.EagerEncodeClips = v.EagerEncodeClips;
        config.VoiceBufferSeconds = v.VoiceBufferSeconds;
        config.LookupCacheSize = v.LookupCacheSize;
        config.SegmentCacheSize = v.SegmentCacheSize;
        config.AudioCacheSize = v.AudioCacheSize;
        config.CacheLineScreenshots = v.CacheLineScreenshots;
        config.MaxCachedScreenshots = v.MaxCachedScreenshots;
        config.CacheReplayAudio = v.CacheReplayAudio;
        config.MaxCachedReplayAudio = v.MaxCachedReplayAudio;
        config.MaxCachedClips = v.MaxCachedClips;
        config.MaxConcurrentEncodes = v.MaxConcurrentEncodes;
        config.HistorySize = v.HistorySize;
        config.GifWidth = v.GifWidth;
        config.GifFps = v.GifFps;
        config.GifSeconds = v.GifSeconds;
    }

    public static PerformancePreset Detect(Configuration config) => PerformanceModel.Detect(
        config.UseWebViewPopup,
        config.EagerEncodeClips,
        config.VoiceBufferSeconds,
        config.LookupCacheSize,
        config.SegmentCacheSize,
        config.AudioCacheSize,
        config.MaxCachedScreenshots,
        config.MaxCachedReplayAudio,
        config.MaxCachedClips,
        config.CaptureGif,
        config.MaxConcurrentEncodes,
        config.GifWidth,
        config.GifFps,
        config.GifSeconds);

    public static void ApplySetupStyle(Configuration config, SetupStyle style)
    {
        config.SetupStyle = style;
        switch (style)
        {
            case SetupStyle.KeepGsm:
                config.ScanModifier = ScanModifier.Shift;
                config.PublishEnabled = true;
                config.CaptureScreenshot = false;
                config.RecordVoiceLines = false;
                config.CaptureGif = false;
                config.EagerEncodeClips = false;
                break;

            case SetupStyle.Lightweight:
                config.ScanModifier = ScanModifier.Shift;
                config.PublishEnabled = false;
                config.CaptureScreenshot = true;
                config.RecordVoiceLines = true;
                config.CaptureGif = false;
                config.EagerEncodeClips = false;
                break;

            case SetupStyle.FullMedia:
                config.ScanModifier = ScanModifier.None;
                config.PublishEnabled = false;
                config.CaptureScreenshot = true;
                config.RecordVoiceLines = true;
                config.CaptureGif = true;
                config.EagerEncodeClips = false;
                config.UseWebViewPopup = PlatformInfo.Current.SupportsWebView2Overlay;
                if (config.UseWebViewPopup)
                    config.FollowHachidoriTheme = true;
                break;
        }
    }

    public static MemoryEstimate Estimate(Configuration config, bool platformSupportsWebView2) => PerformanceModel.Estimate(
        platformSupportsWebView2,
        config.UseWebViewPopup,
        config.FollowHachidoriTheme,
        config.RecordVoiceLines,
        config.VoiceBufferSeconds,
        config.CaptureGif,
        config.EagerEncodeClips,
        config.GifWidth,
        config.GifFps,
        config.GifSeconds,
        config.MaxCachedClips,
        config.CaptureScreenshot,
        config.CacheLineScreenshots,
        config.MaxCachedScreenshots,
        config.CacheReplayAudio,
        config.MaxCachedReplayAudio,
        config.LookupCacheSize,
        config.SegmentCacheSize,
        config.AudioCacheSize,
        config.MaxConcurrentEncodes,
        EncodedClipBaselineMb(config.AnimationFormat),
        config.ScreenshotMaxWidth,
        config.ScreenshotQuality,
        config.GifWholeLine,
        config.GifMaxSeconds);

    /// <summary>Estimates memory usage if <paramref name="preset"/> were applied on top of <paramref name="config"/>.</summary>
    public static MemoryEstimate EstimateForPreset(Configuration config, PerformancePreset preset, bool platformSupportsWebView2)
    {
        if (preset == PerformancePreset.Custom)
            return Estimate(config, platformSupportsWebView2);

        var v = PerformanceModel.ValuesFor(preset, platformSupportsWebView2);
        var captureGif = preset == PerformancePreset.Low
            ? v.CaptureGif
            : config.SetupStyle is not (SetupStyle.KeepGsm or SetupStyle.Lightweight)
                ? v.CaptureGif
                : config.CaptureGif;
        var followTheme = v.UseWebViewPopup || config.FollowHachidoriTheme;

        return PerformanceModel.Estimate(
            platformSupportsWebView2,
            v.UseWebViewPopup,
            followTheme,
            config.RecordVoiceLines,
            v.VoiceBufferSeconds,
            captureGif,
            v.EagerEncodeClips,
            v.GifWidth,
            v.GifFps,
            v.GifSeconds,
            v.MaxCachedClips,
            config.CaptureScreenshot,
            v.CacheLineScreenshots,
            v.MaxCachedScreenshots,
            v.CacheReplayAudio,
            v.MaxCachedReplayAudio,
            v.LookupCacheSize,
            v.SegmentCacheSize,
            v.AudioCacheSize,
            v.MaxConcurrentEncodes,
            EncodedClipBaselineMb(config.AnimationFormat),
            config.ScreenshotMaxWidth,
            config.ScreenshotQuality,
            config.GifWholeLine,
            config.GifMaxSeconds);
    }

    private static double EncodedClipBaselineMb(Media.AnimationFormat format) => format switch
    {
        Media.AnimationFormat.Avif => 0.35,
        Media.AnimationFormat.Webp => 0.85,
        _ => 2.50,
    };
}
