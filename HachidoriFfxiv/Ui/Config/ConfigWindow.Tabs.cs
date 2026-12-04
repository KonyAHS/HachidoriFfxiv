using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;

namespace HachidoriFfxiv.Ui;

public sealed partial class ConfigWindow
{
    private void DrawPopupTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("popup-scan", "Hover & Scanning", () =>
        {
            Checkbox("Hover game text", () => config.NativeTextHover, v => config.NativeTextHover = v);
            FlowCheckbox("Include chat", () => config.NativeChatHover, v => config.NativeChatHover = v, 18 * scale);
            FlowCheckbox("Speech bubbles", () => config.NativeSpeechBubbleHover, v => config.NativeSpeechBubbleHover = v, 18 * scale);
            S("scan-mod", "freeze-key");
            if (!Advanced) return;
            AdvancedDivider();
            Checkbox("Whole-word hover (tokenizer)", () => config.TokenizedHover, v => config.TokenizedHover = v);
            FlowCheckbox("Other native windows (exp.)", () => config.NativeOtherTextHover, v => config.NativeOtherTextHover = v, 14 * scale);
            Checkbox("Japanese characters only", () => config.ScanOnlyJapanese, v => config.ScanOnlyJapanese = v);
            FlowCheckbox("Personal dictionary", () => config.UsePersonalDictionary, v => config.UsePersonalDictionary = v, 14 * scale);
            S("scan-len", "max-res", "max-depth");
            Checkbox("Show hover target boxes (debug)", () => config.NativeHoverDebug, v => config.NativeHoverDebug = v);
            if (config.NativeHoverDebug) { ImGui.TextDisabled($"Targets under mouse: {nativeHover.RegionCount}"); if (nativeHover.LastError is { } err) ImGui.TextWrapped(err); }
        }, ConfigStyle.Primary, config.NativeTextHover ? "ON" : "OFF", config.NativeTextHover ? ConfigStyle.Primary : ConfigStyle.Muted);

        ConfigStyle.Card("popup-look", "Look, Renderer & Size", () =>
        {
            S("renderer");
            if (config.FollowHachidoriTheme) S("theme", "variant");
            DrawRendererStatus();
            ImGui.Spacing();
            S("pop-w", "pop-h", "pop-font");
            if (!config.FollowHachidoriTheme || !config.FollowHachidoriOpacity) S("pop-alpha");
            if (!Advanced) return;
            AdvancedDivider();
            S("hide-delay");
            Checkbox("Hide popup when mouse leaves", () => config.AutoHideRootPopup, v => config.AutoHideRootPopup = v);
            if (!config.FollowHachidoriTheme) return;
            S("follow-alpha", "apply-css");
            if (PlatformInfo.Current.SupportsWebView2Overlay) S("auto-sync-wv", "wv-bundle");
            S("extra-css");
        }, ConfigStyle.Secondary, webView is { Active: true } ? "WEBVIEW2" : "BUILT-IN", ConfigStyle.Secondary);

        ConfigStyle.Card("popup-contents", "Contents & Audio", () =>
        {
            ConfigStyle.Grid("##popup-contents-grid", 180f,
                () => { Checkbox("Frequencies", () => config.ShowFrequencies, v => config.ShowFrequencies = v); Checkbox("Dictionary names", () => config.ShowDictionaryNames, v => config.ShowDictionaryNames = v); },
                () => { Checkbox("Pitch accent", () => config.ShowPitchAccent, v => config.ShowPitchAccent = v); Checkbox("Auto-play audio", () => config.AutoPlayAudio, v => config.AutoPlayAudio = v); });
            S("audio-vol");
            if (!Advanced) return;
            AdvancedDivider();
            ConfigStyle.Grid("##popup-adv-grid", 180f,
                () => { Checkbox("Deinflection trace", () => config.ShowInflections, v => config.ShowInflections = v); Checkbox("Definition tags", () => config.ShowDefinitionTags, v => config.ShowDefinitionTags = v); Checkbox("Attribution", () => config.ShowAttribution, v => config.ShowAttribution = v); },
                () => { Checkbox("Lookup counts", () => config.ShowLookupCounts, v => config.ShowLookupCounts = v); Checkbox("Honour lookup blur", () => config.HonourDefinitionBlur, v => config.HonourDefinitionBlur = v); });
        }, ConfigStyle.Primary);
    }

    private void DrawRendererStatus()
    {
        if (webView is { PlatformSupported: true } && config.UseWebViewPopup && config.FollowHachidoriTheme)
        {
            if (webView.Active) ImGui.TextColored(ConfigStyle.Muted, $"Hachidori Web v{webView.LoadedVersion} active.");
            else if (!webView.RuntimeAvailable) ImGui.TextColored(ConfigStyle.Emphasis, "WebView2 Runtime missing — using built-in renderer.");
            else if (webView.Bundles.Syncing) ImGui.TextColored(ConfigStyle.Primary, "Syncing Hachidori Web bundle…");
            else ImGui.TextColored(ConfigStyle.Emphasis, $"Built-in fallback ({webView.StatusText}).");
            if (webView.LastError is { Length: > 0 } wvErr) ImGui.TextColored(ConfigStyle.Bad, wvErr);
            if (Advanced || !webView.Active) using (ImRaii.Disabled(webView.Bundles.Syncing)) if (ImGui.SmallButton("Sync Web UI")) _ = webView.SyncBundleNowAsync(force: true);
        }
        else if (webView is not { Active: true } && themes.Error is { } themeErr) ImGui.TextColored(ConfigStyle.Bad, $"Theme error: {themeErr}");
    }

    private void DrawMiningTab()
    {
        var (scale, source, keepGsm) = (ImGuiHelpers.GlobalScale, ActiveSource, config.SetupStyle == SetupStyle.KeepGsm);
        if (keepGsm)
            ConfigStyle.Card("mining-gsm-link", "Using GameSentenceMiner (GSM)", () => { if (ConfigStyle.AccentButton("Open GSM Tab", ConfigStyle.Primary)) pendingSelectTab = "GSM"; },
                ConfigStyle.Secondary, config.PublishEnabled ? "FEED ON" : "KEEP GSM", ConfigStyle.Primary, "Built-in capture is collapsed so GSM doesn't duplicate media. Configure GSM feed & imports in the GSM tab.");

        ConfigStyle.Card("mining-media", "Card Media", () =>
        {
            S("visual-cap");
            if (media.Frames.Error is { } frameErr) ImGui.TextColored(ConfigStyle.Emphasis, frameErr);
            if (config.CaptureGif)
            {
                using var indent = ImRaii.PushIndent();
                var keepStill = !config.GifReplacesScreenshot;
                if (ImGui.Checkbox("Also keep still screenshot (uses separate GIF field)", ref keepStill)) { config.GifReplacesScreenshot = !keepStill; config.Save(); }
                S("gif-whole");
                var usingGifFallback = config.AnimationFormat == AnimationFormat.Gif;
                if (!usingGifFallback)
                {
                    var ffmpeg = media.FfmpegPath;
                    var caps = ffmpeg is null ? default : Ffmpeg.Capabilities(ffmpeg);
                    if (!(config.AnimationFormat == AnimationFormat.Avif ? caps.Av1 is not null : caps.Webp))
                    {
                        usingGifFallback = ffmpeg is null || !caps.Webp;
                        ImGui.TextColored(ConfigStyle.Emphasis, ffmpeg is null ? "FFmpeg not found — saving GIF until installed." : "Installed FFmpeg lacks AV1/WebP support — falling back.");
                        if (ffmpeg is null)
                        {
                            var dlLabel = ffmpegDownloading ? "Downloading…" : "Download FFmpeg";
                            UiLayout.FlowSameLine(UiLayout.ButtonWidth(dlLabel), 8 * scale);
                            using (ImRaii.Disabled(ffmpegDownloading)) if (ConfigStyle.AccentButton(dlLabel, ConfigStyle.Emphasis)) StartManagedFfmpegDownload();
                        }
                    }
                    else if (Advanced) ImGui.TextDisabled($"FFmpeg: {ffmpeg}");
                }
                if (config.GifWholeLine && usingGifFallback) ImGui.TextColored(ConfigStyle.Emphasis, "Full-line GIFs can be large (10–25 MB) — AVIF or WebP with FFmpeg is recommended.");
            }

            ImGui.Spacing();
            S("sent-audio");
            if (config.RecordVoiceLines)
            {
                if (!PlatformInfo.Current.SupportsProcessAudioLoopback && media.Voices.HooksActive) ImGui.TextColored(ConfigStyle.Good, "Extracting clean dialogue + OST directly from FFXIV files (no background app bleed).");
                else if (media.Recorder is { } rec)
                {
                    if (rec.Error is { } audioErr) ImGui.TextColored(ConfigStyle.Emphasis, audioErr);
                    else if (rec.Running && rec.Mode == GameAudioCaptureMode.SystemLoopback) ImGui.TextColored(ConfigStyle.Emphasis, "Capturing system audio (lower other apps for clean clips).");
                    else if (rec.Running && !media.Voices.HooksActive) ImGui.TextColored(ConfigStyle.Emphasis, $"Voice detection fallback: {media.Voices.DetectionModeSummary}.");
                }
            }

            if (config.TtsMode != TtsMode.Off)
            {
                using var indent = ImRaii.PushIndent();
                S("tts-url", "tts-spk");
                if (config.TtsMode == TtsMode.Custom) Toggle("POST JSON {text, speaker}", config.TtsPost, v => config.TtsPost = v);
                S("tts-ost");
                if (config.TtsInjectOst)
                {
                    if (!config.TtsOstMatchInGameMix) S("tts-ost-vol"); else DrawInGameMixStatus(forTts: true);
                    if (Advanced) { S("tts-ost-match"); if (!config.TtsOstMatchInGameMix) S("tts-ost-mute"); DrawCurrentOstStatus(); }
                }
                if (ImGui.SmallButton("Test TTS")) { mediaTest = "Speaking…"; _ = TestTtsAsync(); }
            }

            ImGui.Spacing(); S("anki-toast");
            if (!Advanced) return;
            AdvancedDivider();
            if (config.CaptureScreenshot) S("shot-w", "shot-q");
            if (config.CaptureGif) { if (config.GifWholeLine) S("gif-max-s"); S("avif-crf", "webp-q", "ffmpeg"); }
            if (config.RecordVoiceLines)
            {
                S("voice-mix");
                if (config.VoiceBgmMixMode == VoiceBgmMixMode.CustomOstMix) { using var indent = ImRaii.PushIndent(); S("voice-ost-vol", "voice-ost-mute"); }
                DrawInGameMixStatus(); S("voice-ratio", "max-line-s");
            }
        }, ConfigStyle.Primary, subtitle: "What gets attached when you mine a word from a popup.", defaultOpen: !keepGsm);

        ConfigStyle.Card("mining-anki-map", "Anki Card Mapping", () =>
        {
            ankiMapper.Draw(Advanced, source);
            if (Advanced) { AdvancedDivider(); S("anki-url", "anki-key"); }
        }, ConfigStyle.Secondary, ankiMapper.Connected ? "READY" : "OFFLINE", ankiMapper.Connected ? ConfigStyle.Good : ConfigStyle.Emphasis, defaultOpen: !keepGsm);

        ConfigStyle.Card("mining-translation", "AI Sentence Translation", DrawTranslationSection, ConfigStyle.Secondary, config.TranslationEnabled ? "ON" : null, ConfigStyle.Emphasis, defaultOpen: config.TranslationEnabled);
        if (mediaTest is not null) { ImGui.Spacing(); ImGui.TextColored(mediaTest.Contains("failed", StringComparison.OrdinalIgnoreCase) ? ConfigStyle.Bad : ConfigStyle.Good, mediaTest); }
    }

    private void DrawGsmTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("gsm-import", "Import from GameSentenceMiner", () =>
        {
            using (ImRaii.Disabled(gsmImporting))
            {
                if (ConfigStyle.AccentButton("Import Settings from GSM", ConfigStyle.Primary)) ImportGsmSettings();
                UiLayout.FlowSameLine(UiLayout.ButtonWidth("Browse config.json…"), 6 * scale);
                if (ImGui.Button("Browse config.json…")) StartBrowseGsmConfigImport();
            }
            HelpMarker(PlatformInfo.Current.IsWine
                ? "Reads GameSentenceMiner's config.json automatically from ~/.config/GameSentenceMiner (or ~/Library/Application Support/GameSentenceMiner on macOS), or browse to a custom path."
                : "Reads GameSentenceMiner's config.json automatically from %APPDATA%\\GameSentenceMiner, or browse to a portable install.");
            if (gsmNotice is not null)
            {
                ImGui.Spacing();
                using (ImRaii.PushColor(ImGuiCol.Text, gsmNoticeIsError ? ConfigStyle.Bad : ConfigStyle.Good)) ImGui.TextWrapped(gsmNotice);
                if (!gsmNoticeIsError && gsmImportedCardMapping && ImGui.SmallButton("Open Anki Card Mapping (Mining)")) pendingSelectTab = "Mining";
            }
        }, ConfigStyle.Primary, gsmImportedCardMapping ? "IMPORTED" : null, ConfigStyle.Good,
            "Copies your GSM Anki Card Mapping (note type, fields, audio/image/translation targets), AI translation provider & keys, AnkiConnect URL, and FFmpeg path.");

        ConfigStyle.Card("gsm-bridge", "Live Text Feed (WebSocket Bridge)", () =>
        {
            DrawGsmBridgeSection(scale);
            if (config.PublishEnabled && ((config.PublishTalk && !config.CaptureTalk) || (config.PublishBattleTalk && !config.CaptureBattleTalk) || (config.PublishChat && !config.CaptureChat)))
                ImGui.TextColored(ConfigStyle.Emphasis, "A selected feed source is turned off in the Reader tab, so it won't be sent.");
        }, ConfigStyle.Secondary, config.PublishEnabled ? (publisher.ClientCount > 0 ? "CONNECTED" : "LISTENING") : "OFF",
            config.PublishEnabled ? (publisher.ClientCount > 0 ? ConfigStyle.Good : ConfigStyle.Primary) : ConfigStyle.Muted,
            "Sends live FFXIV text to GameSentenceMiner over localhost WebSocket. Nothing leaves this PC.");
    }

    private void DrawTranslationSection()
    {
        Toggle("Enable AI sentence translation", config.TranslationEnabled, v => config.TranslationEnabled = v);
        if (!config.TranslationEnabled) return;
        using var indent = ImRaii.PushIndent();
        S("tl-prov");
        var s = media.Translator.Settings(config.TranslationProvider);
        var cli = config.TranslationProvider is TranslationProvider.Codex or TranslationProvider.ClaudeCode;
        if (cli) ImGui.TextColored(ConfigStyle.Muted, config.TranslationProvider == TranslationProvider.Codex ? "Uses your local `codex exec` login (read-only)." : "Uses your local `claude -p` login (no tools).");
        else if (config.TranslationProvider is not (TranslationProvider.Ollama or TranslationProvider.LmStudio)) TextInput("API key", () => s.ApiKey, v => s.ApiKey = v, 512, 240f, 110f, flags: ImGuiInputTextFlags.Password);
        if (config.TranslationProvider != TranslationProvider.DeepL) TextInput("Model", () => s.Model, v => s.Model = v, 256, 240f, 110f, cli ? "blank: CLI default" : "");
        if (ImGui.SmallButton("Test translation")) { mediaTest = "Translating…"; _ = TestTranslationAsync(); }
        if (!Advanced) return;

        AdvancedDivider();
        if (!cli && config.TranslationProvider != TranslationProvider.DeepL) TextInput("Backup model", () => s.BackupModel, v => s.BackupModel = v, 256, 240f, 110f);
        if (!cli) TextInput("API address", () => s.Url, v => s.Url = v, 512, 260f, 110f, Translator.Defaults[config.TranslationProvider].Url);
        if (config.TranslationProvider == TranslationProvider.OpenAI) TextInput("Reasoning effort", () => s.ReasoningEffort, v => s.ReasoningEffort = v, 32, 200f, 100f, "blank, low, medium, high");
        if (config.TranslationProvider == TranslationProvider.DeepL) { TextInput("DeepL target language", () => config.DeepLTargetLanguage, v => config.DeepLTargetLanguage = v, 16, 160f, 90f); return; }
        if (cli) TextInput("CLI path", () => config.TranslationProvider == TranslationProvider.Codex ? config.CodexPath : config.ClaudeCodePath, v => { if (config.TranslationProvider == TranslationProvider.Codex) config.CodexPath = v; else config.ClaudeCodePath = v; }, 512, 240f, 110f, "blank: auto-detect");
        S("tl-lang");
        var kind = config.UseCannedTranslationPrompt ? 0 : config.UseCannedContextPrompt ? 1 : 2;
        Combo("Prompt", kind, ["Canned translation prompt", "Canned context prompt", "Custom prompt"], k => { config.UseCannedTranslationPrompt = k == 0; config.UseCannedContextPrompt = k == 1; config.Save(); }, 240f, 110f);
        if (kind == 2)
        {
            var custom = config.CustomTranslationPrompt;
            if (ImGui.InputTextMultiline("##custom-prompt", ref custom, 8192, new Vector2(-1, 70 * ImGuiHelpers.GlobalScale))) config.CustomTranslationPrompt = custom;
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }
        S("tl-ctx");
        if (!cli) S("tl-temp", "tl-topp", "tl-tok");
    }

    private void DrawGsmBridgeSection(float scale)
    {
        Checkbox("Publish game text to GSM (WebSocket feed)", () => config.PublishEnabled, v => config.PublishEnabled = v);
        HelpMarker("Sends live FFXIV lines over localhost WebSocket so you can keep using GameSentenceMiner alongside native hover.");
        if (!config.PublishEnabled) return;
        using var indent = ImRaii.PushIndent();

        var preset = Array.FindIndex(PublishPresets, p => p.Talk == config.PublishTalk && p.Battle == config.PublishBattleTalk && p.Popups == config.PublishPopups && p.Chat == config.PublishChat);
        var custom = preset < 0 || customPublishSources;
        Combo("Feed scope", custom ? PublishPresets.Length : preset, PublishPresets.Select(static p => p.Name).Append("Custom").ToArray(), sel =>
        {
            if (!(customPublishSources = sel >= PublishPresets.Length)) { var p = PublishPresets[sel]; (config.PublishTalk, config.PublishBattleTalk, config.PublishPopups, config.PublishChat) = (p.Talk, p.Battle, p.Popups, p.Chat); Changed(true); }
        }, 240f, 120f);
        if (Advanced || custom)
        {
            Checkbox("Dialogue & subtitles", () => config.PublishTalk, v => config.PublishTalk = v);
            FlowCheckbox("Battle talk", () => config.PublishBattleTalk, v => config.PublishBattleTalk = v, 12 * scale);
            Checkbox("Popups & choices", () => config.PublishPopups, v => config.PublishPopups = v);
            FlowCheckbox("Chat", () => config.PublishChat, v => config.PublishChat = v, 12 * scale);
        }
        Checkbox("Prepend speaker name", () => config.PublishSpeaker, v => config.PublishSpeaker = v);

        var portIdx = Array.FindIndex(PublishPorts, p => p.Port == config.PublishPort);
        var customPort = portIdx < 0 || customPublishPort;
        Combo("WebSocket slot", customPort ? PublishPorts.Length : portIdx, PublishPorts.Select(static p => $"{p.Name} ({p.Port})").Append("Custom").ToArray(), sel =>
        {
            if (!(customPublishPort = sel >= PublishPorts.Length)) { config.PublishPort = PublishPorts[sel].Port; Changed(true); }
        }, 200f, 110f);
        if (Advanced || customPort) S("pub-port");

        if (publisher.Error is { } error) ImGui.TextColored(ConfigStyle.Bad, error);
        else if (publisher.Listening) ImGui.TextColored(publisher.ClientCount > 0 ? ConfigStyle.Good : ConfigStyle.Muted, publisher.ClientCount == 0 ? $"Listening on localhost:{config.PublishPort} — waiting for GSM…" : $"GSM connected ({publisher.ClientCount} client)");
        using (ImRaii.Disabled(publisher.ClientCount == 0)) { UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Send test line"), 10 * scale); if (ImGui.SmallButton("Send test line")) publisher.SendTest(); }
    }

    private void DrawPerformanceTab()
    {
        var (scale, supportsWv) = (ImGuiHelpers.GlobalScale, webView?.PlatformSupported ?? false);
        var (detected, est) = (PerformancePresets.Detect(config), PerformancePresets.Estimate(config, supportsWv));

        ConfigStyle.Card("perf-presets", "Performance Presets", () =>
        {
            void ApplyPerf(PerformancePreset p, string msg) { PerformancePresets.Apply(config, p); ApplyPerformanceChange(); resetNotice.Set(msg); }
            ConfigStyle.PresetTileRow(150f,
                ("##perf-low", "Low / Steam Deck", $"Built-in UI · No anim.\nSmall caches (~{PerformancePresets.EstimateForPreset(config, PerformancePreset.Low, supportsWv).TotalMb} MB).", detected == PerformancePreset.Low, () => ApplyPerf(PerformancePreset.Low, "Applied Low / Steam Deck performance preset.")),
                ("##perf-bal", "Balanced", $"On-demand clips.\nBalanced (~{PerformancePresets.EstimateForPreset(config, PerformancePreset.Balanced, supportsWv).TotalMb} MB).", detected == PerformancePreset.Balanced, () => ApplyPerf(PerformancePreset.Balanced, "Applied Balanced performance preset.")),
                ("##perf-high", "High / Instant", $"Pre-encoded clips.\nFast mine (~{PerformancePresets.EstimateForPreset(config, PerformancePreset.High, supportsWv).TotalMb} MB).", detected == PerformancePreset.High, () => ApplyPerf(PerformancePreset.High, "Applied High / Instant performance preset.")));
        }, ConfigStyle.Primary, detected.ToString().ToUpperInvariant(), detected == PerformancePreset.Custom ? ConfigStyle.Emphasis : ConfigStyle.Primary,
            "Choose a baseline for your hardware. Turn on Show advanced to fine-tune individual cache sizes.");

        var (shots, shotBytes, replays, replayBytes) = media.Timeline.CacheStats();
        var (clips, clipBytes) = media.ClipCacheStats();
        ConfigStyle.Card("perf-live", "Footprint & Live Caches", () =>
        {
            static void Cell(string heading, string value, Vector4? col, string sub) { ImGui.PushTextWrapPos(0f); ImGui.TextColored(ConfigStyle.Muted, heading); if (col is { } c) ImGui.TextColored(c, value); else ImGui.TextUnformatted(value); ImGui.TextDisabled(sub); ImGui.PopTextWrapPos(); }
            ConfigStyle.Grid("##perf-summary", 165f,
                () => Cell("In-Game Buffers", $"~{est.PluginProcessMb} MB", ConfigStyle.Primary, $"Voice {est.VoiceBufferMb} · Anim {est.AnimationBufferMb} · Caches {est.LineCachesMb + est.LookupCachesMb} MB"),
                () => Cell("WebView2 Process", est.WebViewMb > 0 ? $"~{est.WebViewMb} MB" : "Off (0 MB)", est.WebViewMb > 0 ? ConfigStyle.Secondary : ConfigStyle.Good, est.WebViewMb > 0 ? "Separate OS process" : "Using built-in ImGui"),
                () => Cell("Live Cached Items", $"{service.LookupCacheCount} lookups · {service.AudioCacheCount} audio", null, $"{shots} shots ({ConfigStyle.FormatBytes(shotBytes)}) · {clips} clips ({ConfigStyle.FormatBytes(clipBytes)}) · {replays} voices ({ConfigStyle.FormatBytes(replayBytes)})"));
            ImGui.Spacing();
            if (ConfigStyle.AccentButton("Clear All Caches Now", ConfigStyle.Emphasis)) { service.ClearCache(); media.ClearCaches(); resetNotice.Set("Cleared lookup, audio, screenshot, voice replay, and clip caches."); }
        }, ConfigStyle.Secondary, $"~{est.TotalMb} MB EST.");

        ConfigStyle.Card("perf-quick", "Quick Performance Controls", () =>
        {
            S("renderer", "clip-mode"); ImGui.Spacing();
            Toggle("Cache line screenshots", config.CacheLineScreenshots, v => { config.CacheLineScreenshots = v; media.ApplyPerformanceSettings(); });
            UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Cache voice replays"), 18 * scale);
            Toggle("Cache voice replays", config.CacheReplayAudio, v => { config.CacheReplayAudio = v; media.ApplyPerformanceSettings(); });
        }, ConfigStyle.Primary);

        if (!Advanced) return;
        ConfigStyle.Card("perf-adv-caches", "Cache Sizes & Buffer Limits (Advanced)", () =>
        {
            ConfigStyle.SubHeading("Dictionary & Pronunciation Caches", ConfigStyle.Primary);
            S("c-lookup", "c-seg", "c-audio");
            ConfigStyle.SubHeading("Dialogue, Voice & Clip Buffers", ConfigStyle.Secondary);
            if (config.CacheLineScreenshots) S("c-shots");
            if (config.CacheReplayAudio) S("c-replays");
            S("c-clips", "c-enc", "c-vbuf", "hist-sz");
            if (config.CaptureGif)
            {
                ConfigStyle.SubHeading("Animation Dimensions", ConfigStyle.Secondary);
                S("gif-whole", "gif-w", "gif-fps", config.GifWholeLine ? "gif-max-s" : "gif-s");
            }
        }, ConfigStyle.Emphasis, subtitle: "Set any cache size to 0 to disable that cache.");
    }

    private void DrawKeyboardMouseKeybinds()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("kb-km-hover", "Hover & Tooltip Hotkeys", () =>
        {
            S("scan-mod", "freeze-key");
        }, ConfigStyle.Primary, subtitle: "Keyboard and mouse triggers for scanning text and freezing transient tooltips.");

        ConfigStyle.Card("kb-km-global", "Global Shortcuts (Keyboard, Mouse & Back Paddles)", () =>
        {
            S("ctrl-tkey", "ctrl-rkey", "ctrl-bkey");
        }, ConfigStyle.Secondary, subtitle: "Single-press OS shortcuts work even outside controller mode. Ideal for extra mouse buttons or Steam Deck / controller back paddles mapped to F13–F24.");

        ConfigStyle.Card("kb-km-macros", "Chat Commands & FFXIV Macros", () =>
        {
            (string Cmd, string Desc)[] macros =
            [
                ("/hachidori pad", "Toggle controller reading mode"),
                ("/hachidori freeze", "Freeze screen & tooltips"),
                ("/hachidori blur", "Toggle voiced dialogue blur"),
                ("/hachidori replay", "Repeat latest line voice"),
                ("/hachidori backlog", "Open dialogue backlog"),
                ("/hachidori reader", "Toggle reader overlay"),
                ("/hachidori stats", "Open immersion stats"),
            ];
            using var tbl = ImRaii.Table("##kb-macros-tbl", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
            if (!tbl.Success) return;
            ImGui.TableSetupColumn("Command", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(138f, 16f, "/hachidori backlog"));
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Copy", ImGuiTableColumnFlags.WidthFixed, UiLayout.SmallButtonWidth("Copy") + 10f * scale);
            foreach (var (cmd, desc) in macros)
            {
                using var id = ImRaii.PushId(cmd);
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextColored(ConfigStyle.Primary, cmd);
                ImGui.TableNextColumn(); ImGui.TextDisabled(desc);
                ImGui.TableNextColumn(); if (ImGui.SmallButton("Copy")) { ImGui.SetClipboardText(cmd); resetNotice.Set($"Copied {cmd}"); }
            }
        }, ConfigStyle.Muted, defaultOpen: false, subtitle: "Paste any command into an FFXIV macro to bind it to your hotbar or cross-hotbar.");
    }

    private void DrawControllerTab()
    {
        var (scale, ps) = (ImGuiHelpers.GlobalScale, config.ControllerPlayStationLabels);
        ConfigStyle.Card("ctrl-activation", "Controller Reading Mode", () =>
        {
            Toggle("Enable controller reading mode", config.ControllerEnabled, v => config.ControllerEnabled = v);
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Visual Keybinds Diagram"), 12 * scale);
            if (ImGui.SmallButton("Visual Keybinds Diagram")) pendingSelectTab = KeybindsTabName;
            if (!config.ControllerEnabled) return;
            UiLayout.FlowSameLine(ImGui.CalcTextSize("Macro:").X + ImGui.CalcTextSize("/hachidori pad").X + UiLayout.SmallButtonWidth("Copy") + 10 * scale, 14 * scale);
            ImGui.TextColored(ConfigStyle.Muted, "Macro:"); ImGui.SameLine(0, 4 * scale);
            ImGui.TextColored(ConfigStyle.Primary, "/hachidori pad"); ImGui.SameLine(0, 6 * scale);
            if (ImGui.SmallButton("Copy")) ImGui.SetClipboardText("/hachidori pad");
            S("ctrl-hold");
            if (!Advanced) return;
            if (config.ControllerHoldButton != GamepadButtons.None) { S("ctrl-trig"); if (config.ControllerTriggerMode == ControllerTriggerMode.Hold) S("ctrl-hold-s"); }
            S("ctrl-tkey");
        }, ConfigStyle.Primary, config.ControllerEnabled ? "ON" : "OFF", config.ControllerEnabled ? ConfigStyle.Primary : ConfigStyle.Muted);

        ConfigStyle.Card("ctrl-replay", "Cutscene Voice Repeat", () =>
        {
            S("ctrl-qrep");
            if (config.ControllerQuickReplayButton != GamepadButtons.None)
            {
                using var indent = ImRaii.PushIndent();
                S("ctrl-qrep-t");
                if (config.ControllerQuickReplayTriggerMode == ControllerTriggerMode.Hold) S("ctrl-hold-s");
                if (Advanced) Checkbox("Only during cutscenes / dialogue", () => config.ControllerQuickReplayCutsceneOnly, v => config.ControllerQuickReplayCutsceneOnly = v);
            }
            if (Advanced) { S("ctrl-rkey"); if (config.ControllerEnabled) S("ctrl-rep-b"); }
        }, ConfigStyle.Secondary, subtitle: "Replay the latest voice line without opening controller mode.");

        ConfigStyle.Card("ctrl-blur", "Voiced Dialogue Blur Toggle", () =>
        {
            S("ctrl-blur-b");
            if (config.ControllerBlurToggleButton != GamepadButtons.None)
            {
                using var indent = ImRaii.PushIndent();
                S("ctrl-blur-a", "ctrl-blur-t");
                if (config.ControllerBlurToggleTriggerMode == ControllerTriggerMode.Hold) S("ctrl-hold-s");
                Checkbox("Only during cutscenes / dialogue##blur-cutscene-only", () => config.ControllerBlurToggleCutsceneOnly, v => config.ControllerBlurToggleCutsceneOnly = v);
            }
            if (Advanced) S("ctrl-bkey");
        }, ConfigStyle.Secondary, config.ControllerBlurToggleButton != GamepadButtons.None ? GamepadNavigator.ButtonComboLabel(config.ControllerBlurToggleButton, ps) : null,
            ConfigStyle.Primary, "Toggle voiced dialogue blur with a controller input without opening controller mode.");

        if (!config.ControllerEnabled) return;
        ConfigStyle.Card("ctrl-behavior", "Display & Behavior", () =>
        {
            ConfigStyle.Grid("##ctrl-flags", 220f,
                () => { Checkbox("Auto-scan under cursor", () => config.ControllerAutoScan, v => config.ControllerAutoScan = v); Checkbox("Show button hints", () => config.ControllerShowHints, v => config.ControllerShowHints = v); },
                () =>
                {
                    Checkbox("PlayStation labels", () => config.ControllerPlayStationLabels, v => config.ControllerPlayStationLabels = v);
                    if (PlatformInfo.Current.IsSteamDeck) { using (ImRaii.Disabled()) { var off = false; ImGui.Checkbox("DualSense/DS4 touchpad", ref off); } UiLayout.Tooltip("Steam Deck trackpads already move the reading cursor automatically via Steam Input mouse."); }
                    else Checkbox("DualSense/DS4 touchpad", () => config.ControllerUseTouchpad, v => config.ControllerUseTouchpad = v);
                });
            if (config.ControllerShowHints) { S("ctrl-hints"); Checkbox("Compact button hints", () => config.ControllerCompactHints, v => config.ControllerCompactHints = v); HelpMarker("Shows only the core actions (move, mine/look up, audio, entry, backlog, exit) so the hints card stays minimal."); }
            if (!config.ControllerAutoScan) S("ctrl-scan-b");
            if (!Advanced) return;
            AdvancedDivider();
            ConfigStyle.Grid("##ctrl-adv-flags", 220f,
                () => { Checkbox("Start in word mode", () => config.ControllerStartInWordMode, v => config.ControllerStartInWordMode = v); Checkbox("Auto-open backlog in cutscenes", () => config.ControllerAutoOpenBacklog, v => config.ControllerAutoOpenBacklog = v); HelpMarker("When opening controller mode during a cutscene with no dialogue box on screen (e.g. during animations after advancing a line), automatically open the backlog at the previous line. Never triggers in freeroam."); Checkbox("Include chat in backlog", () => config.ControllerBacklogIncludeChat, v => config.ControllerBacklogIncludeChat = v); },
                () => { Checkbox("Pin line on auto-advance", () => config.ControllerPinOnAdvance, v => config.ControllerPinOnAdvance = v); Checkbox("Exit when dialogue closes", () => config.ControllerExitWhenDialogueCloses, v => config.ControllerExitWhenDialogueCloses = v); Checkbox("Hide screen tint while active", () => config.ControllerHideScreenTint, v => config.ControllerHideScreenTint = v); HelpMarker("Removes Dalamud's slight dark screen tint while controller reading mode is active."); });
            S("ctrl-speed");
        }, ConfigStyle.Primary);

        if (!Advanced) return;
        ConfigStyle.Card("ctrl-binds", "Remap Controller Buttons (Advanced)", () =>
        {
            (string Lbl, Func<GamepadButtons> Get, Action<GamepadButtons> Set)[] binds =
            [
                ("Look up word", () => config.ControllerScanButton, v => config.ControllerScanButton = v), ("Mine to Anki", () => config.ControllerMineButton, v => config.ControllerMineButton = v),
                ("Play audio", () => config.ControllerAudioButton, v => config.ControllerAudioButton = v), ("Word / char mode", () => config.ControllerWordModeButton, v => config.ControllerWordModeButton = v),
                ("Back / exit", () => config.ControllerBackExitButton, v => config.ControllerBackExitButton = v), ("Previous entry", () => config.ControllerPrevEntryButton, v => config.ControllerPrevEntryButton = v),
                ("Next entry", () => config.ControllerNextEntryButton, v => config.ControllerNextEntryButton = v), ("Dive into popup", () => config.ControllerDiveButton, v => config.ControllerDiveButton = v),
                ("Cycle UI window", () => config.ControllerWindowButton, v => config.ControllerWindowButton = v), ("Dialogue backlog", () => config.ControllerHistoryButton, v => config.ControllerHistoryButton = v),
                ("Replay line voice", () => config.ControllerReplayVoiceButton, v => config.ControllerReplayVoiceButton = v),
            ];
            foreach (var (lbl, get, set) in binds) ButtonCombo(lbl, BindChoices, get, set, width: 190f);
        }, ConfigStyle.Emphasis, defaultOpen: false);
    }

    private void DrawReaderTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("reader-voiced-blur", "Voiced Dialogue & Listening", () =>
        {
            Checkbox("Show indicator when voice line finishes", () => config.ShowVoiceFinishedIndicator, v => config.ShowVoiceFinishedIndicator = v);
            HelpMarker("Shows a small green check pip near the corner of the dialogue box once a voiced clip ends, so you know when it's safe to advance without auto-advance.");
            Checkbox("Blur dialogue box when voiced", () => config.BlurVoicedDialogue, v => config.BlurVoicedDialogue = v);
            if (!config.BlurVoicedDialogue) return;
            using var indent = ImRaii.PushIndent();
            S("blur-nonspk");
            Checkbox("Reveal on mouse hover", () => config.VoicedBlurRevealOnHover, v => config.VoicedBlurRevealOnHover = v);
            FlowCheckbox("Reveal when voice finishes", () => config.VoicedBlurRevealAfterVoice, v => config.VoicedBlurRevealAfterVoice = v, 14 * scale);
            Checkbox("Include battle talk", () => config.VoicedBlurIncludeBattleTalk, v => config.VoicedBlurIncludeBattleTalk = v);
            S("blur-str", "blur-alpha", "ctrl-blur-b");
            if (config.ControllerBlurToggleButton != GamepadButtons.None) { using var blurIndent = ImRaii.PushIndent(); S("ctrl-blur-a"); }
            if (Advanced) { AdvancedDivider(); S("blur-excl"); }
        }, ConfigStyle.Primary, config.BlurVoicedDialogue ? "BLUR ON" : config.ShowVoiceFinishedIndicator ? "INDICATOR" : "OFF",
            config.BlurVoicedDialogue || config.ShowVoiceFinishedIndicator ? ConfigStyle.Primary : ConfigStyle.Muted,
            "Visual voice-finished indicator and optional dialogue blur for listening practice (/hachidori blur).");

        ConfigStyle.Card("reader-overlay", "Reader Overlay", () =>
        {
            Checkbox("Enable reader overlay", () => config.ReaderEnabled, v => config.ReaderEnabled = v);
            FlowCheckbox("Only during dialogue", () => config.ReaderAutoShowWithDialogue, v => config.ReaderAutoShowWithDialogue = v, 14 * scale);
            FlowCheckbox("Show history", () => config.ReaderShowHistory, v => config.ReaderShowHistory = v, 14 * scale);
            S("rdr-anchor", "rdr-font");
            if (!Advanced) return;
            AdvancedDivider();
            Checkbox("Lock window", () => config.ReaderLocked, v => config.ReaderLocked = v);
            FlowCheckbox("Hide text until hovered", () => config.ReaderHideUntilHovered, v => config.ReaderHideUntilHovered = v, 14 * scale);
            S("rdr-alpha");
        }, ConfigStyle.Primary, config.ReaderEnabled ? "ON" : "OFF", config.ReaderEnabled ? ConfigStyle.Primary : ConfigStyle.Muted);

        ConfigStyle.Card("reader-capture", "Captured Text & Player Name", () =>
        {
            Checkbox("Dialogue & cutscenes", () => config.CaptureTalk, v => config.CaptureTalk = v);
            FlowCheckbox("Battle talk", () => config.CaptureBattleTalk, v => config.CaptureBattleTalk = v, 14 * scale);
            FlowCheckbox("Chat", () => config.CaptureChat, v => config.CaptureChat = v, 14 * scale);
            ImGui.Spacing();
            Checkbox("Read character name as katakana", () => config.KatakanaPlayerName, v => config.KatakanaPlayerName = v);
            if (Advanced && config.KatakanaPlayerName) { using var indent = ImRaii.PushIndent(); S("pname-kana"); }
            if (!Advanced || !Section("capture-channels", "Captured Chat Channels", defaultOpen: false)) return;
            using var disabled = ImRaii.Disabled(!config.CaptureChat);
            using var tbl = ImRaii.Table("##chat-channels-grid", UiLayout.FitColumns(UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X, 3, 165f, 6f * scale), ImGuiTableFlags.SizingStretchSame);
            if (!tbl.Success) return;
            foreach (var ch in SelectableChannels)
            {
                ImGui.TableNextColumn();
                var on = config.ChatChannels.Contains(ch);
                if (ImGui.Checkbox(ch.ToString(), ref on)) { if (on) config.ChatChannels.Add(ch); else config.ChatChannels.Remove(ch); Changed(true); }
            }
        }, ConfigStyle.Secondary);
    }

    private void DrawConnectionTab()
    {
        var (scale, source) = (ImGuiHelpers.GlobalScale, ActiveSource);
        Combo("Dictionary source", source == DictionarySource.BuiltIn ? 0 : 1, ["Built-in Dictionaries (local .zip)", "Hachidori Browser Extension"], i => { SelectDictionarySource(i == 0 ? DictionarySource.BuiltIn : DictionarySource.HachidoriBrowser); source = ActiveSource; }, 280f, 140f);

        if (source == DictionarySource.BuiltIn && offline is { } off)
        {
            var localDicts = off.Store.Manifest.Dictionaries.Where(static d => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase)).ToList();
            ConfigStyle.Card("conn-local", "Built-in Dictionaries", () =>
            {
                DrawLocalDictToolbar(scale, off, "Import .zip…", includeFfxiv: true);
                if (Advanced || PlatformInfo.Current.IsWine)
                {
                    var btnW = UiLayout.ButtonWidth("Import") + 10 * scale;
                    ImGui.SetNextItemWidth(MathF.Max(140 * scale, UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X - btnW - 6 * scale));
                    ImGui.InputTextWithHint("##zip-path", PlatformInfo.Current.IsWine ? "Or paste path to a .zip (e.g. ~/Downloads/dict.zip)…" : "Or paste path to a .zip dictionary…", ref zipPathInput, 512);
                    UiLayout.FlowSameLine(btnW, 6 * scale);
                    using (ImRaii.Disabled(off.Importing || string.IsNullOrWhiteSpace(zipPathInput)))
                        if (ImGui.Button("Import##zip-path-go")) { var path = PlatformInfo.Current.NormalizeHostPath(zipPathInput); zipPathInput = string.Empty; _ = off.ImportZipsAsync([path]).ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); }); }
                }
                DrawYomitanImportSection(scale, off);
                if (localDicts.Count == 0) return;
                ImGui.Spacing();
                using var tbl = ImRaii.Table("##local-dicts-tbl", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
                if (!tbl.Success) return;
                var orderBtnsW = UiLayout.SmallButtonWidth("↑") + UiLayout.SmallButtonWidth("↓") + UiLayout.SmallButtonWidth("×") + 22f * scale;
                ImGui.TableSetupColumn("Dictionary", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(70f, 16f, "999.9 MB", "Size"));
                ImGui.TableSetupColumn("Order / Remove", ImGuiTableColumnFlags.WidthFixed, MathF.Max(UiLayout.ColumnWidth(108f, 16f, "Order / Remove"), orderBtnsW));
                foreach (var d in localDicts)
                {
                    using var id = ImRaii.PushId(d.Id);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); var en = d.Enabled; if (ImGui.Checkbox($"{d.Title}##en", ref en)) { off.SetLocalDictionaryEnabled(d.Id, en); service.ClearCache(); }
                    ImGui.TableNextColumn(); ImGui.TextDisabled(ConfigStyle.FormatBytes(d.Bytes));
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton("↑")) { off.MoveLocalDictionary(d.Id, -1); service.ClearCache(); }
                    ImGui.SameLine(0, 2 * scale); if (ImGui.SmallButton("↓")) { off.MoveLocalDictionary(d.Id, 1); service.ClearCache(); }
                    ImGui.SameLine(0, 4 * scale); if (ImGui.SmallButton("×")) { off.RemoveLocalDictionary(d.Id); service.ClearCache(); doctor.RunNow(); }
                }
            }, ConfigStyle.Primary, localDicts.Count > 0 ? $"{localDicts.Count} LOADED" : "EMPTY", localDicts.Count > 0 ? ConfigStyle.Good : ConfigStyle.Emphasis);
        }

        if (source == DictionarySource.HachidoriBrowser)
        {
            ConfigStyle.Card("conn-relay", "Hachidori Browser Extension", () =>
            {
                if (service.Link.Connected) ImGui.TextColored(ConfigStyle.Good, $"Connected to Hachidori v{service.Link.HostVersion} ({service.Link.DictionaryCount} dictionaries).");
                else ImGui.TextColored(ConfigStyle.Muted, service.Link.Error ?? "Waiting for Hachidori Relay in Anki.");
                if (ImGui.Button("Reconnect")) { service.Link.Reconnect(); doctor.RunNow(); }
                if (offline is { } offMode)
                {
                    if (!config.OfflineMode)
                    {
                        UiLayout.FlowSameLine(UiLayout.ButtonWidth("Enable Offline Sync"), 8 * scale);
                        using (ImRaii.Disabled(!service.Link.Connected || offMode.Sync.Running)) if (ImGui.Button("Enable Offline Sync")) _ = offMode.SetUpAsync();
                    }
                    else
                    {
                        UiLayout.FlowSameLine(UiLayout.ButtonWidth("Sync Now"), 8 * scale);
                        using (ImRaii.Disabled(!service.Link.Connected || offMode.Sync.Running)) if (ImGui.Button("Sync Now")) _ = offMode.SyncNowAsync();
                        UiLayout.FlowSameLine(UiLayout.ButtonWidth(confirmRemoveOffline ? "Confirm delete offline copy" : "Delete Offline Copy"), 8 * scale);
                        using (ImRaii.Disabled(offMode.Sync.Running))
                            if (ConfigStyle.ConfirmButton("Delete Offline Copy", "Confirm delete offline copy", ref confirmRemoveOffline, ConfigStyle.Bad with { W = 0.65f }, ImGui.GetStyle().Colors[(int)ImGuiCol.Button], small: false))
                                _ = offMode.RemoveAsync().ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
                    }
                    if (offMode.Sync.Running) ImGui.TextColored(ConfigStyle.Primary, offMode.Sync.Progress ?? "Syncing…");
                    else if (offMode.LastSyncError is { } err) ImGui.TextColored(ConfigStyle.Bad, err);
                    else if (offMode.Store.HasDictionaries) ImGui.TextDisabled($"Offline copy: {offMode.Store.Manifest.Dictionaries.Count} dicts, {ConfigStyle.FormatBytes(offMode.Store.DiskBytes)} (synced {ConfigStyle.FormatAgo(offMode.Store.Manifest.SyncedAt)}).");
                    foreach (var w in offMode.Warnings()) ImGui.TextColored(ConfigStyle.Emphasis, $"! {w}");
                }
                if (service.Link.Connected && service.Dictionaries.ToList() is { Count: > 0 } dicts && ImGui.TreeNode($"Host dictionaries ({dicts.Count})"))
                {
                    foreach (var d in dicts) ImGui.BulletText($"{LookupResult.Str(d["title"])}{(JsonUtil.Bool(d["enabled"], true) ? "" : " (disabled)")}");
                    ImGui.TreePop();
                }
                if (Advanced) { AdvancedDivider(); S("relay-host", "relay-port", "api-port"); }
            }, ConfigStyle.Primary, service.Link.Connected ? "LINKED" : "OFFLINE", service.Link.Connected ? ConfigStyle.Good : ConfigStyle.Emphasis);
        }

        if (Advanced)
            ConfigStyle.Card("conn-diag", "General & Diagnostics (Advanced)", () =>
            {
                S("doc-title"); ImGui.Spacing();
                if (ImGui.SmallButton("Export Debug Log")) { try { exportedLog = exportLogs(); } catch (Exception ex) { exportedLog = $"Export failed: {ex.Message}"; } }
                if (exportedLog is not null) { ImGui.SameLine(0, 8 * scale); if (ImGui.SmallButton("Copy Log Path")) ImGui.SetClipboardText(exportedLog); ImGui.TextWrapped(exportedLog); }
            }, ConfigStyle.Secondary, defaultOpen: false);

        if (dictionaryNotice.TryGet(out var dNotice)) ImGui.TextColored(dictionaryNotice.IsError ? ConfigStyle.Emphasis : ConfigStyle.Muted, dNotice);
    }

    private void DrawLocalDictToolbar(float scale, OfflineMode off, string zipLabel, bool includeFfxiv)
    {
        using (ImRaii.Disabled(off.Importing))
        {
            if (ConfigStyle.AccentButton(zipLabel, ConfigStyle.Primary)) StartBrowseZipImport();
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Import Yomitan settings…"), 6 * scale);
            using (ImRaii.Disabled(yomitanImporting)) if (ImGui.Button("Import Yomitan settings…")) StartBrowseYomitanSettingsImport();
            UiLayout.Tooltip("Import a Yomitan Settings JSON backup (Settings → Backup → Export Settings) to copy your Anki Card Mapping and dictionary priority order.");
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Install JMdict (EN)"), 6 * scale);
            if (ImGui.Button("Install JMdict (EN)")) _ = off.ImportFromUrlAsync(StandaloneDictionaries.StarterJmdictUrl, "JMdict (English)").ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
            UiLayout.Tooltip("Downloads official Yomitan JMdict_english.zip into the built-in dictionary engine.");
            if (includeFfxiv) { UiLayout.FlowSameLine(UiLayout.ButtonWidth("Install FFXIV Dict"), 6 * scale); if (ImGui.Button("Install FFXIV Dict")) _ = off.ImportFromUrlAsync(FfxivDictionary.DownloadUrl, FfxivDictionary.Title).ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); }); }
        }
        if (off.Importing && off.ImportProgress is { } prog) ImGui.TextColored(ConfigStyle.Primary, prog);
        if (off.LastImportError is { } impErr) ImGui.TextColored(ConfigStyle.Bad, impErr);
        else if (off.LastImportSummary is { } impOk) ImGui.TextColored(ConfigStyle.Good, impOk);
    }

    private void DrawYomitanImportSection(float scale, OfflineMode off)
    {
        if (yomitanNotice is not null)
        {
            ImGui.Spacing();
            using (ImRaii.PushColor(ImGuiCol.Text, yomitanNoticeIsError ? ConfigStyle.Bad : ConfigStyle.Good)) ImGui.TextWrapped(yomitanNotice);
            if (!yomitanNoticeIsError && lastYomitanImport is { } imported)
            {
                if (imported.ProfileNames.Count > 1 && lastYomitanJson is { } rawJson)
                {
                    Combo("Yomitan profile##yomitan-prof", imported.SelectedProfileIndex, imported.ProfileNames.ToArray(), idx => { try { ApplyYomitanSettings(rawJson, idx); } catch (Exception ex) { (yomitanNotice, yomitanNoticeIsError) = ($"Profile switch failed: {ex.Message}", true); } }, 180f, 110f);
                    if (imported.HasAnkiMapping) UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Open Card Mapping"), 8 * scale);
                }
                if (imported.HasAnkiMapping && ImGui.SmallButton("Open Card Mapping##yomitan-map")) pendingSelectTab = "Mining";
            }
        }
        if (config.YomitanDictionaries.Count == 0) return;
        var enabledHints = config.YomitanDictionaries.Where(static d => d.Enabled).ToList();
        if (enabledHints.Count == 0) return;
        var locals = off.Store.Manifest.Dictionaries.Where(static d => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase)).ToList();
        var installedCount = enabledHints.Count(h => locals.Any(l => StandaloneDictionaries.MatchesHint(l, h)));

        ImGui.Spacing();
        ConfigStyle.SubHeading(installedCount == enabledHints.Count ? $"Yomitan dictionary order ({installedCount}/{enabledHints.Count} installed)" : $"Yomitan dictionary order ({installedCount}/{enabledHints.Count} installed — import remaining .zip files)", installedCount == enabledHints.Count ? ConfigStyle.Good : ConfigStyle.Emphasis);
        if (locals.Count > 0)
        {
            if (ImGui.SmallButton("Re-apply Yomitan order##yomitan-reorder")) { var matched = off.ApplyYomitanDictionaryOrder(); service.ClearCache(); (yomitanNotice, yomitanNoticeIsError) = ($"Re-applied Yomitan priority order ({matched} installed dict{(matched == 1 ? "" : "s")} matched).", false); }
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Clear list"), 6 * scale);
        }
        if (ImGui.SmallButton("Clear list##yomitan-clear")) { config.YomitanDictionaries.Clear(); config.Save(); return; }

        using (var tbl = ImRaii.Table("##yomitan-dict-checklist", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            if (tbl.Success)
            {
                ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(26f, 12f, "99."));
                ImGui.TableSetupColumn("Dictionary (priority order)", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(96f, 16f, "○ import .zip", "✓ installed"));
                for (var i = 0; i < enabledHints.Count; i++)
                {
                    var h = enabledHints[i];
                    var inst = locals.Any(l => StandaloneDictionaries.MatchesHint(l, h));
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextDisabled($"{i + 1}.");
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(!string.IsNullOrWhiteSpace(h.Alias) && !string.Equals(h.Alias, h.Name, StringComparison.OrdinalIgnoreCase) ? $"{h.Name} ({h.Alias})" : h.Name);
                    ImGui.TableNextColumn(); ImGui.TextColored(inst ? ConfigStyle.Good : ConfigStyle.Emphasis, inst ? "✓ installed" : "○ import .zip");
                }
            }
        }
        if (config.YomitanDictionaries.Count > enabledHints.Count) { var dis = config.YomitanDictionaries.Count - enabledHints.Count; ImGui.TextDisabled($"+ {dis} disabled dictionar{(dis == 1 ? "y" : "ies")} skipped from Yomitan."); }
    }

    private InstalledFfxivDictionary? FindInstalledFfxivDictionary() =>
        FfxivDictionary.FindInstalled(service.Dictionaries) ?? (offline is { } off ? FfxivDictionary.FindInstalledOffline(off.Store.Manifest.Dictionaries.Select(static d => (d.Title, d.Revision))) : null);

    private void OpenDictionaryLink(string url, string successMessage)
    {
        if (FfxivDictionary.TryOpenUrl(url, out var err)) dictionaryNotice.Set(successMessage, 6);
        else { ImGui.SetClipboardText(url); dictionaryNotice.Set($"Could not open browser ({err ?? "unknown error"}). Copied link to clipboard.", 6, isError: true); }
    }
}
