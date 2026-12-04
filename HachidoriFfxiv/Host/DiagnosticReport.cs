using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using HachidoriFfxiv.Audio;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Publishing;
using HachidoriFfxiv.Stats;
using HachidoriFfxiv.Ui;
using HachidoriFfxiv.WebView;

namespace HachidoriFfxiv;

/// <summary>
/// Assembles the structured diagnostic context snapshot for <c>/hachidori logs</c> and
/// Settings → Export Debug Log. Captures subsystem health, live cache/buffer footprints vs
/// configured limits, UI addon interop health, audio/voice/BGM/media state, and safe
/// (redacted) configuration — never dialogue text, API keys, tokens, or raw URLs.
/// </summary>
internal static class DiagnosticReport
{
    public static JsonObject BuildContext(
        Configuration config,
        HachidoriService service,
        OfflineMode? offline,
        AudioPlayer audio,
        TextCapture capture,
        NativeTextHover nativeHover,
        TextPublisher publisher,
        PopupManager popups,
        WebViewPopupController webView,
        MediaMiner media,
        StatsTracker stats,
        FfxivMsqResolver msqResolver,
        GamepadNavigator gamepad,
        FreezeFrameOverlay freezeFrame)
    {
        var platform = PlatformInfo.Current;
        var detectedPreset = PerformancePresets.Detect(config);
        var memEstimate = PerformancePresets.Estimate(config, webView.PlatformSupported);
        var (lookupCache, segmentCache, audioCache) = service.CacheMetrics();
        var (shots, shotBytes, replays, replayBytes) = media.Timeline.CacheStats();
        var (spans, openSpans, recentVoices) = media.Timeline.TimelineStats();
        var clipStats = media.ClipQueueStats();
        var frameStats = media.Frames.DiagnosticStats();
        var imgStats = popups.Images.CacheStats();
        var statsDiag = stats.DiagnosticStats();
        var bgmMix = media.Bgm.InGameMixLevels;
        var uiHealth = TryInspectUiHealth();

        var ffmpegPath = media.FfmpegPath;
        var ffmpegCaps = ffmpegPath is not null ? Ffmpeg.Capabilities(ffmpegPath) : default;

        var offlineWarnings = offline is { } offForWarn ? offForWarn.Warnings() : [];
        var offlineFailures = offline is { } offForFail ? offForFail.LoadFailures : [];

        return new JsonObject
        {
            // Backwards-compatible summary flags
            ["platform"] = platform.DisplayName,
            ["isWine"] = platform.IsWine,
            ["wineVersion"] = platform.WineVersion,
            ["hostOs"] = platform.HostOs.ToString(),
            ["isSteamDeck"] = platform.IsSteamDeck,
            ["isGamescope"] = platform.IsGamescope,
            ["supportsWebView2Overlay"] = platform.SupportsWebView2Overlay,
            ["supportsProcessAudioLoopback"] = platform.SupportsProcessAudioLoopback,
            ["connected"] = service.Link.Connected,
            ["backend"] = service.Backend.Name,
            ["webViewActive"] = webView.Active,
            ["performancePreset"] = config.PerformancePreset.ToString(),
            ["detectedPerformancePreset"] = detectedPreset.ToString(),

            // Detailed structured sections
            ["uiInterop"] = uiHealth,
            ["memoryEstimateMb"] = new JsonObject
            {
                ["total"] = memEstimate.TotalMb,
                ["pluginProcess"] = memEstimate.PluginProcessMb,
                ["webView"] = memEstimate.WebViewMb,
                ["voiceBuffer"] = memEstimate.VoiceBufferMb,
                ["animationBuffer"] = memEstimate.AnimationBufferMb,
                ["lineCaches"] = memEstimate.LineCachesMb,
                ["lookupCaches"] = memEstimate.LookupCachesMb,
            },
            ["caches"] = new JsonObject
            {
                ["lookup"] = CacheJson(lookupCache),
                ["segment"] = CacheJson(segmentCache),
                ["audio"] = CacheJson(audioCache),
                ["dictionaryImages"] = new JsonObject
                {
                    ["count"] = imgStats.Total,
                    ["limit"] = 64,
                    ["textures"] = imgStats.Textures,
                    ["vectors"] = imgStats.Vectors,
                    ["errors"] = imgStats.Errors,
                },
                ["lineScreenshots"] = new JsonObject
                {
                    ["enabled"] = config.CacheLineScreenshots,
                    ["count"] = shots,
                    ["limit"] = config.CacheLineScreenshots ? Math.Clamp(config.MaxCachedScreenshots, 0, 100) : 0,
                    ["bytes"] = shotBytes,
                },
                ["replayAudio"] = new JsonObject
                {
                    ["enabled"] = config.CacheReplayAudio,
                    ["count"] = replays,
                    ["limit"] = config.CacheReplayAudio ? Math.Clamp(config.MaxCachedReplayAudio, 0, 100) : 0,
                    ["bytes"] = replayBytes,
                },
                ["clips"] = new JsonObject
                {
                    ["count"] = clipStats.Total,
                    ["limit"] = config.CaptureGif ? Math.Clamp(config.MaxCachedClips, 0, 40) : 0,
                    ["encodedCount"] = clipStats.Encoded,
                    ["rawCount"] = clipStats.Raw,
                    ["inFlightCount"] = clipStats.InFlight,
                    ["totalBytes"] = clipStats.TotalBytes,
                    ["encodedBytes"] = clipStats.EncodedBytes,
                    ["rawBytes"] = clipStats.RawBytes,
                    ["activeEncodes"] = clipStats.ActiveEncodes,
                    ["queuedEncodes"] = clipStats.QueuedEncodes,
                    ["maxConcurrentEncodes"] = Math.Clamp(config.MaxConcurrentEncodes, 1, 4),
                    ["eagerEncode"] = config.EagerEncodeClips,
                },
                ["frameRing"] = new JsonObject
                {
                    ["viewportState"] = frameStats.ViewportState,
                    ["bufferedFrames"] = frameStats.BufferedFrames,
                    ["bufferedBytes"] = frameStats.BufferedBytes,
                    ["pendingLines"] = frameStats.PendingLines,
                    ["readingFrame"] = frameStats.ReadingFrame,
                    ["capturingLineShot"] = frameStats.CapturingLineShot,
                },
                ["audioRing"] = media.Recorder is { } recForRing
                    ? new JsonObject
                    {
                        ["sampleRate"] = recForRing.Ring.SampleRate,
                        ["capacitySamples"] = recForRing.Ring.Capacity,
                        ["capacityBytes"] = (long)recForRing.Ring.Capacity * sizeof(float),
                        ["writtenSamples"] = recForRing.Ring.Written,
                        ["bufferSeconds"] = config.VoiceBufferSeconds,
                    }
                    : null,
                ["timeline"] = new JsonObject
                {
                    ["spans"] = spans,
                    ["openSpans"] = openSpans,
                    ["recentVoices"] = recentVoices,
                },
                ["captureHistory"] = new JsonObject
                {
                    ["count"] = capture.History.Count,
                    ["limit"] = config.HistorySize,
                },
                ["nativeHover"] = new JsonObject
                {
                    ["regions"] = nativeHover.RegionCount,
                    ["layoutCacheCount"] = nativeHover.LayoutCacheCount,
                    ["chatScrollStates"] = nativeHover.ChatScrollStateCount,
                },
            },
            ["relay"] = new JsonObject
            {
                ["connected"] = service.Link.Connected,
                ["isLocalHost"] = service.IsLocalRelayHost,
                ["relayPort"] = config.RelayPort,
                ["audioApiPort"] = config.ApiPort,
                ["peerProtocolVersion"] = service.Link.PeerProtocolVersion,
                ["hostName"] = service.Link.HostName,
                ["hostVersion"] = service.Link.HostVersion,
                ["dictionaryCount"] = service.Link.DictionaryCount,
                ["hostCapabilities"] = new JsonArray(service.Link.HostCapabilities.Select(c => (JsonNode?)c).ToArray()),
                ["pendingRequests"] = service.Link.PendingRequestCount,
                ["reconnectAttempts"] = service.Link.ReconnectAttempts,
                ["error"] = RedactOrNull(service.Link.Error),
            },
            ["offline"] = new JsonObject
            {
                ["dictionarySource"] = config.DictionarySource.ToString(),
                ["offlineMode"] = config.OfflineMode,
                ["usingOffline"] = service.UsingOffline,
                ["useOfflineAnki"] = service.UseOfflineAnki,
                ["ready"] = offline?.Ready ?? false,
                ["engine"] = offline?.EngineVersion?.Short,
                ["engineError"] = RedactOrNull(offline?.EngineError),
                ["dictionaries"] = offline?.Store.Manifest.Dictionaries.Count ?? 0,
                ["diskBytes"] = offline?.Store.DiskBytes ?? 0,
                ["syncedAt"] = offline?.Store.Manifest.SyncedAt?.ToString("O"),
                ["importing"] = offline?.Importing ?? false,
                ["lastSyncError"] = RedactOrNull(offline?.LastSyncError),
                ["lastImportError"] = RedactOrNull(offline?.LastImportError),
                ["warnings"] = new JsonArray(offlineWarnings.Select(w => (JsonNode?)DiagnosticLog.Redact(w)).ToArray()),
                ["loadFailures"] = new JsonArray(offlineFailures.Select(f => (JsonNode?)new JsonObject
                {
                    ["title"] = f.Dictionary.Title,
                    ["error"] = DiagnosticLog.Redact(f.Error),
                }).ToArray()),
            },
            ["webView"] = new JsonObject
            {
                ["enabled"] = config.UseWebViewPopup,
                ["followHachidoriTheme"] = config.FollowHachidoriTheme,
                ["platformSupported"] = webView.PlatformSupported,
                ["active"] = webView.Active,
                ["runtimeAvailable"] = webView.RuntimeAvailable,
                ["loadedVersion"] = webView.LoadedVersion,
                ["bundleSource"] = webView.Bundles.ActiveSource,
                ["bundleSyncing"] = webView.Bundles.Syncing,
                ["smokeTestPassed"] = webView.SmokeTestPassed,
                ["usedFallbackSelector"] = webView.UsedFallbackSelector,
                ["anyOpen"] = webView.AnyOpen,
                ["visibleCount"] = webView.VisibleCount,
                ["pointerCaptured"] = webView.IsPointerCaptured,
                ["statusText"] = DiagnosticLog.Redact(webView.StatusText),
                ["error"] = RedactOrNull(webView.LastError),
                ["bundleError"] = RedactOrNull(webView.Bundles.LastError),
            },
            ["media"] = new JsonObject
            {
                ["attachesMedia"] = media.AttachesMedia,
                ["captureScreenshot"] = config.CaptureScreenshot,
                ["screenshotMaxWidth"] = config.ScreenshotMaxWidth,
                ["screenshotQuality"] = Math.Round(config.ScreenshotQuality, 2),
                ["captureGif"] = config.CaptureGif,
                ["animationFormat"] = config.AnimationFormat.ToString(),
                ["gifReplacesScreenshot"] = config.GifReplacesScreenshot,
                ["gifWidth"] = config.GifWidth,
                ["gifFps"] = config.GifFps,
                ["gifSeconds"] = config.GifSeconds,
                ["gifWholeLine"] = config.GifWholeLine,
                ["gifMaxSeconds"] = config.GifMaxSeconds,
                ["avifCrf"] = config.AvifCrf,
                ["webpQuality"] = config.WebpQuality,
                ["ffmpegDetected"] = ffmpegPath is not null,
                ["ffmpegAv1Encoder"] = ffmpegCaps.Av1,
                ["ffmpegWebp"] = ffmpegCaps.Webp,
                ["framesError"] = RedactOrNull(media.Frames.Error),
                ["ttsMode"] = config.TtsMode.ToString(),
                ["ttsEnabled"] = media.Tts.Enabled,
                ["ttsInjectOst"] = config.TtsInjectOst,
                ["ttsOstMatchInGameMix"] = config.TtsOstMatchInGameMix,
                ["ttsOstVolume"] = Math.Round(config.TtsOstVolume, 2),
                ["ttsOstRespectMute"] = config.TtsOstRespectMute,
                ["translationEnabled"] = config.TranslationEnabled,
                ["translationProvider"] = config.TranslationProvider.ToString(),
                ["standaloneAnkiPrefer"] = config.StandaloneAnki.PreferStandalone,
                ["standaloneAnkiConfigured"] = !string.IsNullOrWhiteSpace(config.StandaloneAnki.Deck) && !string.IsNullOrWhiteSpace(config.StandaloneAnki.Model),
                ["standaloneAnkiDuplicateBehavior"] = config.StandaloneAnki.DuplicateBehavior,
                ["ankiApiKeyConfigured"] = !string.IsNullOrWhiteSpace(config.AnkiConnectApiKey),
            },
            ["voiceAndAudio"] = new JsonObject
            {
                ["recordVoiceLines"] = config.RecordVoiceLines,
                ["recorderRunning"] = media.Recorder?.Running ?? false,
                ["audioRecorderMode"] = media.Recorder?.Mode.ToString() ?? "Off",
                ["recorderError"] = RedactOrNull(media.Recorder?.Error),
                ["voiceBgmMixMode"] = config.VoiceBgmMixMode.ToString(),
                ["voiceOstVolume"] = Math.Round(config.VoiceOstVolume, 2),
                ["voiceOstRespectMute"] = config.VoiceOstRespectMute,
                ["voiceHooksActive"] = media.Voices.HooksActive,
                ["loadHookActive"] = media.Voices.LoadHookActive,
                ["playHookActive"] = media.Voices.PlayHookActive,
                ["voicePoolAvailable"] = media.Voices.PoolAvailable,
                ["knownVoiceCount"] = media.Voices.KnownVoiceCount,
                ["voiceDetectionMode"] = media.Voices.DetectionModeSummary,
                ["lastVoicePath"] = media.Voices.LastVoicePath,
                ["lastVoiceLanguageIndependent"] = media.Voices.LastVoiceLanguageIndependent,
                ["bgmTrack"] = media.Bgm.LastSnapshot?.FilePath,
                ["bgmElapsedSeconds"] = media.Bgm.LastSnapshot is { } bgmSnap ? Math.Round(bgmSnap.ElapsedSeconds, 1) : null,
                ["bgmEngineClock"] = media.Bgm.LastSnapshot?.FromEngineClock,
                ["bgmMuted"] = media.Bgm.BgmMutedInGame,
                ["inGameMusicVolume"] = Math.Round(bgmMix.MusicVolume, 3),
                ["inGameVoiceVolume"] = Math.Round(bgmMix.VoiceVolume, 3),
                ["pronunciationVolume"] = Math.Round(config.AudioVolume, 2),
                ["autoPlayAudio"] = config.AutoPlayAudio,
                ["audioError"] = RedactOrNull(audio.LastError),
            },
            ["captureAndUi"] = new JsonObject
            {
                ["setupStyle"] = config.SetupStyle.ToString(),
                ["tokenizedHover"] = config.TokenizedHover,
                ["scanModifier"] = config.ScanModifier.ToString(),
                ["scanLength"] = config.ScanLength,
                ["maxResults"] = config.MaxResults,
                ["maxPopupDepth"] = config.MaxPopupDepth,
                ["nativeHover"] = config.NativeTextHover,
                ["nativeChatHover"] = config.NativeChatHover,
                ["nativeSpeechBubbleHover"] = config.NativeSpeechBubbleHover,
                ["nativeOtherTextHover"] = config.NativeOtherTextHover,
                ["lastHoveredAddon"] = nativeHover.LastHoveredAddon,
                ["focusedAddonName"] = nativeHover.FocusedAddonName,
                ["nativeHoverError"] = RedactOrNull(nativeHover.LastError),
                ["captureTalk"] = config.CaptureTalk,
                ["captureBattleTalk"] = config.CaptureBattleTalk,
                ["captureChat"] = config.CaptureChat,
                ["talkVisible"] = capture.TalkVisible,
                ["floatingSubtitleVisible"] = nativeHover.SubtitleVisible,
                ["battleTalkVisible"] = capture.BattleTalkVisible,
                ["cutsceneDrawingEnabled"] = DalamudServices.PluginInterface.UiBuilder.DisableCutsceneUiHide,
                ["lastCapturedSource"] = capture.Current?.Source.ToString(),
                ["lastCapturedCharacterCount"] = capture.Current?.Text.Length ?? 0,
                ["readerEnabled"] = config.ReaderEnabled,
                ["blurVoicedDialogue"] = config.BlurVoicedDialogue,
                ["voicedBlurExceptNonSpoken"] = config.VoicedBlurExceptNonSpoken,
                ["voicedBlurIncludeBattleTalk"] = config.VoicedBlurIncludeBattleTalk,
                ["controllerEnabled"] = config.ControllerEnabled,
                ["controllerActive"] = gamepad.Active,
                ["freezeFrameActive"] = freezeFrame.Active,
                ["popupsAnyOpen"] = popups.AnyOpen,
                ["npcPicturesAvailable"] = popups.NpcImages.Available,
                ["themeError"] = RedactOrNull(popups.Themes.Error),
            },
            ["publisher"] = new JsonObject
            {
                ["enabled"] = config.PublishEnabled,
                ["port"] = config.PublishPort,
                ["listening"] = publisher.Listening,
                ["clients"] = publisher.ClientCount,
                ["error"] = RedactOrNull(publisher.Error),
            },
            ["stats"] = new JsonObject
            {
                ["version"] = stats.Version,
                ["days"] = statsDiag.Days,
                ["sessionLines"] = statsDiag.SessionLines,
                ["sessionChars"] = statsDiag.SessionChars,
                ["sessionLookups"] = statsDiag.SessionLookups,
                ["wordDetails"] = statsDiag.WordDetails,
                ["importedKeys"] = statsDiag.ImportedKeys,
                ["pendingCsvRows"] = statsDiag.PendingCsvRows,
                ["pendingSqliteRows"] = statsDiag.PendingSqliteRows,
                ["pendingSqliteCards"] = statsDiag.PendingSqliteCards,
                ["dirty"] = statsDiag.Dirty,
                ["writeHistoryCsv"] = config.StatsWriteHistoryCsv,
                ["writeTidepoolSqlite"] = config.StatsWriteTidepoolSqlite,
                ["msqQuestsLoaded"] = msqResolver.Index?.Quests.Count ?? 0,
                ["msqLoading"] = msqResolver.IsLoading,
                ["msqError"] = RedactOrNull(msqResolver.LoadError),
            },
        };
    }

    private static JsonObject CacheJson(HachidoriService.CacheMetric m)
    {
        var total = m.Hits + m.Misses;
        return new JsonObject
        {
            ["count"] = m.Count,
            ["limit"] = m.Limit,
            ["hits"] = m.Hits,
            ["misses"] = m.Misses,
            ["hitRatePercent"] = total > 0 ? Math.Round(m.Hits * 100.0 / total, 1) : null,
            ["evictions"] = m.Evictions,
            ["clears"] = m.Clears,
        };
    }

    private static JsonObject TryInspectUiHealth()
    {
        try
        {
            var ui = GameUiInterop.InspectHealth();
            return new JsonObject
            {
                ["talkVisible"] = ui.TalkVisible,
                ["talkBodyResolved"] = ui.TalkBodyResolved,
                ["talkSpeakerResolved"] = ui.TalkSpeakerResolved,
                ["chatLogVisible"] = ui.ChatLogVisible,
                ["chatPanelCount"] = ui.ChatPanelCount,
                ["selectedChatTab"] = ui.SelectedChatTab,
                ["speechBubbleAddonCount"] = ui.SpeechBubbleAddonCount,
                ["speechBubbleAddons"] = ui.SpeechBubbleAddons,
            };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["error"] = ex.GetType().Name };
        }
    }

    private static string? RedactOrNull(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : DiagnosticLog.Redact(text);
}
