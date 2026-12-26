using System.Reflection;
using System.Security.Cryptography;
using Dalamud.Plugin;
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

/// <summary>Build identity stamp for debug exports and persistent log sessions.</summary>
internal static class BuildStamp
{
    public static JsonObject Collect(IDalamudPluginInterface pluginInterface)
    {
        Assembly plugin = typeof(BuildStamp).Assembly, dalamud = typeof(IDalamudPluginInterface).Assembly;
        var assemblyDir = pluginInterface.AssemblyLocation.DirectoryName;
        return new JsonObject
        {
            ["plugin"] = Info(plugin), ["pluginAssembly"] = plugin.GetName().Version?.ToString(),
            ["pluginDllSha256"] = assemblyDir is null ? null : Sha256Prefix(Path.Combine(assemblyDir, "HachidoriFfxiv.dll")),
            ["game"] = GameVersion(), ["dalamud"] = Info(dalamud), ["dalamudAssembly"] = dalamud.GetName().Version?.ToString(),
            ["nativeEngine"] = assemblyDir is null ? null : NativeEngine(assemblyDir),
            ["runtime"] = Environment.Version.ToString(), ["os"] = Environment.OSVersion.VersionString,
            ["sessionStartedUtc"] = DateTime.UtcNow.ToString("O"),
        };
    }

    private static string? Info(Assembly a) => a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    private static string? GameVersion()
    {
        try { var v = Path.GetDirectoryName(Environment.ProcessPath) is { } d ? Path.Combine(d, "ffxivgame.ver") : null; return v is not null && File.Exists(v) ? File.ReadAllText(v).Trim() : null; }
        catch (Exception ex) { return $"unreadable: {ex.GetType().Name}"; }
    }

    private static JsonObject? NativeEngine(string assemblyDir)
    {
        var dll = Path.Combine(assemblyDir, "hdw_native.dll");
        if (!File.Exists(dll)) return null;
        var result = new JsonObject { ["dllSha256"] = Sha256Prefix(dll) };
        try
        {
            var manifest = Path.Combine(assemblyDir, "hdw_native.json");
            if (File.Exists(manifest) && JsonNode.Parse(File.ReadAllText(manifest)) is JsonObject m)
                foreach (var k in new[] { "hachidori", "hachidoriCommit", "hoshidictsCommit", "dictionaryFormat" }) result[k] = m[k]?.DeepClone();
        }
        catch (Exception ex) { result["manifestError"] = ex.GetType().Name; }
        return result;
    }

    private static string? Sha256Prefix(string path)
    {
        try { using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return Convert.ToHexString(SHA256.HashData(s), 0, 8).ToLowerInvariant(); }
        catch (Exception ex) { return $"unreadable: {ex.GetType().Name}"; }
    }
}

/// <summary>Assembles structured diagnostic snapshots and chat summaries (never dialogue text, keys, or raw URLs).</summary>
internal static class DiagnosticReport
{
    public static JsonObject BuildContext(
        Configuration config, HachidoriService service, OfflineMode? offline, AudioPlayer audio,
        TextCapture capture, NativeTextHover nativeHover, TextPublisher publisher, PopupManager popups,
        WebViewPopupController webView, MediaMiner media, StatsTracker stats, FfxivMsqResolver msqResolver,
        GamepadNavigator gamepad, FreezeFrameOverlay freezeFrame)
    {
        var (platform, mem) = (PlatformInfo.Current, PerformancePresets.Estimate(config, webView.PlatformSupported, media.Frames.ViewportAspectRatio));
        var (lookupCache, segmentCache, audioCache) = service.CacheMetrics();
        var (shots, shotBytes, replays, replayBytes) = media.Timeline.CacheStats();
        var (spans, openSpans, recentVoices) = media.Timeline.TimelineStats();
        var (clipStats, frameStats, imgStats, statsDiag, bgmMix) = (media.ClipQueueStats(), media.Frames.DiagnosticStats(), popups.Images.CacheStats(), stats.DiagnosticStats(), media.Bgm.InGameMixLevels);
        var ffmpegPath = media.FfmpegPath;
        var ffmpegCaps = ffmpegPath is not null ? Ffmpeg.Capabilities(ffmpegPath) : default;

        return (JsonObject)JsonSerializer.SerializeToNode(new
        {
            platform = platform.DisplayName, isWine = platform.IsWine, wineVersion = platform.WineVersion, hostOs = platform.HostOs.ToString(),
            isSteamDeck = platform.IsSteamDeck, isGamescope = platform.IsGamescope, supportsWebView2Overlay = platform.SupportsWebView2Overlay, supportsProcessAudioLoopback = platform.SupportsProcessAudioLoopback,
            connected = service.Link.Connected, backend = service.Backend.Name, webViewActive = webView.Active,
            performancePreset = config.PerformancePreset.ToString(), detectedPerformancePreset = PerformancePresets.Detect(config).ToString(),
            uiInterop = TryInspectUiHealth(),
            memoryEstimateMb = new { total = mem.TotalMb, pluginProcess = mem.PluginProcessMb, webView = mem.WebViewMb, voiceBuffer = mem.VoiceBufferMb, animationBuffer = mem.AnimationBufferMb, lineCaches = mem.LineCachesMb, lookupCaches = mem.LookupCachesMb },
            caches = new
            {
                lookup = CacheDto(lookupCache), segment = CacheDto(segmentCache), audio = CacheDto(audioCache),
                dictionaryImages = new { count = imgStats.Total, limit = 64, textures = imgStats.Textures, vectors = imgStats.Vectors, errors = imgStats.Errors },
                lineScreenshots = new { enabled = config.CacheLineScreenshots, count = shots, limit = config.CacheLineScreenshots ? Math.Clamp(config.MaxCachedScreenshots, 0, 100) : 0, bytes = shotBytes },
                replayAudio = new { enabled = config.CacheReplayAudio, count = replays, limit = config.CacheReplayAudio ? Math.Clamp(config.MaxCachedReplayAudio, 0, 100) : 0, bytes = replayBytes },
                clips = new { count = clipStats.Total, limit = config.CaptureGif ? Math.Clamp(config.MaxCachedClips, 0, 40) : 0, encodedCount = clipStats.Encoded, rawCount = clipStats.Raw, inFlightCount = clipStats.InFlight, totalBytes = clipStats.TotalBytes, encodedBytes = clipStats.EncodedBytes, rawBytes = clipStats.RawBytes, activeEncodes = clipStats.ActiveEncodes, queuedEncodes = clipStats.QueuedEncodes, maxConcurrentEncodes = Math.Clamp(config.MaxConcurrentEncodes, 1, 4), eagerEncode = config.EagerEncodeClips },
                frameRing = new { viewportState = frameStats.ViewportState, bufferedFrames = frameStats.BufferedFrames, bufferedBytes = frameStats.BufferedBytes, pooledFrames = frameStats.PooledFrames, pooledBytes = frameStats.PooledBytes, pendingLines = frameStats.PendingLines, readingFrame = frameStats.ReadingFrame, capturingLineShot = frameStats.CapturingLineShot },
                audioRing = media.Recorder is { } r ? new { sampleRate = r.Ring.SampleRate, capacitySamples = r.Ring.Capacity, capacityBytes = (long)r.Ring.Capacity * sizeof(short), writtenSamples = r.Ring.Written, bufferSeconds = config.VoiceBufferSeconds } : null,
                timeline = new { spans, openSpans, recentVoices },
                captureHistory = new { count = capture.History.Count, limit = config.HistorySize },
                nativeHover = new { regions = nativeHover.RegionCount, layoutCacheCount = nativeHover.LayoutCacheCount, chatScrollStates = nativeHover.ChatScrollStateCount },
            },
            relay = new { connected = service.Link.Connected, isLocalHost = service.IsLocalRelayHost, relayPort = config.RelayPort, audioApiPort = config.ApiPort, peerProtocolVersion = service.Link.PeerProtocolVersion, hostName = service.Link.HostName, hostVersion = service.Link.HostVersion, dictionaryCount = service.Link.DictionaryCount, hostCapabilities = service.Link.HostCapabilities, pendingRequests = service.Link.PendingRequestCount, reconnectAttempts = service.Link.ReconnectAttempts, error = RedactOrNull(service.Link.Error) },
            offline = new { dictionarySource = config.DictionarySource.ToString(), offlineMode = config.OfflineMode, usingOffline = service.UsingOffline, readsLocally = service.ReadsLocally, useOfflineAnki = service.UseOfflineAnki, ready = offline?.Ready ?? false, engine = offline?.EngineVersion?.Short, engineError = RedactOrNull(offline?.EngineError), dictionaries = offline?.Store.Manifest.Dictionaries.Count ?? 0, diskBytes = offline?.Store.DiskBytes ?? 0, syncedAt = offline?.Store.Manifest.SyncedAt?.ToString("O"), importing = offline?.Importing ?? false, lastSyncError = RedactOrNull(offline?.LastSyncError), lastImportError = RedactOrNull(offline?.LastImportError), warnings = (offline?.Warnings() ?? []).Select(DiagnosticLog.Redact).ToArray(), loadFailures = (offline?.LoadFailures ?? []).Select(f => new { title = f.Dictionary.Title, error = DiagnosticLog.Redact(f.Error) }).ToArray() },
            webView = new { enabled = config.UseWebViewPopup, followHachidoriTheme = config.FollowHachidoriTheme, platformSupported = webView.PlatformSupported, active = webView.Active, runtimeAvailable = webView.RuntimeAvailable, loadedVersion = webView.LoadedVersion, bundleSource = webView.Bundles.ActiveSource, bundleSyncing = webView.Bundles.Syncing, smokeTestPassed = webView.SmokeTestPassed, usedFallbackSelector = webView.UsedFallbackSelector, asleep = webView.Asleep, anyOpen = webView.AnyOpen, visibleCount = webView.VisibleCount, pointerCaptured = webView.IsPointerCaptured, statusText = DiagnosticLog.Redact(webView.StatusText), error = RedactOrNull(webView.LastError), bundleError = RedactOrNull(webView.Bundles.LastError) },
            media = new { attachesMedia = media.AttachesMedia, captureScreenshot = config.CaptureScreenshot, screenshotMaxWidth = config.ScreenshotMaxWidth, screenshotQuality = Math.Round(config.ScreenshotQuality, 2), captureGif = config.CaptureGif, animationFormat = config.AnimationFormat.ToString(), gifReplacesScreenshot = config.GifReplacesScreenshot, gifWidth = config.GifWidth, gifFps = config.GifFps, gifSeconds = config.GifSeconds, gifWholeLine = config.GifWholeLine, gifMaxSeconds = config.GifMaxSeconds, avifCrf = config.AvifCrf, webpQuality = config.WebpQuality, ffmpegDetected = ffmpegPath is not null, ffmpegAv1Encoder = ffmpegCaps.Av1, ffmpegWebp = ffmpegCaps.Webp, framesError = RedactOrNull(media.Frames.Error), ttsMode = config.TtsMode.ToString(), ttsEnabled = media.Tts.Enabled, ttsInjectOst = config.TtsInjectOst, ttsOstBalance = config.TtsOstBalance.ToString(), ttsOstCustomLevel = Math.Round(config.TtsOstCustomLevel, 2), ttsOstRespectMute = config.TtsOstRespectMute, translationEnabled = config.TranslationEnabled, useOfficialTranslation = config.UseOfficialTranslation, translationProvider = config.TranslationProvider.ToString(), standaloneAnkiPrefer = config.StandaloneAnki.PreferStandalone, standaloneAnkiConfigured = !string.IsNullOrWhiteSpace(config.StandaloneAnki.Deck) && !string.IsNullOrWhiteSpace(config.StandaloneAnki.Model), standaloneAnkiDuplicateBehavior = config.StandaloneAnki.DuplicateBehavior, ankiApiKeyConfigured = !string.IsNullOrWhiteSpace(config.AnkiConnectApiKey) },
            voiceAndAudio = new { recordVoiceLines = config.RecordVoiceLines, recorderRunning = media.Recorder?.Running ?? false, audioRecorderMode = media.Recorder?.Mode.ToString() ?? "Off", recorderError = RedactOrNull(media.Recorder?.Error), voiceBgmMixMode = config.VoiceBgmMixMode.ToString(), voiceOstVolume = Math.Round(config.VoiceOstVolume, 2), voiceOstRespectMute = config.VoiceOstRespectMute, voiceHooksActive = media.Voices.HooksActive, loadHookActive = media.Voices.LoadHookActive, playHookActive = media.Voices.PlayHookActive, voicePoolAvailable = media.Voices.PoolAvailable, knownVoiceCount = media.Voices.KnownVoiceCount, voiceDetectionMode = media.Voices.DetectionModeSummary, lastVoicePath = media.Voices.LastVoicePath, lastVoiceLanguageIndependent = media.Voices.LastVoiceLanguageIndependent, bgmTrack = media.Bgm.LastSnapshot?.FilePath, bgmElapsedSeconds = media.Bgm.LastSnapshot is { } bgmSnap ? (double?)Math.Round(bgmSnap.ElapsedSeconds, 1) : null, bgmEngineClock = media.Bgm.LastSnapshot?.FromEngineClock, bgmMuted = media.Bgm.BgmMutedInGame, inGameMusicVolume = Math.Round(bgmMix.MusicVolume, 3), inGameVoiceVolume = Math.Round(bgmMix.VoiceVolume, 3), pronunciationVolume = Math.Round(config.AudioVolume, 2), autoPlayAudio = config.AutoPlayAudio, audioError = RedactOrNull(audio.LastError) },
            captureAndUi = new { setupStyle = config.SetupStyle.ToString(), tokenizedHover = config.TokenizedHover, scanModifier = config.ScanModifier.ToString(), scanLength = config.ScanLength, maxResults = config.MaxResults, maxPopupDepth = config.MaxPopupDepth, nativeHover = config.NativeTextHover, nativeChatHover = config.NativeChatHover, nativeSpeechBubbleHover = config.NativeSpeechBubbleHover, nativeOtherTextHover = config.NativeOtherTextHover, lastHoveredAddon = nativeHover.LastHoveredAddon, focusedAddonName = nativeHover.FocusedAddonName, nativeHoverError = RedactOrNull(nativeHover.LastError), captureTalk = config.CaptureTalk, captureBattleTalk = config.CaptureBattleTalk, captureChat = config.CaptureChat, talkVisible = capture.TalkVisible, floatingSubtitleVisible = nativeHover.SubtitleVisible, battleTalkVisible = capture.BattleTalkVisible, cutsceneDrawingEnabled = DalamudServices.PluginInterface.UiBuilder.DisableCutsceneUiHide, lastCapturedSource = capture.Current?.Source.ToString(), lastCapturedCharacterCount = capture.Current?.Text.Length ?? 0, readerEnabled = config.ReaderEnabled, blurVoicedDialogue = config.BlurVoicedDialogue, voicedBlurExceptNonSpoken = config.VoicedBlurExceptNonSpoken, voicedBlurIncludeBattleTalk = config.VoicedBlurIncludeBattleTalk, controllerEnabled = config.ControllerEnabled, controllerActive = gamepad.Active, freezeFrameActive = freezeFrame.Active, popupsAnyOpen = popups.AnyOpen, npcPicturesAvailable = popups.NpcImages.Available, themeError = RedactOrNull(popups.Themes.Error) },
            publisher = new { enabled = config.PublishEnabled, port = config.PublishPort, listening = publisher.Listening, clients = publisher.ClientCount, error = RedactOrNull(publisher.Error) },
            stats = new { version = stats.Version, days = statsDiag.Days, sessionLines = statsDiag.SessionLines, sessionChars = statsDiag.SessionChars, sessionLookups = statsDiag.SessionLookups, wordDetails = statsDiag.WordDetails, importedKeys = statsDiag.ImportedKeys, pendingCsvRows = statsDiag.PendingCsvRows, pendingSqliteRows = statsDiag.PendingSqliteRows, pendingSqliteCards = statsDiag.PendingSqliteCards, dirty = statsDiag.Dirty, writeHistoryCsv = config.StatsWriteHistoryCsv, writeTidepoolSqlite = config.StatsWriteTidepoolSqlite, msqQuestsLoaded = msqResolver.Index?.Quests.Count ?? 0, msqLoading = msqResolver.IsLoading, msqError = RedactOrNull(msqResolver.LoadError) },
        })!;
    }

    public static string[] BuildSummaryLines(HachidoriService service, NativeTextHover nativeHover, WebViewPopupController webView, MediaMiner media, FfxivMsqResolver msqResolver)
    {
        var ui = GameUiInterop.InspectHealth();
        var talk = ui.TalkVisible ? $"Talk visible (body={ui.TalkBodyResolved}, speaker={ui.TalkSpeakerResolved})" : "Talk hidden";
        var chat = ui.ChatLogVisible ? $"ChatLog visible (tab={ui.SelectedChatTab}, panels={ui.ChatPanelCount})" : $"ChatLog hidden (panels={ui.ChatPanelCount})";
        var bubbles = ui.SpeechBubbleAddonCount > 0 ? $"bubbles={ui.SpeechBubbleAddonCount} ({ui.SpeechBubbleAddons})" : "bubbles=0";
        var relay = service.Link.Connected ? $"connected v{service.Link.HostVersion} (proto v{service.Link.PeerProtocolVersion}, dicts={service.Link.DictionaryCount}, caps={service.Link.HostCapabilities.Length})" : $"disconnected ({service.Link.Error ?? "not linked"}; backend={service.Backend.Name})";
        var wv = webView.Active ? $"active v{webView.LoadedVersion} (smokeTest={webView.SmokeTestPassed}, fallbackSelector={webView.UsedFallbackSelector})" : $"inactive ({webView.LastError ?? webView.StatusText})";
        var msq = msqResolver.Index is { } idx ? $"{idx.Quests.Count} quests across {ExpansionEstimates.All.Count} expansions" : msqResolver.LoadError is { } err ? $"error: {err}" : msqResolver.IsLoading ? "loading" : "not loaded";
        return
        [
            $"[Hachidori Diag] UI: {talk}; {chat}; {bubbles}; hoverRegions={nativeHover.RegionCount}{(nativeHover.LastError is { } he ? $"; err={he}" : "")}",
            $"[Hachidori Diag] Voice: {media.Voices.DetectionModeSummary} (hooks={media.Voices.LoadHookActive}/{media.Voices.PlayHookActive}, pool={media.Voices.PoolAvailable})",
            $"[Hachidori Diag] WebView2: {wv}", $"[Hachidori Diag] Relay: {relay}", $"[Hachidori Diag] MSQ: {msq}",
        ];
    }

    private static object CacheDto(CacheMetric m) => new { count = m.Count, limit = m.Limit, hits = m.Hits, misses = m.Misses, hitRatePercent = m.Hits + m.Misses > 0 ? (double?)Math.Round(m.Hits * 100.0 / (m.Hits + m.Misses), 1) : null, evictions = m.Evictions, clears = m.Clears };

    private static object TryInspectUiHealth()
    {
        try { var ui = GameUiInterop.InspectHealth(); return new { talkVisible = ui.TalkVisible, talkBodyResolved = ui.TalkBodyResolved, talkSpeakerResolved = ui.TalkSpeakerResolved, chatLogVisible = ui.ChatLogVisible, chatPanelCount = ui.ChatPanelCount, selectedChatTab = ui.SelectedChatTab, speechBubbleAddonCount = ui.SpeechBubbleAddonCount, speechBubbleAddons = ui.SpeechBubbleAddons }; }
        catch (Exception ex) { return new { error = ex.GetType().Name }; }
    }

    private static string? RedactOrNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : DiagnosticLog.Redact(text);
}
