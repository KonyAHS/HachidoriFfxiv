using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv.Ui;

public sealed partial class ConfigWindow
{
    private void DrawPopupTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("popup-scan", "Hover & Scanning", () =>
        {
            ConfigStyle.KeySetting(() => Checkbox("Hover game text", () => config.NativeTextHover, v => config.NativeTextHover = v));
            FlowCheckbox("Include chat", () => config.NativeChatHover, v => config.NativeChatHover = v, 18 * scale);
            FlowCheckbox("Speech bubbles", () => config.NativeSpeechBubbleHover, v => config.NativeSpeechBubbleHover = v, 18 * scale);
            ImGui.Spacing();
            ConfigStyle.KeySetting(() => S("scan-mod"));
            S("freeze-key");
            if (!Advanced) return;
            AdvancedDivider();
            ConfigStyle.Grid("##popup-scan-adv", 200f,
                () => { Checkbox("Whole-word hover (tokenizer)", () => config.TokenizedHover, v => config.TokenizedHover = v); Checkbox("Japanese characters only", () => config.ScanOnlyJapanese, v => config.ScanOnlyJapanese = v); },
                () => { Checkbox("Other native windows (exp.)", () => config.NativeOtherTextHover, v => config.NativeOtherTextHover = v); Checkbox("Personal dictionary", () => config.UsePersonalDictionary, v => config.UsePersonalDictionary = v); });
            ImGui.Spacing();
            S("scan-len", "max-res", "max-depth");
            Checkbox("Show hover target boxes (debug)", () => config.NativeHoverDebug, v => config.NativeHoverDebug = v);
            if (config.NativeHoverDebug) { ImGui.TextDisabled($"Targets under mouse: {nativeHover.RegionCount}"); if (nativeHover.LastError is { } err) ImGui.TextWrapped(err); }
        }, ConfigStyle.Primary, config.NativeTextHover ? "ON" : "OFF", config.NativeTextHover ? ConfigStyle.Good : ConfigStyle.Muted);

        ConfigStyle.Card("popup-look", "Look, Renderer & Size", () =>
        {
            ConfigStyle.KeySetting(() => S("renderer"));
            if (config.FollowHachidoriTheme) S("theme", "variant");
            DrawRendererStatus();
            ConfigStyle.SubHeading("Size & Opacity", ConfigStyle.Secondary);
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
        }, ConfigStyle.Primary, webView is { Active: true } ? "WEBVIEW2" : "BUILT-IN", ConfigStyle.Secondary);

        ConfigStyle.Card("popup-contents", "Contents & Audio", () =>
        {
            ConfigStyle.Grid("##popup-contents-grid", 180f,
                () => { Checkbox("Frequencies", () => config.ShowFrequencies, v => config.ShowFrequencies = v); Checkbox("Dictionary names", () => config.ShowDictionaryNames, v => config.ShowDictionaryNames = v); },
                () => { Checkbox("Pitch accent", () => config.ShowPitchAccent, v => config.ShowPitchAccent = v); ConfigStyle.KeySetting(() => Checkbox("Auto-play audio", () => config.AutoPlayAudio, v => config.AutoPlayAudio = v)); });
            ImGui.Spacing();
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
            else if (webView.Bundles.Syncing) ImGui.TextColored(ConfigStyle.Secondary, "Syncing Hachidori Web bundle…");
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
            ConfigStyle.Card("mining-gsm-link", "Using GameSentenceMiner (GSM)", () => { if (ConfigStyle.AccentButton("Open WebSockets Tab", ConfigStyle.Secondary)) pendingSelectTab = WebSocketsTab; },
                ConfigStyle.Primary, config.PublishEnabled ? "FEED ON" : "KEEP GSM", config.PublishEnabled ? ConfigStyle.Good : ConfigStyle.Secondary,
                "Built-in capture is collapsed so GSM doesn't duplicate media. Configure GSM feed & imports in the WebSockets tab.");

        ConfigStyle.Card("mining-media", "Card Media", () =>
        {
            ConfigStyle.KeySetting(() => S("visual-cap"));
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
            ConfigStyle.KeySetting(() => S("sent-audio"));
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
                    S("tts-ost-balance");
                    if (config.TtsOstBalance == TtsOstBalance.Custom) S("tts-ost-vol");
                    if (config.TtsOstBalance == TtsOstBalance.MatchInGame) DrawInGameMixStatus(forTts: true);
                    if (Advanced) { if (config.TtsOstBalance != TtsOstBalance.MatchInGame) S("tts-ost-mute"); DrawCurrentOstStatus(); }
                }
                if (ImGui.SmallButton("Preview")) { mediaTest = "Speaking…"; _ = PreviewTtsAsync(); }
                HelpMarker("Plays a sample line exactly as it would be saved on a card, mixed with the music playing now. The game's own music keeps playing alongside it.");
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
        }, ConfigStyle.Primary, ankiMapper.Connected ? "READY" : "OFFLINE", ankiMapper.Connected ? ConfigStyle.Good : ConfigStyle.Emphasis, defaultOpen: !keepGsm);

        var hlPill = !config.MiningHighlightEnabled ? "OFF"
            : config.MiningHighlightSource switch { VocabHighlightSource.Jiten => "JITEN", VocabHighlightSource.Anki => "ANKI", _ => "JITEN + ANKI" };
        ConfigStyle.Card("mining-highlights", "Word Highlighting (i+1 & Jiten.moe)", DrawHighlightSection, ConfigStyle.Primary,
            hlPill, !config.MiningHighlightEnabled ? ConfigStyle.Muted : highlights is { Active: true } ? ConfigStyle.Good : ConfigStyle.Emphasis,
            defaultOpen: config.MiningHighlightEnabled,
            subtitle: "Highlight i+1 and unknown mining targets in dialogue, backlog, reader, and menus (/hachidori highlight).");

        ConfigStyle.Card("mining-translation", "AI Sentence Translation", DrawTranslationSection, ConfigStyle.Primary,
            config.TranslationEnabled ? "ON" : "OFF", config.TranslationEnabled ? ConfigStyle.Good : ConfigStyle.Muted, defaultOpen: config.TranslationEnabled);
        if (mediaTest is not null) { ImGui.Spacing(); ImGui.TextColored(mediaTest.Contains("failed", StringComparison.OrdinalIgnoreCase) ? ConfigStyle.Bad : ConfigStyle.Good, mediaTest); }
    }

    private void DrawHighlightSection()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.KeySetting(() => Toggle("Enable i+1 & unknown word highlighting", config.MiningHighlightEnabled, v => { config.MiningHighlightEnabled = v; highlights?.NotifySettingsChanged(); webView?.NotifyVocabActionsChanged(); }));
        if (!config.MiningHighlightEnabled) return;

        using var indent = ImRaii.PushIndent();
        var usesJiten = config.MiningHighlightSource is VocabHighlightSource.Jiten or VocabHighlightSource.JitenAndAnki;
        var usesAnki = config.MiningHighlightSource is VocabHighlightSource.Anki or VocabHighlightSource.JitenAndAnki;

        // 1. Source & Connection
        S("hl-src");
        if (usesJiten)
        {
            S("jiten-key");
            var testLabel = jitenTesting ? "Testing…" : "Test Jiten";
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(testLabel), 8 * scale);
            using (ImRaii.Disabled(jitenTesting))
                if (ImGui.SmallButton(testLabel)) _ = TestJitenAsync();
            if (string.IsNullOrWhiteSpace(config.JitenApiKey))
                ImGui.TextColored(ConfigStyle.Emphasis, "Paste your API key from the bottom of jiten.moe → Settings.");
            else if (jitenTest is not null)
                ImGui.TextColored(jitenTestError ? ConfigStyle.Bad : ConfigStyle.Good, jitenTest);
            else if (highlights?.Jiten.LastError is { Length: > 0 } jErr)
                ImGui.TextColored(ConfigStyle.Emphasis, jErr);
        }
        if (usesAnki && highlights is not null)
        {
            var syncing = highlights.Anki.Syncing;
            var syncLabel = syncing ? "Syncing Anki…" : "Sync Anki known words";
            using (ImRaii.Disabled(syncing))
                if (ImGui.SmallButton(syncLabel)) _ = highlights.Anki.StartSync();
            UiLayout.FlowSameLine(140 * scale, 8 * scale);
            if (highlights.Anki.LastError is { Length: > 0 } aErr) ImGui.TextColored(ConfigStyle.Bad, aErr);
            else if (highlights.Anki.SyncedCount > 0) ImGui.TextColored(ConfigStyle.Good, $"{highlights.Anki.SyncedCount:N0} known words synced");
            else ImGui.TextDisabled("Not synced yet (syncs automatically via AnkiConnect)");
        }

        // 2. Display & Filtering
        ConfigStyle.SubHeading("Display & Filtering", ConfigStyle.Secondary);
        S("hl-mode", "hl-style");
        ImGui.Spacing();
        ConfigStyle.Grid("##hl-display-grid", 220f,
            () =>
            {
                Toggle("Only show in mining mode", config.MiningHighlightOnlyInMiningMode, v => config.MiningHighlightOnlyInMiningMode = v);
                HelpMarker("Hides highlights during normal gameplay and shows them only while in controller reading mode, freeze-frame, dialogue backlog, or while holding your Scan key (Shift/Ctrl/Alt). Dialogue lines still prewarm in the background so highlights appear immediately.");
                Toggle("Ignore katakana words", config.MiningHighlightIgnoreKatakana, v => { config.MiningHighlightIgnoreKatakana = v; highlights?.NotifySettingsChanged(); });
                HelpMarker("Disregards katakana-only words in highlighting/i+1 analysis and skips sending katakana-only UI labels or names to Jiten.");
                if (usesJiten)
                    Toggle("Ignore proper nouns (Jiten)", config.MiningHighlightIgnoreProperNouns, v => { config.MiningHighlightIgnoreProperNouns = v; highlights?.NotifySettingsChanged(); });
            },
            () =>
            {
                Toggle("Highlight in menus & other UI", config.MiningHighlightMenus, v => config.MiningHighlightMenus = v);
                HelpMarker("Also underline/highlight unknown words in open menus, quest logs, and tooltips. Controller auto-focus still ignores random menus.");
                Toggle("Highlight in chat log", config.MiningHighlightChat, v => config.MiningHighlightChat = v);
                Toggle("Auto-focus in controller mode", config.ControllerAutoFocusMiningTarget, v => config.ControllerAutoFocusMiningTarget = v);
                HelpMarker("Automatically jumps the controller cursor to the first i+1 or unknown word when entering controller mode. Only targets dialogue, subtitles, battle talk, speech bubbles, or backlog — never random menus.");
            });

        // 3. Popup Buttons & Keybinds
        ConfigStyle.SubHeading("Popup Actions & Keybinds", ConfigStyle.Secondary);
        ConfigStyle.Grid("##hl-actions-grid", 220f,
            () =>
            {
                Toggle("Show Known button in popups", config.MiningHighlightShowKnownButton, v => { config.MiningHighlightShowKnownButton = v; webView?.NotifyVocabActionsChanged(); });
                HelpMarker("Adds a checkmark button to popup entries to mark words as known. Toggle off to hide the button (keybinds still work).");
                Toggle("Show Ignore button in popups", config.MiningHighlightShowIgnoreButton, v => { config.MiningHighlightShowIgnoreButton = v; webView?.NotifyVocabActionsChanged(); });
                HelpMarker("Adds an ignore button to popup entries to stop highlighting a word or compound. Toggle off to hide the button (keybinds still work).");
            },
            () =>
            {
                if (usesJiten)
                {
                    Toggle("Sync Known to Jiten.moe", config.MiningHighlightSyncKnownToJiten, v => { config.MiningHighlightSyncKnownToJiten = v; webView?.NotifyVocabActionsChanged(); });
                    HelpMarker("When marking a word as Known, also mark it as Mastered (Never Forget) on your Jiten.moe account. Toggle off to keep known marks local to FFXIV.");
                    Toggle("Sync Ignore to Jiten.moe (blacklist)", config.MiningHighlightSyncIgnoreToJiten, v => { config.MiningHighlightSyncIgnoreToJiten = v; webView?.NotifyVocabActionsChanged(); });
                    HelpMarker("When ignoring a word, also add it to your Jiten.moe blacklist. Toggle off to keep ignores local to FFXIV.");
                }
            });
        ImGui.Spacing();
        S("hl-known-key", "hl-ignore-key");
        if (ImGui.SmallButton("Configure controller buttons…##hl-ctrl-binds")) pendingSelectTab = KeybindsTabName;
        UiLayout.Tooltip("Bind Mark word known and Ignore word to controller buttons in Keybinds → Controller Mode.");

        // 4. Local Word Lists (only visible when non-empty)
        if (highlights is { KnownWordCount: > 0 } && Section("hl-known-list", $"Marked known locally ({highlights.KnownWordCount})", defaultOpen: false))
        {
            DrawRemovableWordChips("hl-kn", highlights.GetKnownWords(), scale, w => highlights.UnmarkWordKnown(w), highlights.ClearKnownWords, "Clear all known words");
        }
        if (highlights is { IgnoredWordCount: > 0 } && Section("hl-ignored-list", $"Ignored words ({highlights.IgnoredWordCount})", defaultOpen: false))
        {
            DrawRemovableWordChips("hl-ign", highlights.GetIgnoredWords(), scale, w => highlights.UnignoreWord(w), highlights.ClearIgnoredWords, "Clear all ignored words");
        }

        if (!Advanced) return;
        AdvancedDivider();
        if (usesJiten) S("jiten-url");
        if (usesAnki) S("anki-known-q");
        S("hl-max-freq");
        if (usesJiten)
        {
            ImGui.Spacing();
            ConfigStyle.Grid("##hl-adv-states", 210f,
                () => Toggle("Highlight Due & Leeches (Jiten)", config.MiningHighlightDueAndLeeches, v => { config.MiningHighlightDueAndLeeches = v; highlights?.NotifySettingsChanged(); }),
                () => Toggle("Highlight Learning / Young (Jiten)", config.MiningHighlightLearning, v => { config.MiningHighlightLearning = v; highlights?.NotifySettingsChanged(); }));
        }
        ImGui.Spacing();
        ConfigStyle.Grid("##hl-colors-grid", 200f,
            () =>
            {
                DrawHighlightColorPicker("i+1 target color", () => config.MiningHighlightIPlusOneColor, v => config.MiningHighlightIPlusOneColor = v, Defaults.MiningHighlightIPlusOneColor);
                if (config.MiningHighlightDueAndLeeches) DrawHighlightColorPicker("Due / Leech color", () => config.MiningHighlightDueColor, v => config.MiningHighlightDueColor = v, Defaults.MiningHighlightDueColor);
            },
            () =>
            {
                DrawHighlightColorPicker("Unknown word color", () => config.MiningHighlightUnknownColor, v => config.MiningHighlightUnknownColor = v, Defaults.MiningHighlightUnknownColor);
                if (config.MiningHighlightLearning) DrawHighlightColorPicker("Learning color", () => config.MiningHighlightLearningColor, v => config.MiningHighlightLearningColor = v, Defaults.MiningHighlightLearningColor);
            });
        ImGui.Spacing();
        if (ImGui.SmallButton("Clear highlight cache")) { highlights?.ClearCache(); jitenTest = "Cleared cached Jiten/highlight parses."; jitenTestError = false; }
        if (highlights is not null) { ImGui.SameLine(0, 8 * scale); ImGui.TextDisabled($"{highlights.CachedParseCount} cached · {highlights.Anki.SessionMinedCount} mined · {highlights.KnownWordCount} known · {highlights.IgnoredWordCount} ignored"); }
    }

    private static void DrawRemovableWordChips(string idPrefix, IReadOnlyList<string> words, float scale, Action<string> onRemove, Action onClearAll, string clearLabel)
    {
        ImGui.TextDisabled("Click any word to remove it.");
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var label = $"× {word}";
            if (i > 0) UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(label), 6 * scale);
            if (ImGui.SmallButton($"{label}##{idPrefix}-{i}")) onRemove(word);
        }
        ImGui.Spacing();
        if (ImGui.SmallButton($"{clearLabel}##{idPrefix}-clear")) onClearAll();
    }

    private void DrawHighlightColorPicker(string label, Func<uint> get, Action<uint> set, uint fallback)
    {
        var col = ImGui.ColorConvertU32ToFloat4(get());
        var rgb = new Vector3(col.X, col.Y, col.Z);
        if (ImGui.ColorEdit3(label, ref rgb, ImGuiColorEditFlags.NoInputs))
        {
            set(ImGui.ColorConvertFloat4ToU32(new Vector4(rgb.X, rgb.Y, rgb.Z, 1f)));
            config.Save();
            highlights?.NotifySettingsChanged();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            set(fallback);
            config.Save();
            highlights?.NotifySettingsChanged();
        }
        UiLayout.Tooltip("Right-click swatch to reset to default color.");
    }

    private void DrawTranslationSection()
    {
        ConfigStyle.KeySetting(() => Toggle("Enable AI sentence translation", config.TranslationEnabled, v => config.TranslationEnabled = v));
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

    private void DrawReaderTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("reader-voiced-blur", "Voiced Dialogue & Listening", () =>
        {
            Checkbox("Show indicator when voice line finishes", () => config.ShowVoiceFinishedIndicator, v => config.ShowVoiceFinishedIndicator = v);
            HelpMarker("Shows a small green check pip near the corner of the dialogue box once a voiced clip ends, so you know when it's safe to advance without auto-advance.");
            ConfigStyle.KeySetting(() => Checkbox("Blur dialogue box when voiced", () => config.BlurVoicedDialogue, v => config.BlurVoicedDialogue = v));
            if (!config.BlurVoicedDialogue) return;
            using var indent = ImRaii.PushIndent();
            ConfigStyle.Grid("##reader-blur-flags", 210f,
                () => { S("blur-nonspk"); Checkbox("Include battle talk", () => config.VoicedBlurIncludeBattleTalk, v => config.VoicedBlurIncludeBattleTalk = v); },
                () => { Checkbox("Reveal on mouse hover", () => config.VoicedBlurRevealOnHover, v => config.VoicedBlurRevealOnHover = v); Checkbox("Reveal when voice finishes", () => config.VoicedBlurRevealAfterVoice, v => config.VoicedBlurRevealAfterVoice = v); });
            ImGui.Spacing();
            S("blur-str", "blur-alpha", "ctrl-blur-b");
            if (config.ControllerBlurToggleButton != GamepadButtons.None) { using var blurIndent = ImRaii.PushIndent(); S("ctrl-blur-a"); }
            if (Advanced) { AdvancedDivider(); S("blur-excl"); }
        }, ConfigStyle.Primary, config.BlurVoicedDialogue ? "BLUR ON" : config.ShowVoiceFinishedIndicator ? "INDICATOR" : "OFF",
            config.BlurVoicedDialogue ? ConfigStyle.Good : config.ShowVoiceFinishedIndicator ? ConfigStyle.Secondary : ConfigStyle.Muted,
            "Visual voice-finished indicator and optional dialogue blur for listening practice (/hachidori blur).");

        ConfigStyle.Card("reader-overlay", "Reader Overlay", () =>
        {
            ConfigStyle.KeySetting(() => Checkbox("Enable reader overlay", () => config.ReaderEnabled, v => config.ReaderEnabled = v));
            FlowCheckbox("Only during dialogue", () => config.ReaderAutoShowWithDialogue, v => config.ReaderAutoShowWithDialogue = v, 14 * scale);
            FlowCheckbox("Show history", () => config.ReaderShowHistory, v => config.ReaderShowHistory = v, 14 * scale);
            ImGui.Spacing();
            S("rdr-anchor", "rdr-font");
            if (!Advanced) return;
            AdvancedDivider();
            Checkbox("Lock window", () => config.ReaderLocked, v => config.ReaderLocked = v);
            FlowCheckbox("Hide text until hovered", () => config.ReaderHideUntilHovered, v => config.ReaderHideUntilHovered = v, 14 * scale);
            S("rdr-alpha");
        }, ConfigStyle.Primary, config.ReaderEnabled ? "ON" : "OFF", config.ReaderEnabled ? ConfigStyle.Good : ConfigStyle.Muted);

        ConfigStyle.Card("reader-capture", "Captured Text & Player Name", () =>
        {
            ConfigStyle.SubHeading("Capture Sources", ConfigStyle.Secondary);
            Checkbox("Dialogue & cutscenes", () => config.CaptureTalk, v => config.CaptureTalk = v);
            FlowCheckbox("Battle talk", () => config.CaptureBattleTalk, v => config.CaptureBattleTalk = v, 14 * scale);
            FlowCheckbox("Chat", () => config.CaptureChat, v => config.CaptureChat = v, 14 * scale);
            ConfigStyle.SubHeading("Character Name", ConfigStyle.Secondary);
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
        }, ConfigStyle.Primary);
    }

    private double? LiveViewportAspect() =>
        media.Frames.ViewportAspectRatio ?? (ImGui.GetMainViewport().Size is { X: > 0, Y: > 0 } vp ? vp.X / (double)vp.Y : null);

    private void DrawPerformancePresetTiles(bool refreshDoctor = false)
    {
        var (supportsWv, aspect) = (webView?.PlatformSupported ?? false, LiveViewportAspect());
        var detected = PerformancePresets.Detect(config);
        void ApplyPerf(PerformancePreset p, string msg)
        {
            PerformancePresets.Apply(config, p);
            ApplyPerformanceChange();
            if (refreshDoctor) doctor.RunNow();
            resetNotice.Set(msg);
        }
        ConfigStyle.PresetTileRow(150f,
            ("##perf-low", "Low / Steam Deck", $"Built-in UI · No anim.\nSmall caches (~{PerformancePresets.EstimateForPreset(config, PerformancePreset.Low, supportsWv, aspect).TotalMb} MB).", detected == PerformancePreset.Low, () => ApplyPerf(PerformancePreset.Low, "Applied Low / Steam Deck performance preset.")),
            ("##perf-bal", "Balanced", $"On-demand clips.\nBalanced (~{PerformancePresets.EstimateForPreset(config, PerformancePreset.Balanced, supportsWv, aspect).TotalMb} MB).", detected == PerformancePreset.Balanced, () => ApplyPerf(PerformancePreset.Balanced, "Applied Balanced performance preset.")),
            ("##perf-high", "High / Instant", $"Pre-encoded clips.\nFast mine (~{PerformancePresets.EstimateForPreset(config, PerformancePreset.High, supportsWv, aspect).TotalMb} MB).", detected == PerformancePreset.High, () => ApplyPerf(PerformancePreset.High, "Applied High / Instant performance preset.")));
    }

    private void DrawPerformanceTab()
    {
        var (scale, supportsWv, aspect) = (ImGuiHelpers.GlobalScale, webView?.PlatformSupported ?? false, LiveViewportAspect());
        var (detected, est) = (PerformancePresets.Detect(config), PerformancePresets.Estimate(config, supportsWv, aspect));

        ConfigStyle.Card("perf-presets", "Performance Presets", () => DrawPerformancePresetTiles(),
            ConfigStyle.Primary, detected.ToString().ToUpperInvariant(), detected == PerformancePreset.Custom ? ConfigStyle.Emphasis : ConfigStyle.Secondary,
            "Choose a baseline for your hardware. Turn on Show advanced to fine-tune individual cache sizes.");

        var (shots, shotBytes, replays, replayBytes) = media.Timeline.CacheStats();
        var (clips, clipBytes) = media.ClipCacheStats();
        ConfigStyle.Card("perf-live", "Footprint & Live Caches", () =>
        {
            static void Cell(string heading, string value, Vector4? col, string sub) { ImGui.PushTextWrapPos(0f); ImGui.TextColored(ConfigStyle.Muted, heading); if (col is { } c) ImGui.TextColored(c, value); else ImGui.TextUnformatted(value); ImGui.TextDisabled(sub); ImGui.PopTextWrapPos(); }
            ConfigStyle.Grid("##perf-summary", 165f,
                () => Cell("In-Game Buffers", $"~{est.PluginProcessMb} MB", ConfigStyle.Secondary, $"Voice {est.VoiceBufferMb} · Anim {est.AnimationBufferMb} · Caches {est.LineCachesMb + est.LookupCachesMb} MB"),
                () => Cell("WebView2 Process", est.WebViewMb > 0 ? $"~{est.WebViewMb} MB" : "Off (0 MB)", est.WebViewMb > 0 ? ConfigStyle.Secondary : ConfigStyle.Good, est.WebViewMb > 0 ? "Separate OS process" : "Using built-in ImGui"),
                () => Cell("Live Cached Items", $"{service.LookupCacheCount} lookups · {service.AudioCacheCount} audio", null, $"{shots} shots ({ConfigStyle.FormatBytes(shotBytes)}) · {clips} clips ({ConfigStyle.FormatBytes(clipBytes)}) · {replays} voices ({ConfigStyle.FormatBytes(replayBytes)})"));
            ImGui.Spacing();
            if (ConfigStyle.AccentButton("Clear All Caches Now", ConfigStyle.Emphasis)) { service.ClearCache(); media.ClearCaches(); highlights?.ClearCache(); resetNotice.Set("Cleared lookup, audio, screenshot, voice replay, clip, and highlight caches."); }
        }, ConfigStyle.Primary, $"~{est.TotalMb} MB EST.", ConfigStyle.Secondary);

        ConfigStyle.Card("perf-quick", "Quick Performance Controls", () =>
        {
            ConfigStyle.KeySetting(() => S("renderer"));
            ConfigStyle.KeySetting(() => S("clip-mode"));
            ImGui.Spacing();
            Toggle("Cache line screenshots", config.CacheLineScreenshots, v => { config.CacheLineScreenshots = v; media.ApplyPerformanceSettings(); });
            UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Cache voice replays"), 18 * scale);
            Toggle("Cache voice replays", config.CacheReplayAudio, v => { config.CacheReplayAudio = v; media.ApplyPerformanceSettings(); });
        }, ConfigStyle.Primary);

        if (!Advanced) return;
        ConfigStyle.Card("perf-adv-caches", "Cache Sizes & Buffer Limits (Advanced)", () =>
        {
            ConfigStyle.SubHeading("Dictionary & Pronunciation Caches", ConfigStyle.Secondary);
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
        }, ConfigStyle.Primary, subtitle: "Set any cache size to 0 to disable that cache.");
    }

    private void DrawWebSocketsTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("gsm-bridge", "Live Text Feed (WebSocket Bridge)", () =>
        {
            DrawGsmBridgeSection(scale);
            if (config.PublishEnabled && ((config.PublishTalk && !config.CaptureTalk) || (config.PublishBattleTalk && !config.CaptureBattleTalk) || (config.PublishChat && !config.CaptureChat)))
                ImGui.TextColored(ConfigStyle.Emphasis, "A selected feed source is turned off in the Reader tab, so it won't be sent.");
        }, ConfigStyle.Primary, config.PublishEnabled ? (publisher.ClientCount > 0 ? "CONNECTED" : "LISTENING") : "OFF",
            config.PublishEnabled ? (publisher.ClientCount > 0 ? ConfigStyle.Good : ConfigStyle.Secondary) : ConfigStyle.Muted,
            "Sends live FFXIV text to GameSentenceMiner (GSM) or compatible texthookers over localhost WebSocket. Nothing leaves this PC.");

        ConfigStyle.Card("gsm-import", "Import from GameSentenceMiner (GSM)", () =>
        {
            using (ImRaii.Disabled(gsmImporting))
            {
                if (ConfigStyle.AccentButton("Import Settings from GSM", ConfigStyle.Secondary)) ImportGsmSettings();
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
                if (!gsmNoticeIsError && gsmImportedCardMapping && ImGui.SmallButton("Open Anki Card Mapping (Mining)")) pendingSelectTab = MiningTab;
            }
        }, ConfigStyle.Primary, gsmImportedCardMapping ? "IMPORTED" : null, ConfigStyle.Good,
            "Copies your GSM Anki Card Mapping (note type, fields, audio/image/translation targets), AI translation provider & keys, AnkiConnect URL, and FFmpeg path.");
    }

    private void DrawGsmBridgeSection(float scale)
    {
        ConfigStyle.KeySetting(() => Checkbox("Publish game text to GSM (WebSocket feed)", () => config.PublishEnabled, v => config.PublishEnabled = v));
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
            ConfigStyle.Grid("##gsm-sources-grid", 180f,
                () => { Checkbox("Dialogue & subtitles", () => config.PublishTalk, v => config.PublishTalk = v); Checkbox("Popups & choices", () => config.PublishPopups, v => config.PublishPopups = v); },
                () => { Checkbox("Battle talk", () => config.PublishBattleTalk, v => config.PublishBattleTalk = v); Checkbox("Chat", () => config.PublishChat, v => config.PublishChat = v); });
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

    private void DrawKeyboardMouseKeybinds()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ConfigStyle.Card("kb-km-hover", "Hover & Tooltip Hotkeys", () =>
        {
            ConfigStyle.KeySetting(() => S("scan-mod"));
            S("freeze-key");
        }, ConfigStyle.Primary, subtitle: "Keyboard and mouse triggers for scanning text and freezing transient tooltips.");

        ConfigStyle.Card("kb-km-global", "Global Shortcuts (Keyboard, Mouse & Back Paddles)", () =>
        {
            S("ctrl-tkey", "ctrl-rkey", "ctrl-bkey");
        }, ConfigStyle.Primary, subtitle: "Single-press OS shortcuts work even outside controller mode. Ideal for extra mouse buttons or Steam Deck / controller back paddles mapped to F13–F24.");

        ConfigStyle.Card("kb-km-vocab", "Popup Vocabulary Shortcuts (Jiten & Highlights)", () =>
        {
            S("hl-known-key", "hl-ignore-key");
        }, ConfigStyle.Primary, subtitle: "Active only while a dictionary popup is open — never intercepts normal gameplay keys when no popup is visible.");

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
                ImGui.TableNextColumn(); ImGui.TextColored(ConfigStyle.Secondary, cmd);
                ImGui.TableNextColumn(); ImGui.TextDisabled(desc);
                ImGui.TableNextColumn(); if (ImGui.SmallButton("Copy")) { ImGui.SetClipboardText(cmd); resetNotice.Set($"Copied {cmd}"); }
            }
        }, ConfigStyle.Primary, defaultOpen: false, subtitle: "Paste any command into an FFXIV macro to bind it to your hotbar or cross-hotbar.");
    }

    private void DrawLocalDictToolbar(float scale, OfflineMode off, string zipLabel, bool includeFfxiv)
    {
        using (ImRaii.Disabled(off.Importing))
        {
            if (ConfigStyle.AccentButton(zipLabel, ConfigStyle.Secondary)) StartBrowseZipImport();
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Import Yomitan settings…"), 6 * scale);
            using (ImRaii.Disabled(yomitanImporting)) if (ImGui.Button("Import Yomitan settings…")) StartBrowseYomitanSettingsImport();
            UiLayout.Tooltip("Import a Yomitan Settings JSON backup (Settings → Backup → Export Settings) to copy your Anki Card Mapping and dictionary priority order.");
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Install JMdict (EN)"), 6 * scale);
            if (ImGui.Button("Install JMdict (EN)")) _ = off.ImportFromUrlAsync(StandaloneDictionaries.StarterJmdictUrl, "JMdict (English)").ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
            UiLayout.Tooltip("Downloads official Yomitan JMdict_english.zip into the built-in dictionary engine.");
            if (includeFfxiv) { UiLayout.FlowSameLine(UiLayout.ButtonWidth("Install FFXIV Dict"), 6 * scale); if (ImGui.Button("Install FFXIV Dict")) _ = off.ImportFromUrlAsync(FfxivDictionary.DownloadUrl, FfxivDictionary.Title).ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); }); }
        }
        if (off.Importing && off.ImportProgress is { } prog) ImGui.TextColored(ConfigStyle.Secondary, prog);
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
                if (imported.HasAnkiMapping && ImGui.SmallButton("Open Card Mapping##yomitan-map")) pendingSelectTab = MiningTab;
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
