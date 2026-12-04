using System;
using System.Linq;
using System.Numerics;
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
    // -------------------------------------------------------------- Popup tab

    private void DrawPopupTab()
    {
        var scale = ImGuiHelpers.GlobalScale;

        using (var card = ConfigStyle.Card("popup-scan", "Hover & Scanning", ConfigStyle.Primary,
            badge: config.NativeTextHover ? "ON" : "OFF",
            badgeColor: config.NativeTextHover ? ConfigStyle.Primary : ConfigStyle.Muted))
        {
            if (card.IsOpen)
            {
                Checkbox("Hover game text", () => config.NativeTextHover, v => config.NativeTextHover = v);
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Include chat"), 18 * scale);
                Checkbox("Include chat", () => config.NativeChatHover, v => config.NativeChatHover = v);
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Speech bubbles"), 18 * scale);
                Checkbox("Speech bubbles", () => config.NativeSpeechBubbleHover, v => config.NativeSpeechBubbleHover = v);
                DrawScanModifierControl();
                DrawFreezeHotkeyControl();

                if (Advanced)
                {
                    AdvancedDivider();
                    Checkbox("Whole-word hover (tokenizer)", () => config.TokenizedHover, v => config.TokenizedHover = v);
                    UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Other native windows (exp.)"), 14 * scale);
                    Checkbox("Other native windows (exp.)", () => config.NativeOtherTextHover, v => config.NativeOtherTextHover = v);
                    Checkbox("Japanese characters only", () => config.ScanOnlyJapanese, v => config.ScanOnlyJapanese = v);
                    UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Personal dictionary"), 14 * scale);
                    Checkbox("Personal dictionary", () => config.UsePersonalDictionary, v => config.UsePersonalDictionary = v);
                    DrawScanLengthControl();
                    DrawMaxResultsControl();
                    DrawMaxPopupDepthControl();
                    Checkbox("Show hover target boxes (debug)", () => config.NativeHoverDebug, v => config.NativeHoverDebug = v);
                    if (config.NativeHoverDebug)
                    {
                        ImGui.TextDisabled($"Targets under mouse: {nativeHover.RegionCount}");
                        if (nativeHover.LastError is { } error) ImGui.TextWrapped(error);
                    }
                }
            }
        }

        var rendererBadge = webView is { Active: true } ? "WEBVIEW2" : "BUILT-IN";
        using (var card = ConfigStyle.Card("popup-look", "Look, Renderer & Size", ConfigStyle.Secondary,
            badge: rendererBadge, badgeColor: ConfigStyle.Secondary))
        {
            if (card.IsOpen)
            {
                DrawPopupRendererControl();
                if (config.FollowHachidoriTheme)
                {
                    DrawThemeOverrideControl();
                    DrawVariantOverrideControl();
                }
                DrawRendererStatus(scale);

                ImGui.Spacing();
                DrawPopupWidthControl();
                DrawPopupMaxHeightControl();
                DrawPopupFontSizeControl();
                if (!config.FollowHachidoriTheme || !config.FollowHachidoriOpacity)
                    DrawPopupOpacityControl();

                if (Advanced)
                {
                    AdvancedDivider();
                    DrawHideDelayControl();
                    Checkbox("Hide popup when mouse leaves", () => config.AutoHideRootPopup, v => config.AutoHideRootPopup = v);
                    if (config.FollowHachidoriTheme)
                    {
                        DrawFollowOpacityControl();
                        DrawApplyCustomCssControl();
                        if (PlatformInfo.Current.SupportsWebView2Overlay)
                        {
                            DrawAutoSyncWebViewControl();
                            DrawWebViewBundlePathControl();
                        }
                        DrawExtraCssControl();
                    }
                }
            }
        }

        using (var card = ConfigStyle.Card("popup-contents", "Contents & Audio", ConfigStyle.Primary))
        {
            if (card.IsOpen)
            {
                var contentCols = UiLayout.FitColumns(UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X, 2, 180f, 8f * scale);
                using (var tbl = ImRaii.Table("##popup-contents-grid", contentCols, ImGuiTableFlags.SizingStretchSame))
                {
                    if (tbl.Success)
                    {
                        ImGui.TableNextColumn();
                        Checkbox("Frequencies", () => config.ShowFrequencies, v => config.ShowFrequencies = v);
                        Checkbox("Dictionary names", () => config.ShowDictionaryNames, v => config.ShowDictionaryNames = v);
                        if (contentCols > 1) ImGui.TableNextColumn();
                        Checkbox("Pitch accent", () => config.ShowPitchAccent, v => config.ShowPitchAccent = v);
                        Checkbox("Auto-play audio", () => config.AutoPlayAudio, v => config.AutoPlayAudio = v);
                    }
                }
                DrawAudioVolumeControl();

                if (Advanced)
                {
                    AdvancedDivider();
                    using var tbl = ImRaii.Table("##popup-adv-grid", contentCols, ImGuiTableFlags.SizingStretchSame);
                    if (tbl.Success)
                    {
                        ImGui.TableNextColumn();
                        Checkbox("Deinflection trace", () => config.ShowInflections, v => config.ShowInflections = v);
                        Checkbox("Definition tags", () => config.ShowDefinitionTags, v => config.ShowDefinitionTags = v);
                        Checkbox("Attribution", () => config.ShowAttribution, v => config.ShowAttribution = v);
                        if (contentCols > 1) ImGui.TableNextColumn();
                        Checkbox("Lookup counts", () => config.ShowLookupCounts, v => config.ShowLookupCounts = v);
                        Checkbox("Honour lookup blur", () => config.HonourDefinitionBlur, v => config.HonourDefinitionBlur = v);
                    }
                }
            }
        }
    }

    private void DrawRendererStatus(float scale)
    {
        if (webView is { PlatformSupported: true } && config.UseWebViewPopup && config.FollowHachidoriTheme)
        {
            if (webView.Active)
                ImGui.TextColored(ConfigStyle.Muted, $"Hachidori Web v{webView.LoadedVersion} active.");
            else if (!webView.RuntimeAvailable)
                ImGui.TextColored(ConfigStyle.Emphasis, "WebView2 Runtime missing — using built-in renderer.");
            else if (webView.Bundles.Syncing)
                ImGui.TextColored(ConfigStyle.Primary, "Syncing Hachidori Web bundle…");
            else
                ImGui.TextColored(ConfigStyle.Emphasis, $"Built-in fallback ({webView.StatusText}).");

            if (webView.LastError is { Length: > 0 } wvError)
                ImGui.TextColored(ConfigStyle.Bad, wvError);

            if (Advanced || !webView.Active)
            {
                using (ImRaii.Disabled(webView.Bundles.Syncing))
                {
                    if (ImGui.SmallButton("Sync Web UI"))
                        _ = webView.SyncBundleNowAsync(force: true);
                }
            }
        }
        else if (webView is not { Active: true } && themes.Error is { } themeError)
        {
            ImGui.TextColored(ConfigStyle.Bad, $"Theme error: {themeError}");
        }
    }

    // -------------------------------------------------------------- Mining tab

    private void DrawMiningTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var source = ActiveSource;
        var keepGsm = config.SetupStyle == SetupStyle.KeepGsm;

        // If user picked "Keep GSM", point to the dedicated GSM tab and collapse duplicate built-in capture by default.
        if (keepGsm)
        {
            using var gsmInfo = ConfigStyle.Card("mining-gsm-link", "Using GameSentenceMiner (GSM)", ConfigStyle.Secondary,
                badge: config.PublishEnabled ? "FEED ON" : "KEEP GSM",
                badgeColor: ConfigStyle.Primary,
                subtitle: "Built-in capture is collapsed so GSM doesn't duplicate media. Configure GSM feed & imports in the GSM tab.");
            if (gsmInfo.IsOpen)
            {
                if (ConfigStyle.AccentButton("Open GSM Tab", ConfigStyle.Primary))
                    pendingSelectTab = "GSM";
            }
        }

        using (var card = ConfigStyle.Card("mining-media", "Card Media", ConfigStyle.Primary,
            subtitle: "What gets attached when you mine a word from a popup.",
            defaultOpen: !keepGsm))
        {
            if (card.IsOpen)
            {
                DrawVisualCaptureControl();
                if (media.Frames.Error is { } frameError)
                    ImGui.TextColored(ConfigStyle.Emphasis, frameError);

                if (config.CaptureGif)
                {
                    using var indent = ImRaii.PushIndent();
                    var keepStill = !config.GifReplacesScreenshot;
                    if (ImGui.Checkbox("Also keep still screenshot (uses separate GIF field)", ref keepStill))
                    {
                        config.GifReplacesScreenshot = !keepStill;
                        config.Save();
                    }

                    DrawGifWholeLineControl();

                    var usingGifFallback = config.AnimationFormat == AnimationFormat.Gif;
                    if (config.AnimationFormat != AnimationFormat.Gif)
                    {
                        var ffmpeg = media.FfmpegPath;
                        var caps = ffmpeg is null ? default : Ffmpeg.Capabilities(ffmpeg);
                        var ready = config.AnimationFormat == AnimationFormat.Avif ? caps.Av1 is not null : caps.Webp;
                        if (!ready)
                        {
                            usingGifFallback = ffmpeg is null || !caps.Webp;
                            ImGui.TextColored(ConfigStyle.Emphasis, ffmpeg is null
                                ? "FFmpeg not found — saving GIF until installed."
                                : "Installed FFmpeg lacks AV1/WebP support — falling back.");
                            if (ffmpeg is null)
                            {
                                var dlLabel = ffmpegDownloading ? "Downloading…" : "Download FFmpeg";
                                UiLayout.FlowSameLine(UiLayout.ButtonWidth(dlLabel), 8 * scale);
                                using (ImRaii.Disabled(ffmpegDownloading))
                                {
                                    if (ConfigStyle.AccentButton(dlLabel, ConfigStyle.Emphasis))
                                        StartManagedFfmpegDownload();
                                }
                            }
                        }
                        else if (Advanced)
                        {
                            ImGui.TextDisabled($"FFmpeg: {ffmpeg}");
                        }
                    }

                    if (config.GifWholeLine && usingGifFallback)
                    {
                        ImGui.TextColored(ConfigStyle.Emphasis, "Full-line GIFs can be large (10–25 MB) — AVIF or WebP with FFmpeg is recommended.");
                    }
                }

                ImGui.Spacing();
                DrawSentenceAudioControl();
                if (config.RecordVoiceLines)
                {
                    if (!PlatformInfo.Current.SupportsProcessAudioLoopback && media.Voices.HooksActive)
                        ImGui.TextColored(ConfigStyle.Good, "Extracting clean dialogue + OST directly from FFXIV files (no background app bleed).");
                    else if (media.Recorder is { } recorder)
                    {
                        if (recorder.Error is { } audioError)
                            ImGui.TextColored(ConfigStyle.Emphasis, audioError);
                        else if (recorder.Running && recorder.Mode == GameAudioCaptureMode.SystemLoopback)
                            ImGui.TextColored(ConfigStyle.Emphasis, "Capturing system audio (lower other apps for clean clips).");
                        else if (recorder.Running && !media.Voices.HooksActive)
                            ImGui.TextColored(ConfigStyle.Emphasis, $"Voice detection fallback: {media.Voices.DetectionModeSummary}.");
                    }
                }

                if (config.TtsMode != TtsMode.Off)
                {
                    using var indent = ImRaii.PushIndent();
                    DrawTtsUrlControl();
                    DrawTtsSpeakerControl();
                    if (config.TtsMode == TtsMode.Custom)
                        Toggle("POST JSON {text, speaker}", config.TtsPost, v => config.TtsPost = v);
                    DrawTtsInjectOstControl();
                    if (config.TtsInjectOst)
                    {
                        if (!config.TtsOstMatchInGameMix)
                            DrawTtsOstVolumeControl();
                        else
                            DrawTtsOstInGameSummary();
                        if (Advanced)
                        {
                            DrawTtsOstMatchInGameControl();
                            if (!config.TtsOstMatchInGameMix)
                                DrawTtsOstRespectMuteControl();
                            DrawCurrentOstStatus();
                        }
                    }
                    if (ImGui.SmallButton("Test TTS"))
                    {
                        mediaTest = "Speaking…";
                        _ = TestTtsAsync();
                    }
                }

                ImGui.Spacing();
                DrawAnkiNotifyToggleControl();

                if (Advanced)
                {
                    AdvancedDivider();
                    if (config.CaptureScreenshot)
                    {
                        DrawScreenshotMaxWidthControl();
                        DrawScreenshotQualityControl();
                    }
                    if (config.CaptureGif)
                    {
                        if (config.GifWholeLine)
                            DrawGifMaxSecondsControl();
                        DrawAvifCrfControl();
                        DrawWebpQualityControl();
                        DrawFfmpegPathControl();
                    }
                    if (config.RecordVoiceLines)
                    {
                        DrawVoiceBgmMixModeControl();
                        if (config.VoiceBgmMixMode == VoiceBgmMixMode.CustomOstMix)
                        {
                            using var indent = ImRaii.PushIndent();
                            DrawVoiceOstVolumeControl();
                            DrawVoiceOstRespectMuteControl();
                        }
                        DrawInGameMixStatus();
                        DrawVoiceRatioControl();
                        DrawMaxLineSecondsControl();
                    }
                }
            }
        }

        using (var card = ConfigStyle.Card("mining-anki-map", "Anki Card Mapping", ConfigStyle.Secondary,
            badge: ankiMapper.Connected ? "READY" : "OFFLINE",
            badgeColor: ankiMapper.Connected ? ConfigStyle.Good : ConfigStyle.Emphasis,
            defaultOpen: !keepGsm))
        {
            if (card.IsOpen)
            {
                ankiMapper.Draw(Advanced, source);
                if (Advanced)
                {
                    AdvancedDivider();
                    DrawAnkiConnectUrlControl();
                    DrawAnkiConnectApiKeyControl();
                }
            }
        }

        using (var card = ConfigStyle.Card("mining-translation", "AI Sentence Translation", ConfigStyle.Secondary,
            badge: config.TranslationEnabled ? "ON" : null,
            badgeColor: ConfigStyle.Emphasis,
            defaultOpen: config.TranslationEnabled))
        {
            if (card.IsOpen)
                DrawTranslationSection();
        }

        if (mediaTest is not null)
        {
            ImGui.Spacing();
            ImGui.TextColored(mediaTest.Contains("failed", StringComparison.OrdinalIgnoreCase) ? ConfigStyle.Bad : ConfigStyle.Good, mediaTest);
        }
    }

    // -------------------------------------------------------------- GSM tab

    private void DrawGsmTab()
    {
        var scale = ImGuiHelpers.GlobalScale;

        using (var card = ConfigStyle.Card("gsm-import", "Import from GameSentenceMiner", ConfigStyle.Primary,
            badge: gsmImportedCardMapping ? "IMPORTED" : null,
            badgeColor: ConfigStyle.Good,
            subtitle: "Copies your GSM Anki Card Mapping (note type, fields, audio/image/translation targets), AI translation provider & keys, AnkiConnect URL, and FFmpeg path."))
        {
            if (card.IsOpen)
            {
                using (ImRaii.Disabled(gsmImporting))
                {
                    if (ConfigStyle.AccentButton("Import Settings from GSM", ConfigStyle.Primary))
                        ImportGsmSettings();
                    UiLayout.FlowSameLine(UiLayout.ButtonWidth("Browse config.json…"), 6 * scale);
                    if (ImGui.Button("Browse config.json…"))
                        StartBrowseGsmConfigImport();
                }
                HelpMarker(PlatformInfo.Current.IsWine
                    ? "Reads GameSentenceMiner's config.json automatically from ~/.config/GameSentenceMiner (or ~/Library/Application Support/GameSentenceMiner on macOS), or browse to a custom path."
                    : "Reads GameSentenceMiner's config.json automatically from %APPDATA%\\GameSentenceMiner, or browse to a portable install.");

                if (gsmNotice is not null)
                {
                    ImGui.Spacing();
                    using (ImRaii.PushColor(ImGuiCol.Text, gsmNoticeIsError ? ConfigStyle.Bad : ConfigStyle.Good))
                        ImGui.TextWrapped(gsmNotice);
                    if (!gsmNoticeIsError && gsmImportedCardMapping)
                    {
                        if (ImGui.SmallButton("Open Anki Card Mapping (Mining)"))
                            pendingSelectTab = "Mining";
                    }
                }
            }
        }

        using (var card = ConfigStyle.Card("gsm-bridge", "Live Text Feed (WebSocket Bridge)", ConfigStyle.Secondary,
            badge: config.PublishEnabled ? (publisher.ClientCount > 0 ? "CONNECTED" : "LISTENING") : "OFF",
            badgeColor: config.PublishEnabled ? (publisher.ClientCount > 0 ? ConfigStyle.Good : ConfigStyle.Primary) : ConfigStyle.Muted,
            subtitle: "Sends live FFXIV text to GameSentenceMiner over localhost WebSocket. Nothing leaves this PC."))
        {
            if (card.IsOpen)
            {
                DrawGsmBridgeSection(scale);
                if (config.PublishEnabled && ((config.PublishTalk && !config.CaptureTalk)
                    || (config.PublishBattleTalk && !config.CaptureBattleTalk)
                    || (config.PublishChat && !config.CaptureChat)))
                {
                    ImGui.TextColored(ConfigStyle.Emphasis, "A selected feed source is turned off in the Reader tab, so it won't be sent.");
                }
            }
        }
    }

    private void DrawTranslationSection()
    {
        Toggle("Enable AI sentence translation", config.TranslationEnabled, v => config.TranslationEnabled = v);
        if (!config.TranslationEnabled)
            return;

        using var indent = ImRaii.PushIndent();
        DrawTranslationProviderControl();
        var settings = media.Translator.Settings(config.TranslationProvider);
        var cli = config.TranslationProvider is TranslationProvider.Codex or TranslationProvider.ClaudeCode;

        if (cli)
        {
            ImGui.TextColored(ConfigStyle.Muted, config.TranslationProvider == TranslationProvider.Codex
                ? "Uses your local `codex exec` login (read-only)."
                : "Uses your local `claude -p` login (no tools).");
        }
        else if (config.TranslationProvider is not (TranslationProvider.Ollama or TranslationProvider.LmStudio))
        {
            var key = settings.ApiKey;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("API key", 240f, 110f));
            if (ImGui.InputText("API key", ref key, 512, ImGuiInputTextFlags.Password))
                settings.ApiKey = key.Trim();
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }

        if (config.TranslationProvider != TranslationProvider.DeepL)
        {
            var model = settings.Model;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Model", 240f, 110f));
            if (ImGui.InputTextWithHint("Model", cli ? "blank: CLI default" : "", ref model, 256))
                settings.Model = model.Trim();
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }

        if (ImGui.SmallButton("Test translation"))
        {
            mediaTest = "Translating…";
            _ = TestTranslationAsync();
        }

        if (!Advanced)
            return;

        AdvancedDivider();
        if (!cli && config.TranslationProvider != TranslationProvider.DeepL)
        {
            var backup = settings.BackupModel;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Backup model", 240f, 110f));
            if (ImGui.InputText("Backup model", ref backup, 256)) settings.BackupModel = backup.Trim();
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }
        if (!cli)
        {
            var url = settings.Url;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("API address", 260f, 110f));
            if (ImGui.InputTextWithHint("API address", Translator.Defaults[config.TranslationProvider].Url, ref url, 512)) settings.Url = url.Trim();
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }
        if (config.TranslationProvider == TranslationProvider.OpenAI)
        {
            var effort = settings.ReasoningEffort;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Reasoning effort", 200f, 100f));
            if (ImGui.InputTextWithHint("Reasoning effort", "blank, low, medium, high", ref effort, 32)) settings.ReasoningEffort = effort.Trim();
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }
        if (config.TranslationProvider == TranslationProvider.DeepL)
        {
            var target = config.DeepLTargetLanguage;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("DeepL target language", 160f, 90f));
            if (ImGui.InputText("DeepL target language", ref target, 16)) config.DeepLTargetLanguage = target.Trim();
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
            return;
        }
        if (cli)
        {
            var path = config.TranslationProvider == TranslationProvider.Codex ? config.CodexPath : config.ClaudeCodePath;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("CLI path", 240f, 110f));
            if (ImGui.InputTextWithHint("CLI path", "blank: auto-detect", ref path, 512))
            {
                if (config.TranslationProvider == TranslationProvider.Codex) config.CodexPath = path.Trim();
                else config.ClaudeCodePath = path.Trim();
            }
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }
        DrawTranslationLanguageControl();
        var promptKinds = new[] { "Canned translation prompt", "Canned context prompt", "Custom prompt" };
        var kind = config.UseCannedTranslationPrompt ? 0 : config.UseCannedContextPrompt ? 1 : 2;
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Prompt", 240f, 110f));
        if (ImGui.Combo("Prompt", ref kind, promptKinds, promptKinds.Length))
        {
            config.UseCannedTranslationPrompt = kind == 0;
            config.UseCannedContextPrompt = kind == 1;
            config.Save();
        }
        if (kind == 2)
        {
            var custom = config.CustomTranslationPrompt;
            if (ImGui.InputTextMultiline("##custom-prompt", ref custom, 8192, new Vector2(-1, 70 * ImGuiHelpers.GlobalScale)))
                config.CustomTranslationPrompt = custom;
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        }
        DrawDialogueContextControl();
        if (!cli)
        {
            DrawTemperatureControl();
            DrawTopPControl();
            DrawMaxTokensControl();
        }
    }

    private void DrawGsmBridgeSection(float scale)
    {
        Checkbox("Publish game text to GSM (WebSocket feed)", () => config.PublishEnabled, v => config.PublishEnabled = v);
        HelpMarker("Sends live FFXIV lines over localhost WebSocket so you can keep using GameSentenceMiner alongside native hover.");
        if (!config.PublishEnabled)
            return;

        using var indent = ImRaii.PushIndent();
        var preset = Array.FindIndex(PublishPresets, p => p.Talk == config.PublishTalk && p.Battle == config.PublishBattleTalk && p.Popups == config.PublishPopups && p.Chat == config.PublishChat);
        var custom = preset < 0 || customPublishSources;
        var presetNames = PublishPresets.Select(p => p.Name).Append("Custom").ToArray();
        var selected = custom ? PublishPresets.Length : preset;
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Feed scope", 240f, 120f));
        if (ImGui.Combo("Feed scope", ref selected, presetNames, presetNames.Length))
        {
            customPublishSources = selected >= PublishPresets.Length;
            if (!customPublishSources)
            {
                var p = PublishPresets[selected];
                config.PublishTalk = p.Talk;
                config.PublishBattleTalk = p.Battle;
                config.PublishPopups = p.Popups;
                config.PublishChat = p.Chat;
                Changed(true);
            }
        }
        if (Advanced || custom)
        {
            Checkbox("Dialogue & subtitles", () => config.PublishTalk, v => config.PublishTalk = v);
            UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Battle talk"), 12 * scale);
            Checkbox("Battle talk", () => config.PublishBattleTalk, v => config.PublishBattleTalk = v);
            Checkbox("Popups & choices", () => config.PublishPopups, v => config.PublishPopups = v);
            UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Chat"), 12 * scale);
            Checkbox("Chat", () => config.PublishChat, v => config.PublishChat = v);
        }
        Checkbox("Prepend speaker name", () => config.PublishSpeaker, v => config.PublishSpeaker = v);

        var portIndex = Array.FindIndex(PublishPorts, p => p.Port == config.PublishPort);
        var portNames = PublishPorts.Select(p => $"{p.Name} ({p.Port})").Append("Custom").ToArray();
        var customPort = portIndex < 0 || customPublishPort;
        var portSelected = customPort ? PublishPorts.Length : portIndex;
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("WebSocket slot", 200f, 110f));
        if (ImGui.Combo("WebSocket slot", ref portSelected, portNames, portNames.Length))
        {
            customPublishPort = portSelected >= PublishPorts.Length;
            if (!customPublishPort)
            {
                config.PublishPort = PublishPorts[portSelected].Port;
                Changed(true);
            }
        }
        if (Advanced || customPort)
            DrawPublishPortControl();

        if (publisher.Error is { } error)
            ImGui.TextColored(ConfigStyle.Bad, error);
        else if (publisher.Listening)
            ImGui.TextColored(publisher.ClientCount > 0 ? ConfigStyle.Good : ConfigStyle.Muted,
                publisher.ClientCount == 0 ? $"Listening on localhost:{config.PublishPort} — waiting for GSM…" : $"GSM connected ({publisher.ClientCount} client)");

        using (ImRaii.Disabled(publisher.ClientCount == 0))
        {
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Send test line"), 10 * scale);
            if (ImGui.SmallButton("Send test line"))
                publisher.SendTest();
        }
    }

    // -------------------------------------------------------------- Performance tab

    private void DrawPerformanceTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var supportsWebView2 = webView?.PlatformSupported ?? false;
        var detected = PerformancePresets.Detect(config);
        var est = PerformancePresets.Estimate(config, supportsWebView2);

        // 1. Premade Presets (auto-sized height so zero lines clip)
        using (var card = ConfigStyle.Card("perf-presets", "Performance Presets", ConfigStyle.Primary,
            badge: detected.ToString().ToUpperInvariant(),
            badgeColor: detected == PerformancePreset.Custom ? ConfigStyle.Emphasis : ConfigStyle.Primary,
            subtitle: "Choose a baseline for your hardware. Turn on Show advanced to fine-tune individual cache sizes."))
        {
            if (card.IsOpen)
            {
                var avail = MathF.Max(140f * scale, UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X);
                var gap = 8f * scale;
                var cols = UiLayout.FitColumns(avail, 3, 150f, gap);
                var tileW = (avail - gap * (cols - 1)) / cols;
                var lowEst = PerformancePresets.EstimateForPreset(config, PerformancePreset.Low, supportsWebView2);
                var balEst = PerformancePresets.EstimateForPreset(config, PerformancePreset.Balanced, supportsWebView2);
                var highEst = PerformancePresets.EstimateForPreset(config, PerformancePreset.High, supportsWebView2);
                const string lowTitle = "Low / Steam Deck";
                var lowSub = $"Built-in UI · No anim.\nSmall caches (~{lowEst.TotalMb} MB).";
                const string balTitle = "Balanced";
                var balSub = $"On-demand clips.\nBalanced (~{balEst.TotalMb} MB).";
                const string highTitle = "High / Instant";
                var highSub = $"Pre-encoded clips.\nFast mine (~{highEst.TotalMb} MB).";
                var rowH = cols > 1
                    ? ConfigStyle.MeasurePresetRowHeight(tileW, (lowTitle, lowSub), (balTitle, balSub), (highTitle, highSub))
                    : 0f;

                if (ConfigStyle.PresetTile("##perf-low", lowTitle, lowSub,
                    detected == PerformancePreset.Low, tileW, rowH))
                {
                    PerformancePresets.Apply(config, PerformancePreset.Low);
                    ApplyPerformanceChange();
                    resetNotice = "Applied Low / Steam Deck performance preset.";
                    resetNoticeUntil = DateTime.UtcNow.AddSeconds(4);
                }
                if (cols >= 2) ImGui.SameLine(0, gap);
                if (ConfigStyle.PresetTile("##perf-bal", balTitle, balSub,
                    detected == PerformancePreset.Balanced, tileW, rowH))
                {
                    PerformancePresets.Apply(config, PerformancePreset.Balanced);
                    ApplyPerformanceChange();
                    resetNotice = "Applied Balanced performance preset.";
                    resetNoticeUntil = DateTime.UtcNow.AddSeconds(4);
                }
                if (cols >= 3) ImGui.SameLine(0, gap);
                if (ConfigStyle.PresetTile("##perf-high", highTitle, highSub,
                    detected == PerformancePreset.High, tileW, rowH))
                {
                    PerformancePresets.Apply(config, PerformancePreset.High);
                    ApplyPerformanceChange();
                    resetNotice = "Applied High / Instant performance preset.";
                    resetNoticeUntil = DateTime.UtcNow.AddSeconds(4);
                }
            }
        }

        // 2. Live Memory Footprint & Clear Caches
        var (shots, shotBytes, replays, replayBytes) = media.Timeline.CacheStats();
        var (clips, clipBytes) = media.ClipCacheStats();
        using (var card = ConfigStyle.Card("perf-live", "Footprint & Live Caches", ConfigStyle.Secondary,
            badge: $"~{est.TotalMb} MB EST."))
        {
            if (card.IsOpen)
            {
                var summaryCols = UiLayout.FitColumns(UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X, 3, 165f, 8f * scale);
                using (var tbl = ImRaii.Table("##perf-summary", summaryCols, ImGuiTableFlags.SizingStretchSame))
                {
                    if (tbl.Success)
                    {
                        ImGui.TableNextColumn();
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextColored(ConfigStyle.Muted, "In-Game Buffers");
                        ImGui.TextColored(ConfigStyle.Primary, $"~{est.PluginProcessMb} MB");
                        ImGui.TextDisabled($"Voice {est.VoiceBufferMb} · Anim {est.AnimationBufferMb} · Caches {est.LineCachesMb + est.LookupCachesMb} MB");
                        ImGui.PopTextWrapPos();

                        ImGui.TableNextColumn();
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextColored(ConfigStyle.Muted, "WebView2 Process");
                        ImGui.TextColored(est.WebViewMb > 0 ? ConfigStyle.Secondary : ConfigStyle.Good, est.WebViewMb > 0 ? $"~{est.WebViewMb} MB" : "Off (0 MB)");
                        ImGui.TextDisabled(est.WebViewMb > 0 ? "Separate OS process" : "Using built-in ImGui");
                        ImGui.PopTextWrapPos();

                        ImGui.TableNextColumn();
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextColored(ConfigStyle.Muted, "Live Cached Items");
                        ImGui.TextUnformatted($"{service.LookupCacheCount} lookups · {service.AudioCacheCount} audio");
                        ImGui.TextDisabled($"{shots} shots ({FormatBytes(shotBytes)}) · {clips} clips ({FormatBytes(clipBytes)}) · {replays} voices ({FormatBytes(replayBytes)})");
                        ImGui.PopTextWrapPos();
                    }
                }

                ImGui.Spacing();
                if (ConfigStyle.AccentButton("Clear All Caches Now", ConfigStyle.Emphasis))
                {
                    service.ClearCache();
                    media.ClearCaches();
                    resetNotice = "Cleared lookup, audio, screenshot, voice replay, and clip caches.";
                    resetNoticeUntil = DateTime.UtcNow.AddSeconds(4);
                }
            }
        }

        // 3. Concise everyday caching & rendering choices (Normal mode)
        using (var card = ConfigStyle.Card("perf-quick", "Quick Performance Controls", ConfigStyle.Primary))
        {
            if (card.IsOpen)
            {
                DrawPopupRendererControl();
                DrawClipEncodingModeControl();
                ImGui.Spacing();
                Toggle("Cache line screenshots", config.CacheLineScreenshots, v => { config.CacheLineScreenshots = v; media.ApplyPerformanceSettings(); });
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Cache voice replays"), 18 * scale);
                Toggle("Cache voice replays", config.CacheReplayAudio, v => { config.CacheReplayAudio = v; media.ApplyPerformanceSettings(); });
            }
        }

        // 4. Granular cache limits & buffer tuning (Advanced only — keeps normal view super clean!)
        if (Advanced)
        {
            using var card = ConfigStyle.Card("perf-adv-caches", "Cache Sizes & Buffer Limits (Advanced)", ConfigStyle.Emphasis,
                subtitle: "Set any cache size to 0 to disable that cache.");
            if (card.IsOpen)
            {
                ConfigStyle.SubHeading("Dictionary & Pronunciation Caches", ConfigStyle.Primary);
                DrawLookupCacheSizeControl();
                DrawSegmentCacheSizeControl();
                DrawAudioCacheSizeControl();

                ConfigStyle.SubHeading("Dialogue, Voice & Clip Buffers", ConfigStyle.Secondary);
                if (config.CacheLineScreenshots)
                    DrawMaxCachedScreenshotsOnlyControl();
                if (config.CacheReplayAudio)
                    DrawMaxCachedReplayAudioOnlyControl();
                DrawMaxCachedClipsControl();
                DrawMaxConcurrentEncodesControl();
                DrawVoiceBufferSecondsControl();
                DrawHistorySizeControl();

                if (config.CaptureGif)
                {
                    ConfigStyle.SubHeading("Animation Dimensions", ConfigStyle.Secondary);
                    DrawGifWholeLineControl();
                    DrawGifWidthControl();
                    DrawGifFpsControl();
                    if (config.GifWholeLine)
                        DrawGifMaxSecondsControl();
                    else
                        DrawGifSecondsControl();
                }
            }
        }
    }

    // -------------------------------------------------------------- Controller tab

    private void DrawControllerTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var ps = config.ControllerPlayStationLabels;

        using (var card = ConfigStyle.Card("ctrl-activation", "Controller Reading Mode", ConfigStyle.Primary,
            badge: config.ControllerEnabled ? "ON" : "OFF",
            badgeColor: config.ControllerEnabled ? ConfigStyle.Primary : ConfigStyle.Muted))
        {
            if (card.IsOpen)
            {
                Toggle("Enable controller reading mode", config.ControllerEnabled, v => config.ControllerEnabled = v);
                if (config.ControllerEnabled)
                {
                    var macroW = ImGui.CalcTextSize("Macro:").X + 4 * scale + ImGui.CalcTextSize("/hachidori pad").X + 6 * scale + UiLayout.SmallButtonWidth("Copy");
                    UiLayout.FlowSameLine(macroW, 14 * scale);
                    ImGui.TextColored(ConfigStyle.Muted, "Macro:");
                    ImGui.SameLine(0, 4 * scale);
                    ImGui.TextColored(ConfigStyle.Primary, "/hachidori pad");
                    ImGui.SameLine(0, 6 * scale);
                    if (ImGui.SmallButton("Copy")) ImGui.SetClipboardText("/hachidori pad");

                    DrawControllerHoldButtonControl();
                    if (Advanced)
                    {
                        if (config.ControllerHoldButton != GamepadButtons.None)
                        {
                            DrawControllerTriggerModeControl();
                            if (config.ControllerTriggerMode == ControllerTriggerMode.Hold)
                                DrawControllerHoldSecondsControl();
                        }
                        DrawControllerToggleKeyControl();
                    }
                }
            }
        }

        using (var card = ConfigStyle.Card("ctrl-replay", "Cutscene Voice Repeat", ConfigStyle.Secondary,
            subtitle: "Replay the latest voice line without opening controller mode."))
        {
            if (card.IsOpen)
            {
                DrawControllerQuickReplayButtonControl();
                if (config.ControllerQuickReplayButton != GamepadButtons.None)
                {
                    using var indent = ImRaii.PushIndent();
                    DrawControllerQuickReplayTriggerModeControl();
                    if (config.ControllerQuickReplayTriggerMode == ControllerTriggerMode.Hold)
                        DrawControllerHoldSecondsControl();
                    if (Advanced)
                        Checkbox("Only during cutscenes / dialogue", () => config.ControllerQuickReplayCutsceneOnly, v => config.ControllerQuickReplayCutsceneOnly = v);
                }
                if (Advanced)
                {
                    DrawReplayVoiceKeyControl();
                    if (config.ControllerEnabled)
                        DrawControllerReplayVoiceButtonControl();
                }
            }
        }

        using (var card = ConfigStyle.Card("ctrl-blur", "Voiced Dialogue Blur Toggle", ConfigStyle.Secondary,
            badge: config.ControllerBlurToggleButton != GamepadButtons.None ? GamepadNavigator.ButtonComboLabel(config.ControllerBlurToggleButton, ps) : null,
            badgeColor: ConfigStyle.Primary,
            subtitle: "Toggle voiced dialogue blur with a controller input without opening controller mode."))
        {
            if (card.IsOpen)
            {
                DrawControllerBlurToggleButtonControl();
                if (config.ControllerBlurToggleButton != GamepadButtons.None)
                {
                    using var indent = ImRaii.PushIndent();
                    DrawControllerBlurToggleActionControl();
                    DrawControllerBlurToggleTriggerModeControl();
                    if (config.ControllerBlurToggleTriggerMode == ControllerTriggerMode.Hold)
                        DrawControllerHoldSecondsControl();
                    Checkbox("Only during cutscenes / dialogue##blur-cutscene-only", () => config.ControllerBlurToggleCutsceneOnly, v => config.ControllerBlurToggleCutsceneOnly = v);
                }
                if (Advanced)
                    DrawToggleBlurKeyControl();
            }
        }

        if (!config.ControllerEnabled)
            return;

        using (var card = ConfigStyle.Card("ctrl-behavior", "Display & Behavior", ConfigStyle.Primary))
        {
            if (card.IsOpen)
            {
                var flagCols = UiLayout.FitColumns(UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X, 2, 220f, 8f * scale);
                using (var tbl = ImRaii.Table("##ctrl-flags", flagCols, ImGuiTableFlags.SizingStretchSame))
                {
                    if (tbl.Success)
                    {
                        ImGui.TableNextColumn();
                        Checkbox("Auto-scan under cursor", () => config.ControllerAutoScan, v => config.ControllerAutoScan = v);
                        Checkbox("Show button hints", () => config.ControllerShowHints, v => config.ControllerShowHints = v);
                        if (flagCols > 1) ImGui.TableNextColumn();
                        Checkbox("PlayStation labels", () => config.ControllerPlayStationLabels, v => config.ControllerPlayStationLabels = v);
                        if (PlatformInfo.Current.IsSteamDeck)
                        {
                            using (ImRaii.Disabled())
                            {
                                var off = false;
                                ImGui.Checkbox("DualSense/DS4 touchpad", ref off);
                            }
                            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                                ImGui.SetTooltip("Steam Deck trackpads already move the reading cursor automatically via Steam Input mouse.");
                        }
                        else
                        {
                            Checkbox("DualSense/DS4 touchpad", () => config.ControllerUseTouchpad, v => config.ControllerUseTouchpad = v);
                        }
                    }
                }
                if (config.ControllerShowHints)
                {
                    DrawControllerHintsPositionControl();
                    Checkbox("Compact button hints", () => config.ControllerCompactHints, v => config.ControllerCompactHints = v);
                    HelpMarker("Shows only the core actions (move, mine/look up, audio, entry, backlog, exit) so the hints card stays minimal.");
                }
                if (!config.ControllerAutoScan)
                    DrawControllerScanButtonControl();

                if (Advanced)
                {
                    AdvancedDivider();
                    using (var tbl = ImRaii.Table("##ctrl-adv-flags", flagCols, ImGuiTableFlags.SizingStretchSame))
                    {
                        if (tbl.Success)
                        {
                            ImGui.TableNextColumn();
                            Checkbox("Start in word mode", () => config.ControllerStartInWordMode, v => config.ControllerStartInWordMode = v);
                            Checkbox("Auto-open backlog in cutscenes", () => config.ControllerAutoOpenBacklog, v => config.ControllerAutoOpenBacklog = v);
                            HelpMarker("When opening controller mode during a cutscene with no dialogue box on screen (e.g. during animations after advancing a line), automatically open the backlog at the previous line. Never triggers in freeroam.");
                            Checkbox("Include chat in backlog", () => config.ControllerBacklogIncludeChat, v => config.ControllerBacklogIncludeChat = v);
                            if (flagCols > 1) ImGui.TableNextColumn();
                            Checkbox("Pin line on auto-advance", () => config.ControllerPinOnAdvance, v => config.ControllerPinOnAdvance = v);
                            Checkbox("Exit when dialogue closes", () => config.ControllerExitWhenDialogueCloses, v => config.ControllerExitWhenDialogueCloses = v);
                            Checkbox("Hide screen tint while active", () => config.ControllerHideScreenTint, v => config.ControllerHideScreenTint = v);
                            HelpMarker("Removes Dalamud's slight dark screen tint while controller reading mode is active.");
                        }
                    }
                    DrawControllerCursorSpeedControl();
                }
            }
        }

        if (Advanced)
        {
            using var card = ConfigStyle.Card("ctrl-binds", "Remap Controller Buttons (Advanced)", ConfigStyle.Emphasis, defaultOpen: false);
            if (card.IsOpen)
            {
                var bindLabels = BindChoices.Select(b => GamepadNavigator.ButtonLabel(b, ps)).ToArray();
                void BindCombo(string label, Func<GamepadButtons> get, Action<GamepadButtons> set)
                {
                    var idx = Math.Max(0, Array.IndexOf(BindChoices, get()));
                    ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 190f, 100f));
                    if (ImGui.Combo(label, ref idx, bindLabels, bindLabels.Length))
                    {
                        set(BindChoices[idx]);
                        config.Save();
                    }
                }
                BindCombo("Look up word", () => config.ControllerScanButton, v => config.ControllerScanButton = v);
                BindCombo("Mine to Anki", () => config.ControllerMineButton, v => config.ControllerMineButton = v);
                BindCombo("Play audio", () => config.ControllerAudioButton, v => config.ControllerAudioButton = v);
                BindCombo("Word / char mode", () => config.ControllerWordModeButton, v => config.ControllerWordModeButton = v);
                BindCombo("Back / exit", () => config.ControllerBackExitButton, v => config.ControllerBackExitButton = v);
                BindCombo("Previous entry", () => config.ControllerPrevEntryButton, v => config.ControllerPrevEntryButton = v);
                BindCombo("Next entry", () => config.ControllerNextEntryButton, v => config.ControllerNextEntryButton = v);
                BindCombo("Dive into popup", () => config.ControllerDiveButton, v => config.ControllerDiveButton = v);
                BindCombo("Cycle UI window", () => config.ControllerWindowButton, v => config.ControllerWindowButton = v);
                BindCombo("Dialogue backlog", () => config.ControllerHistoryButton, v => config.ControllerHistoryButton = v);
                BindCombo("Replay line voice", () => config.ControllerReplayVoiceButton, v => config.ControllerReplayVoiceButton = v);
            }
        }
    }

    // -------------------------------------------------------------- Reader tab

    private void DrawReaderTab()
    {
        var scale = ImGuiHelpers.GlobalScale;

        using (var card = ConfigStyle.Card("reader-voiced-blur", "Voiced Dialogue & Listening", ConfigStyle.Primary,
            badge: config.BlurVoicedDialogue ? "BLUR ON" : config.ShowVoiceFinishedIndicator ? "INDICATOR" : "OFF",
            badgeColor: config.BlurVoicedDialogue || config.ShowVoiceFinishedIndicator ? ConfigStyle.Primary : ConfigStyle.Muted,
            subtitle: "Visual voice-finished indicator and optional dialogue blur for listening practice (/hachidori blur)."))
        {
            if (card.IsOpen)
            {
                Checkbox("Show indicator when voice line finishes", () => config.ShowVoiceFinishedIndicator, v => config.ShowVoiceFinishedIndicator = v);
                HelpMarker("Shows a small green check pip near the corner of the dialogue box once a voiced clip ends, so you know when it's safe to advance without auto-advance.");
                Checkbox("Blur dialogue box when voiced", () => config.BlurVoicedDialogue, v => config.BlurVoicedDialogue = v);
                if (config.BlurVoicedDialogue)
                {
                    using var indent = ImRaii.PushIndent();
                    DrawVoicedBlurExceptNonSpokenControl();
                    Checkbox("Reveal on mouse hover", () => config.VoicedBlurRevealOnHover, v => config.VoicedBlurRevealOnHover = v);
                    UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Reveal when voice finishes"), 14 * scale);
                    Checkbox("Reveal when voice finishes", () => config.VoicedBlurRevealAfterVoice, v => config.VoicedBlurRevealAfterVoice = v);
                    Checkbox("Include battle talk", () => config.VoicedBlurIncludeBattleTalk, v => config.VoicedBlurIncludeBattleTalk = v);
                    DrawVoicedBlurStrengthControl();
                    DrawVoicedBlurOpacityControl();
                    DrawControllerBlurToggleButtonControl();
                    if (config.ControllerBlurToggleButton != GamepadButtons.None)
                    {
                        using var blurIndent = ImRaii.PushIndent();
                        DrawControllerBlurToggleActionControl();
                    }

                    if (Advanced)
                    {
                        AdvancedDivider();
                        DrawVoicedBlurExcludedSpeakersControl();
                    }
                }
            }
        }

        using (var card = ConfigStyle.Card("reader-overlay", "Reader Overlay", ConfigStyle.Primary,
            badge: config.ReaderEnabled ? "ON" : "OFF",
            badgeColor: config.ReaderEnabled ? ConfigStyle.Primary : ConfigStyle.Muted))
        {
            if (card.IsOpen)
            {
                Checkbox("Enable reader overlay", () => config.ReaderEnabled, v => config.ReaderEnabled = v);
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Only during dialogue"), 14 * scale);
                Checkbox("Only during dialogue", () => config.ReaderAutoShowWithDialogue, v => config.ReaderAutoShowWithDialogue = v);
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Show history"), 14 * scale);
                Checkbox("Show history", () => config.ReaderShowHistory, v => config.ReaderShowHistory = v);
                DrawReaderAnchorControl();
                DrawReaderFontSizeControl();
                if (Advanced)
                {
                    AdvancedDivider();
                    Checkbox("Lock window", () => config.ReaderLocked, v => config.ReaderLocked = v);
                    UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Hide text until hovered"), 14 * scale);
                    Checkbox("Hide text until hovered", () => config.ReaderHideUntilHovered, v => config.ReaderHideUntilHovered = v);
                    DrawReaderOpacityControl();
                }
            }
        }

        using (var card = ConfigStyle.Card("reader-capture", "Captured Text & Player Name", ConfigStyle.Secondary))
        {
            if (card.IsOpen)
            {
                Checkbox("Dialogue & cutscenes", () => config.CaptureTalk, v => config.CaptureTalk = v);
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Battle talk"), 14 * scale);
                Checkbox("Battle talk", () => config.CaptureBattleTalk, v => config.CaptureBattleTalk = v);
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Chat"), 14 * scale);
                Checkbox("Chat", () => config.CaptureChat, v => config.CaptureChat = v);

                ImGui.Spacing();
                Checkbox("Read character name as katakana", () => config.KatakanaPlayerName, v => config.KatakanaPlayerName = v);
                if (Advanced && config.KatakanaPlayerName)
                {
                    using var indent = ImRaii.PushIndent();
                    DrawPlayerNameKatakanaControl();
                }

                if (Advanced && Section("capture-channels", "Captured Chat Channels", defaultOpen: false))
                {
                    using var disabled = ImRaii.Disabled(!config.CaptureChat);
                    var chanCols = UiLayout.FitColumns(UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X, 3, 165f, 6f * scale);
                    using var table = ImRaii.Table("##chat-channels-grid", chanCols, ImGuiTableFlags.SizingStretchSame);
                    if (table.Success)
                    {
                        foreach (var channel in SelectableChannels)
                        {
                            ImGui.TableNextColumn();
                            var on = config.ChatChannels.Contains(channel);
                            if (ImGui.Checkbox(channel.ToString(), ref on))
                            {
                                if (on) config.ChatChannels.Add(channel);
                                else config.ChatChannels.Remove(channel);
                                Changed(true);
                            }
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------- Connection tab

    private void DrawConnectionTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var source = ActiveSource;

        // Compact source switcher at top so users only see settings for their active dictionary source
        var sourceChoices = new[] { "Built-in Dictionaries (local .zip)", "Hachidori Browser Extension" };
        var sourceIdx = source == DictionarySource.BuiltIn ? 0 : 1;
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Dictionary source", 280f, 140f));
        if (ImGui.Combo("Dictionary source", ref sourceIdx, sourceChoices, sourceChoices.Length))
        {
            SelectDictionarySource(sourceIdx == 0 ? DictionarySource.BuiltIn : DictionarySource.HachidoriBrowser);
            source = ActiveSource;
        }

        // Only show Built-in Dictionaries card when Built-in mode is active (or Advanced)
        if (source == DictionarySource.BuiltIn && offline is { } off)
        {
            var localDicts = off.Store.Manifest.Dictionaries.Where(d => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase)).ToList();
            using var card = ConfigStyle.Card("conn-local", "Built-in Dictionaries", ConfigStyle.Primary,
                badge: localDicts.Count > 0 ? $"{localDicts.Count} LOADED" : "EMPTY",
                badgeColor: localDicts.Count > 0 ? ConfigStyle.Good : ConfigStyle.Emphasis);
            if (card.IsOpen)
            {
                using (ImRaii.Disabled(off.Importing))
                {
                    if (ConfigStyle.AccentButton("Import .zip…", ConfigStyle.Primary))
                        StartBrowseZipImport();
                    UiLayout.FlowSameLine(UiLayout.ButtonWidth("Import Yomitan settings…"), 6 * scale);
                    using (ImRaii.Disabled(yomitanImporting))
                    {
                        if (ImGui.Button("Import Yomitan settings…"))
                            StartBrowseYomitanSettingsImport();
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Import a Yomitan Settings JSON backup (Settings → Backup → Export Settings) to copy your Anki Card Mapping and dictionary priority order.");
                    UiLayout.FlowSameLine(UiLayout.ButtonWidth("Install JMdict (EN)"), 6 * scale);
                    if (ImGui.Button("Install JMdict (EN)"))
                        _ = off.ImportFromUrlAsync(StandaloneDictionaries.StarterJmdictUrl, "JMdict (English)")
                            .ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
                    UiLayout.FlowSameLine(UiLayout.ButtonWidth("Install FFXIV Dict"), 6 * scale);
                    if (ImGui.Button("Install FFXIV Dict"))
                        _ = off.ImportFromUrlAsync(FfxivDictionary.DownloadUrl, FfxivDictionary.Title)
                            .ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
                }

                if (Advanced || PlatformInfo.Current.IsWine)
                {
                    var importBtnW = UiLayout.ButtonWidth("Import") + 10 * scale;
                    var pathAvail = MathF.Max(140 * scale, UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X - importBtnW - 6 * scale);
                    ImGui.SetNextItemWidth(pathAvail);
                    ImGui.InputTextWithHint("##zip-path", PlatformInfo.Current.IsWine ? "Or paste path to a .zip (e.g. ~/Downloads/dict.zip)…" : "Or paste path to a .zip dictionary…", ref zipPathInput, 512);
                    UiLayout.FlowSameLine(importBtnW, 6 * scale);
                    using (ImRaii.Disabled(off.Importing || string.IsNullOrWhiteSpace(zipPathInput)))
                    {
                        if (ImGui.Button("Import##zip-path-go"))
                        {
                            var path = PlatformInfo.Current.NormalizeHostPath(zipPathInput);
                            zipPathInput = string.Empty;
                            _ = off.ImportZipsAsync([path]).ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
                        }
                    }
                }

                if (off.Importing && off.ImportProgress is { } prog)
                    ImGui.TextColored(ConfigStyle.Primary, prog);
                if (off.LastImportError is { } impErr)
                    ImGui.TextColored(ConfigStyle.Bad, impErr);
                else if (off.LastImportSummary is { } impOk)
                    ImGui.TextColored(ConfigStyle.Good, impOk);

                DrawYomitanImportSection(scale, off);

                if (localDicts.Count > 0)
                {
                    ImGui.Spacing();
                    using var tbl = ImRaii.Table("##local-dicts-tbl", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
                    if (tbl.Success)
                    {
                        var sizeColW = UiLayout.ColumnWidth(70f, 16f, "999.9 MB", "Size");
                        var orderButtonsW = UiLayout.SmallButtonWidth("↑") + UiLayout.SmallButtonWidth("↓") + UiLayout.SmallButtonWidth("×") + 22f * scale;
                        var orderColW = MathF.Max(UiLayout.ColumnWidth(108f, 16f, "Order / Remove"), orderButtonsW);
                        ImGui.TableSetupColumn("Dictionary", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, sizeColW);
                        ImGui.TableSetupColumn("Order / Remove", ImGuiTableColumnFlags.WidthFixed, orderColW);

                        foreach (var d in localDicts)
                        {
                            using var id = ImRaii.PushId(d.Id);
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn();
                            var en = d.Enabled;
                            if (ImGui.Checkbox($"{d.Title}##en", ref en))
                            {
                                off.SetLocalDictionaryEnabled(d.Id, en);
                                service.ClearCache();
                            }

                            ImGui.TableNextColumn();
                            ImGui.TextDisabled(FormatBytes(d.Bytes));

                            ImGui.TableNextColumn();
                            if (ImGui.SmallButton("↑")) { off.MoveLocalDictionary(d.Id, -1); service.ClearCache(); }
                            ImGui.SameLine(0, 2 * scale);
                            if (ImGui.SmallButton("↓")) { off.MoveLocalDictionary(d.Id, 1); service.ClearCache(); }
                            ImGui.SameLine(0, 4 * scale);
                            if (ImGui.SmallButton("×"))
                            {
                                off.RemoveLocalDictionary(d.Id);
                                service.ClearCache();
                                doctor.RunNow();
                            }
                        }
                    }
                }
            }
        }

        // Only show Hachidori Extension card when Extension mode is active
        if (source == DictionarySource.HachidoriBrowser)
        {
            using var card = ConfigStyle.Card("conn-relay", "Hachidori Browser Extension", ConfigStyle.Primary,
                badge: service.Link.Connected ? "LINKED" : "OFFLINE",
                badgeColor: service.Link.Connected ? ConfigStyle.Good : ConfigStyle.Emphasis);
            if (card.IsOpen)
            {
                if (service.Link.Connected)
                    ImGui.TextColored(ConfigStyle.Good, $"Connected to Hachidori v{service.Link.HostVersion} ({service.Link.DictionaryCount} dictionaries).");
                else
                    ImGui.TextColored(ConfigStyle.Muted, service.Link.Error ?? "Waiting for Hachidori Relay in Anki.");

                if (ImGui.Button("Reconnect"))
                {
                    service.Link.Reconnect();
                    doctor.RunNow();
                }

                if (offline is { } offMode)
                {
                    if (!config.OfflineMode)
                    {
                        UiLayout.FlowSameLine(UiLayout.ButtonWidth("Enable Offline Sync"), 8 * scale);
                        using (ImRaii.Disabled(!service.Link.Connected || offMode.Sync.Running))
                        {
                            if (ImGui.Button("Enable Offline Sync"))
                                _ = offMode.SetUpAsync();
                        }
                    }
                    else
                    {
                        UiLayout.FlowSameLine(UiLayout.ButtonWidth("Sync Now"), 8 * scale);
                        using (ImRaii.Disabled(!service.Link.Connected || offMode.Sync.Running))
                        {
                            if (ImGui.Button("Sync Now"))
                                _ = offMode.SyncNowAsync();
                        }
                        var deleteLabel = confirmRemoveOffline ? "Confirm delete offline copy" : "Delete Offline Copy";
                        UiLayout.FlowSameLine(UiLayout.ButtonWidth(deleteLabel), 8 * scale);
                        using (ImRaii.Disabled(offMode.Sync.Running))
                        {
                            if (ImGui.Button(deleteLabel))
                            {
                                if (confirmRemoveOffline)
                                {
                                    confirmRemoveOffline = false;
                                    _ = offMode.RemoveAsync().ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
                                }
                                else
                                {
                                    confirmRemoveOffline = true;
                                }
                            }
                            else if (confirmRemoveOffline && !ImGui.IsItemHovered())
                            {
                                confirmRemoveOffline = false;
                            }
                        }
                    }

                    if (offMode.Sync.Running)
                        ImGui.TextColored(ConfigStyle.Primary, offMode.Sync.Progress ?? "Syncing…");
                    else if (offMode.LastSyncError is { } err)
                        ImGui.TextColored(ConfigStyle.Bad, err);
                    else if (offMode.Store.HasDictionaries)
                        ImGui.TextDisabled($"Offline copy: {offMode.Store.Manifest.Dictionaries.Count} dicts, {FormatBytes(offMode.Store.DiskBytes)} (synced {Ago(offMode.Store.Manifest.SyncedAt)}).");

                    foreach (var w in offMode.Warnings())
                        ImGui.TextColored(ConfigStyle.Emphasis, $"! {w}");
                }

                if (service.Link.Connected)
                {
                    var dicts = service.Dictionaries.ToList();
                    if (dicts.Count > 0 && ImGui.TreeNode($"Host dictionaries ({dicts.Count})"))
                    {
                        foreach (var d in dicts)
                        {
                            var enabled = d["enabled"] is not System.Text.Json.Nodes.JsonValue e || !e.TryGetValue<bool>(out var en) || en;
                            ImGui.BulletText($"{LookupResult.Str(d["title"])}{(enabled ? string.Empty : " (disabled)")}");
                        }
                        ImGui.TreePop();
                    }
                }

                if (Advanced)
                {
                    AdvancedDivider();
                    DrawRelayHostControl();
                    DrawRelayPortControl();
                    DrawApiPortControl();
                }
            }
        }

        // Diagnostics & Document Title card (Advanced)
        if (Advanced)
        {
            using var card = ConfigStyle.Card("conn-diag", "General & Diagnostics (Advanced)", ConfigStyle.Secondary, defaultOpen: false);
            if (card.IsOpen)
            {
                DrawDocumentTitleControl();
                ImGui.Spacing();
                if (ImGui.SmallButton("Export Debug Log"))
                {
                    try { exportedLog = exportLogs(); }
                    catch (Exception ex) { exportedLog = $"Export failed: {ex.Message}"; }
                }
                if (exportedLog is not null)
                {
                    ImGui.SameLine(0, 8 * scale);
                    if (ImGui.SmallButton("Copy Log Path"))
                        ImGui.SetClipboardText(exportedLog);
                    ImGui.TextWrapped(exportedLog);
                }
            }
        }

        if (dictionaryNotice is not null && DateTime.UtcNow < dictionaryNoticeUntil)
            ImGui.TextColored(dictionaryNoticeIsError ? ConfigStyle.Emphasis : ConfigStyle.Muted, dictionaryNotice);
        else if (dictionaryNotice is not null)
            dictionaryNotice = null;
    }

    private void DrawYomitanImportSection(float scale, OfflineMode off)
    {
        if (yomitanNotice is not null)
        {
            ImGui.Spacing();
            using (ImRaii.PushColor(ImGuiCol.Text, yomitanNoticeIsError ? ConfigStyle.Bad : ConfigStyle.Good))
                ImGui.TextWrapped(yomitanNotice);

            if (!yomitanNoticeIsError && lastYomitanImport is { } imported)
            {
                if (imported.ProfileNames.Count > 1 && lastYomitanJson is { } rawJson)
                {
                    var idx = imported.SelectedProfileIndex;
                    var names = imported.ProfileNames.ToArray();
                    ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Yomitan profile", 180f, 110f));
                    if (ImGui.Combo("Yomitan profile##yomitan-prof", ref idx, names, names.Length))
                    {
                        try { ApplyYomitanSettings(rawJson, idx); }
                        catch (Exception ex) { yomitanNotice = $"Profile switch failed: {ex.Message}"; yomitanNoticeIsError = true; }
                    }
                    if (imported.HasAnkiMapping)
                        UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Open Card Mapping"), 8 * scale);
                }

                if (imported.HasAnkiMapping && ImGui.SmallButton("Open Card Mapping##yomitan-map"))
                    pendingSelectTab = "Mining";
            }
        }

        if (config.YomitanDictionaries.Count == 0)
            return;

        var enabledHints = config.YomitanDictionaries.Where(d => d.Enabled).ToList();
        var disabledCount = config.YomitanDictionaries.Count - enabledHints.Count;
        if (enabledHints.Count == 0)
            return;

        var locals = off.Store.Manifest.Dictionaries
            .Where(d => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var installedCount = enabledHints.Count(h => locals.Any(l => StandaloneDictionaries.MatchesHint(l, h)));
        var allInstalled = installedCount == enabledHints.Count;

        ImGui.Spacing();
        ConfigStyle.SubHeading(
            allInstalled
                ? $"Yomitan dictionary order ({installedCount}/{enabledHints.Count} installed)"
                : $"Yomitan dictionary order ({installedCount}/{enabledHints.Count} installed — import remaining .zip files)",
            allInstalled ? ConfigStyle.Good : ConfigStyle.Emphasis);

        if (locals.Count > 0)
        {
            if (ImGui.SmallButton("Re-apply Yomitan order##yomitan-reorder"))
            {
                var matched = off.ApplyYomitanDictionaryOrder();
                service.ClearCache();
                yomitanNotice = $"Re-applied Yomitan priority order ({matched} installed dict{(matched == 1 ? "" : "s")} matched).";
                yomitanNoticeIsError = false;
            }
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Clear list"), 6 * scale);
        }
        if (ImGui.SmallButton("Clear list##yomitan-clear"))
        {
            config.YomitanDictionaries.Clear();
            config.Save();
            return;
        }

        using var tbl = ImRaii.Table("##yomitan-dict-checklist", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (tbl.Success)
        {
            ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(26f, 12f, "99."));
            ImGui.TableSetupColumn("Dictionary (priority order)", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(96f, 16f, "○ import .zip", "✓ installed"));

            for (var i = 0; i < enabledHints.Count; i++)
            {
                var hint = enabledHints[i];
                var installed = locals.Any(l => StandaloneDictionaries.MatchesHint(l, hint));
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled($"{i + 1}.");
                ImGui.TableNextColumn();
                var label = !string.IsNullOrWhiteSpace(hint.Alias) && !string.Equals(hint.Alias, hint.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{hint.Name} ({hint.Alias})"
                    : hint.Name;
                ImGui.TextUnformatted(label);
                ImGui.TableNextColumn();
                if (installed)
                    ImGui.TextColored(ConfigStyle.Good, "✓ installed");
                else
                    ImGui.TextColored(ConfigStyle.Emphasis, "○ import .zip");
            }
        }

        if (disabledCount > 0)
            ImGui.TextDisabled($"+ {disabledCount} disabled dictionar{(disabledCount == 1 ? "y" : "ies")} skipped from Yomitan.");
    }

    private InstalledFfxivDictionary? FindInstalledFfxivDictionary()
    {
        var live = FfxivDictionary.FindInstalled(service.Dictionaries);
        if (live is not null)
            return live;
        if (offline is { } off)
            return FfxivDictionary.FindInstalledOffline(off.Store.Manifest.Dictionaries.Select(d => (d.Title, d.Revision)));
        return null;
    }

    private void OpenDictionaryLink(string url, string successMessage)
    {
        if (FfxivDictionary.TryOpenUrl(url, out var error))
        {
            SetDictionaryNotice(successMessage, isError: false);
        }
        else
        {
            ImGui.SetClipboardText(url);
            SetDictionaryNotice($"Could not open browser ({error ?? "unknown error"}). Copied link to clipboard.", isError: true);
        }
    }

    private void SetDictionaryNotice(string message, bool isError)
    {
        dictionaryNotice = message;
        dictionaryNoticeIsError = isError;
        dictionaryNoticeUntil = DateTime.UtcNow.AddSeconds(6);
    }
}
