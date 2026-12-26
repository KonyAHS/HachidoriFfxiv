using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv.Ui;

public sealed partial class ConfigWindow
{
    private static readonly FreezeHotkey[] FreezeHotkeys = Enum.GetValues<FreezeHotkey>();
    private static readonly string[] FreezeHotkeyLabels = FreezeHotkeys.Select(FreezeFrameOverlay.HotkeyLabel).ToArray();
    private static readonly string[] ScanModifierNames = Enum.GetNames<ScanModifier>();
    private static readonly string[] VisualCaptureChoices = ["Off", "Screenshot only (lightweight)", "Animated AVIF (smallest)", "Animated WebP", "Animated GIF (no FFmpeg needed)"];
    private static readonly string[] SentenceAudioChoices = ["Off", "Game voice only", "Game voice → VOICEVOX TTS fallback", "Game voice → Custom TTS fallback", "VOICEVOX TTS only", "Custom TTS only"];
    private static readonly string[] ClipEncodingChoices = ["On-demand when mining (Low CPU)", "Pre-encode every line (more CPU and memory)"];
    private static readonly string[] VoiceSourceChoices = ["Game files (clean, nothing is recorded)", "Live recording (includes sound effects)"];
    private static readonly string[] VoiceBgmMixChoices = ["Same as in-game", "Clean voice + custom BGM level", "Clean voice only (no BGM)"];
    private static readonly string[] TtsOstBalanceChoices = ["Subtle", "Balanced (recommended)", "Prominent", "Follow in-game sliders", "Custom level"];
    private static readonly string[] HintsPositionChoices = ["Auto (avoid dialogue & popups)", "Top center", "Bottom center", "Top right", "Bottom right", "Top left", "Bottom left"];
    private static readonly string[] ReaderAnchorChoices = ["Free", "Above the dialogue box", "Below the dialogue box"];
    private static readonly string[] HighlightSourceChoices = ["Jiten.moe (API key)", "Anki (AnkiConnect)", "Jiten.moe + Anki"];
    private static readonly string[] HighlightModeChoices = ["i+1 & Unknown (distinct colors)", "i+1 Only (1 unknown word per sentence)", "All Unknown (uniform)"];
    private static readonly string[] HighlightStyleChoices = ["Underline", "Soft fill", "Underline + fill"];

    private void SaveWithPerf() { config.PerformancePreset = PerformancePresets.Detect(config); config.Save(); media.ApplyPerformanceSettings(); }

    /// <summary>Single source of truth for every searchable setting control (used by both tabs and search results).</summary>
    private void BuildSettingsRegistry()
    {
        void Reg(string? key, string tab, string sec, string lbl, string kw, bool adv, Action draw)
        {
            if (key is not null) controls[key] = draw;
            catalog.Add(new(tab, sec, lbl, kw, adv, draw));
        }
        void Ctrl(string key, Action draw) => controls[key] = draw;

        Reg(null, "Popup", "Hover & Scanning", "Hover game text", "native hover dialogue subtitles scan", false, () => Checkbox("Hover game text", () => config.NativeTextHover, v => config.NativeTextHover = v));
        Reg(null, "Popup", "Hover & Scanning", "Include chat", "native chat hover logbox", false, () => Checkbox("Include chat", () => config.NativeChatHover, v => config.NativeChatHover = v));
        Reg(null, "Popup", "Hover & Scanning", "Speech bubbles", "npc speech bubbles balloon minitalk overhead hover", false, () => Checkbox("Speech bubbles", () => config.NativeSpeechBubbleHover, v => config.NativeSpeechBubbleHover = v));
        Reg("scan-mod", "Popup", "Hover & Scanning", "Scan key", "modifier shift ctrl alt trigger hotkey", false, () => Combo("Scan key", (int)config.ScanModifier, ScanModifierNames, v => { config.ScanModifier = (ScanModifier)v; Changed(true); }, 200f, 110f, "None scans on hover, like JL's default. Alt over a headword kanji (or clicking it) opens kanji info."));
        Reg("freeze-key", KeybindsTabName, "Hover & Tooltip Hotkeys", "Freeze tooltips hotkey", "freeze frame tooltip item action skill snapshot", false, DrawFreezeHotkeyControl);
        Reg("prepare-next", "Popup", "Hover & Scanning", "Prepare upcoming story lines", "prefetch preload next line story quest cutscene faster hover segment", true, () => { Checkbox("Prepare upcoming story lines", () => config.PrepareUpcomingLines, v => config.PrepareUpcomingLines = v); HelpMarker("Splits the next lines of a story scene into words while you read, so hovering them is instant. They only go to your dictionary, never to an online service."); });
        Reg("local-first", "Setup", "Dictionaries & Connection", "Read from the offline copy first", "offline copy local dictionary faster lookup relay browser", true, () => { Toggle("Read dictionaries from the offline copy when it is up to date", config.PreferLocalDictionaries, v => { config.PreferLocalDictionaries = v; service.ClearCache(); }); HelpMarker("Lookups skip the browser while the offline copy holds the same dictionaries as Hachidori. Settings, statistics, audio and cards still go through Hachidori."); });
        Reg(null, "Popup", "Hover & Scanning", "Whole-word hover (tokenizer)", "tokenized hover word segment", true, () => Checkbox("Whole-word hover (tokenizer)", () => config.TokenizedHover, v => config.TokenizedHover = v));
        Reg(null, "Popup", "Hover & Scanning", "Other native windows", "experimental addons ui windows", true, () => Checkbox("Other native windows (experimental)", () => config.NativeOtherTextHover, v => config.NativeOtherTextHover = v));
        Reg(null, "Popup", "Hover & Scanning", "Show hover target boxes (debug)", "debug boxes overlay hitbox", true, () => Checkbox("Show hover target boxes (debug)", () => config.NativeHoverDebug, v => config.NativeHoverDebug = v));
        Reg("scan-len", "Popup", "Hover & Scanning", "Scan length", "characters max length lookup", true, () => NumberInt("Scan length", () => config.ScanLength, v => { config.ScanLength = v; Changed(true); }, 4, 32, Defaults.ScanLength, "Maximum characters sent per lookup scan."));
        Reg("max-res", "Popup", "Hover & Scanning", "Max results", "entries limit count", true, () => NumberInt("Max results", () => config.MaxResults, v => { config.MaxResults = v; Changed(true); }, 1, 32, Defaults.MaxResults, "Maximum dictionary entries shown in a popup."));
        Reg("max-depth", "Popup", "Hover & Scanning", "Nested popups", "depth recursive inside popup", true, () => NumberInt("Nested popups", () => config.MaxPopupDepth, v => { config.MaxPopupDepth = v; Changed(true); }, 1, 8, Defaults.MaxPopupDepth, "How many nested popups deep you can look up definitions inside definitions."));
        Reg(null, "Popup", "Hover & Scanning", "Japanese characters only", "japanese kana kanji filter", true, () => Checkbox("Only start scans on Japanese characters", () => config.ScanOnlyJapanese, v => config.ScanOnlyJapanese = v));
        Reg(null, "Popup", "Hover & Scanning", "Personal dictionary", "custom personal dict", true, () => Checkbox("Use personal dictionary", () => config.UsePersonalDictionary, v => config.UsePersonalDictionary = v));

        Reg("renderer", "Popup", "Look & Renderer", "Popup renderer", "webview2 browser imgui theme renderer", false, DrawPopupRendererControl);
        Reg("theme", "Popup", "Look & Renderer", "Theme override", "palette crystal nazeka jl bee default", false, DrawThemeOverrideControl);
        Reg("variant", "Popup", "Look & Renderer", "Color variant", "grey beige retro blue crystal scheme", true, DrawVariantOverrideControl);
        Reg("pop-w", "Popup", "Look & Renderer", "Popup width", "size px wide window", true, () => NumberFloat("Popup width", () => config.PopupWidth, v => { config.PopupWidth = v; Changed(true); }, 280, 900, Defaults.PopupWidth, "%.0f", "px"));
        Reg("pop-h", "Popup", "Look & Renderer", "Popup max height", "size px tall scroll window", true, () => NumberFloat("Popup max height", () => config.PopupMaxHeight, v => { config.PopupMaxHeight = v; Changed(true); }, 160, 1000, Defaults.PopupMaxHeight, "%.0f", "px"));
        Reg("pop-font", "Popup", "Look & Renderer", "Popup font size", "text scale bigger smaller px", false, () => NumberFloat("Popup font size", () => config.PopupFontSize, v => config.PopupFontSize = v, 12, 36, Defaults.PopupFontSize, "%.0f", "px", deferSave: () => Changed(true)));
        Reg("pop-alpha", "Popup", "Look & Renderer", "Popup opacity", "alpha transparency background", true, () => NumberFloat("Popup opacity", () => config.PopupBackgroundAlpha, v => { config.PopupBackgroundAlpha = v; Changed(true); }, 0.3f, 1f, Defaults.PopupBackgroundAlpha, "%.2f"));
        Reg("hide-delay", "Popup", "Look & Renderer", "Hide delay", "close timeout linger seconds", true, () => NumberFloat("Hide delay (s)", () => config.HideDelaySeconds, v => { config.HideDelaySeconds = v; Changed(true); }, 0f, 2f, Defaults.HideDelaySeconds, "%.2f", "s"));
        Reg(null, "Popup", "Look & Renderer", "Auto-hide on mouse leave", "auto hide root close", true, () => Checkbox("Hide popup when mouse leaves", () => config.AutoHideRootPopup, v => config.AutoHideRootPopup = v));
        Reg("extra-css", "Popup", "Look & Renderer", "Extra popup CSS", "custom css colors border style", true, DrawExtraCssControl);
        Ctrl("follow-alpha", () => Toggle("Use Hachidori's popup opacity", config.FollowHachidoriOpacity, v => { config.FollowHachidoriOpacity = v; webView?.NotifySettingsChanged(); }));
        Ctrl("apply-css", () => { Toggle("Apply Hachidori's custom popup CSS", config.ApplyHachidoriCustomCss, v => { config.ApplyHachidoriCustomCss = v; webView?.NotifySettingsChanged(); }); HelpMarker("Hachidori's Custom popup CSS and the CSS of enabled user scripts."); });
        Ctrl("auto-sync-wv", () => { Toggle("Auto-sync Hachidori Web when Hachidori updates", config.AutoSyncWebViewBundle, v => { config.AutoSyncWebViewBundle = v; webView?.NotifySettingsChanged(); }); HelpMarker("Matches your Hachidori version, from your own browser or from the GitHub releases this plugin was checked with, and rolls back if an update fails to load. “Sync Web UI” also installs newer releases."); });
        Ctrl("wv-bundle", () => TextInput("Custom Hachidori extension folder", () => config.WebViewBundlePath, v => config.WebViewBundlePath = v, 512, 260f, 120f, "blank: auto-detect Chrome/Edge or download", onCommit: () => { config.Save(); if (webView is not null) _ = webView.SyncBundleNowAsync(force: true); }, help: "An unpacked Hachidori extension folder (with manifest.json), for testing local builds."));

        Reg(null, "Popup", "Contents & Audio", "Frequencies", "show freq rank jpdb bccwj", false, () => Checkbox("Frequencies", () => config.ShowFrequencies, v => config.ShowFrequencies = v));
        Reg(null, "Popup", "Contents & Audio", "Pitch accent", "show accent downstep heiban odaka", false, () => Checkbox("Pitch accent", () => config.ShowPitchAccent, v => config.ShowPitchAccent = v));
        Reg(null, "Popup", "Contents & Audio", "Dictionary names", "show dict badge label", true, () => Checkbox("Dictionary names", () => config.ShowDictionaryNames, v => config.ShowDictionaryNames = v));
        Reg(null, "Popup", "Contents & Audio", "Auto-play audio", "audio sound speak pronunciation automatic", false, () => Checkbox("Auto-play audio", () => config.AutoPlayAudio, v => config.AutoPlayAudio = v));
        Reg("audio-vol", "Popup", "Contents & Audio", "Audio volume", "audio loudness sound", false, () => NumberFloat("Volume", () => config.AudioVolume, v => { config.AudioVolume = v; Changed(true); }, 0f, 1f, Defaults.AudioVolume, "%.2f"));
        Reg(null, "Popup", "Contents & Audio", "Deinflection", "conjugation trace grammar", true, () => Checkbox("Deinflection trace", () => config.ShowInflections, v => config.ShowInflections = v));
        Reg(null, "Popup", "Contents & Audio", "Definition tags", "pos tags noun verb", true, () => Checkbox("Definition tags", () => config.ShowDefinitionTags, v => config.ShowDefinitionTags = v));
        Reg(null, "Popup", "Contents & Audio", "Lookup counts", "statistics times looked up", true, () => Checkbox("Lookup counts", () => config.ShowLookupCounts, v => config.ShowLookupCounts = v));
        Reg(null, "Popup", "Contents & Audio", "Lookup blur", "recall blur hide definition", true, () => Checkbox("Honour lookup blur", () => config.HonourDefinitionBlur, v => config.HonourDefinitionBlur = v));

        Reg(null, SetupTab, "Dictionaries", "Import Yomitan settings", "yomitan backup json anki fields dictionary order priority import", false, () => { if (ImGui.SmallButton("Import Yomitan settings…")) StartBrowseYomitanSettingsImport(); });
        Reg("visual-cap", "Mining", "Card Media", "Visual capture mode", "screenshot picture animation gif avif webp video", false, DrawVisualCaptureControl);
        Reg("gif-whole", "Mining", "Card Media", "Capture full line duration", "whole line full duration animation gif avif webp clip", true, () => { var w = config.GifWholeLine; if (ImGui.Checkbox("Capture full line duration", ref w)) { config.GifWholeLine = w; ApplyPerformanceChange(); } HelpMarker("Captures the entire dialogue line until it advances, closes, or its voice finishes (up to the max length cap). Automatically thins frames on very long lines to keep memory and file size bounded. AVIF or WebP is strongly recommended over GIF."); });
        Reg("gif-max-s", "Mining", "Card Media", "Max line animation (s)", "whole line full duration max cap seconds gif avif", true, () => NumberInt("Max line animation (s)", () => config.GifMaxSeconds, v => config.GifMaxSeconds = v, 5, 30, Defaults.GifMaxSeconds, "Upper duration limit for full-line animations so long reading pauses or AFK lines do not record indefinitely.", ApplyPerformanceChange));
        Reg("sent-audio", "Mining", "Card Media", "Sentence audio mode", "record voice wasapi tts voicevox aivisspeech audio", false, DrawSentenceAudioControl);
        Reg("anki-toast", "Mining", "Card Media", "Toast on mine", "anki notification toast card created", true, () => { Toggle("Show notification when a card is created", config.NotifyOnAnkiMine, v => config.NotifyOnAnkiMine = v); HelpMarker("Shows a small Dalamud toast notification whenever a card is added to Anki."); });
        Reg("shot-w", "Mining", "Card Media", "Screenshot max width", "resolution size px", true, () => NumberInt("Screenshot max width", () => config.ScreenshotMaxWidth, v => config.ScreenshotMaxWidth = v, 640, 3840, Defaults.ScreenshotMaxWidth, deferSave: config.Save));
        Reg("shot-q", "Mining", "Card Media", "Screenshot JPEG quality", "compression image", true, () => NumberFloat("Screenshot JPEG quality", () => config.ScreenshotQuality, v => config.ScreenshotQuality = v, 0.5f, 1f, Defaults.ScreenshotQuality, "%.2f", deferSave: config.Save));
        Ctrl("avif-crf", () => NumberInt("AVIF quality (CRF, lower is better)", () => config.AvifCrf, v => config.AvifCrf = v, 18, 50, Defaults.AvifCrf, deferSave: config.Save));
        Ctrl("webp-q", () => NumberInt("WebP quality", () => config.WebpQuality, v => config.WebpQuality = v, 40, 95, Defaults.WebpQuality, deferSave: config.Save));
        Reg("ffmpeg", "Mining", "Card Media", "FFmpeg path", "ffmpeg binary exe encoder", true, () => TextInput("FFmpeg path", () => config.FfmpegPath, v => config.FfmpegPath = v, 512, 260f, 120f, PlatformInfo.Current.IsWine ? "blank: auto-detect (or /usr/bin/ffmpeg)" : "blank: find automatically", onCommit: () => { config.FfmpegPath = PlatformInfo.Current.NormalizeHostPath(config.FfmpegPath); config.Save(); media.RefreshFfmpegPath(); }));
        Reg("voice-src", "Mining", "Card Media", "Voice source", "voice record recording live game files loopback wasapi memory", true, () => Combo("Voice source", (int)config.VoiceSource, VoiceSourceChoices, i => { config.VoiceSource = (VoiceSource)i; SaveWithPerf(); }, 260f, 120f, "Game files: takes the whole line and its music from FFXIV's own sound files as soon as you mine, without recording anything.\nLive recording: keeps the last minutes of game sound in memory and cuts the line out once it has finished, so sound effects are included."));
        Reg("voice-mix", "Mining", "Card Media", "Voice / BGM mix", "voice bgm ost music mix ingame in-game clean dry card", true, () => Combo("Voice / BGM mix", (int)config.VoiceBgmMixMode, VoiceBgmMixChoices, i => { config.VoiceBgmMixMode = (VoiceBgmMixMode)i; config.Save(); }, 260f, 120f, "Same as in-game: the voice with the music that was playing, balanced like your in-game BGM and Voice sliders. With live recording this is exactly what you heard, sound effects included.\nClean voice + custom BGM level: extracts clean voice and clean OST directly from FFXIV files (no SFX or UI clicks) and mixes them at your custom BGM level below.\nClean voice only: extracts pure dialogue voice from FFXIV files with no BGM or SFX."));
        Reg("voice-ost-vol", "Mining", "Card Media", "Voice card BGM level", "voice bgm ost volume custom mix card level", true, () => NumberFloat("Voice card BGM level", () => config.VoiceOstVolume, v => config.VoiceOstVolume = v, 0.05f, 1.0f, Defaults.VoiceOstVolume, "%.2f", help: "Target loudness of the clean OST relative to the game voice line (0.28 = subtle background music, 0.50 = louder), independent of your in-game BGM slider.", deferSave: config.Save));
        Ctrl("voice-ost-mute", () => { Toggle("Skip BGM when muted in-game##voice-ost-mute", config.VoiceOstRespectMute, v => config.VoiceOstRespectMute = v); HelpMarker("When on, leaves voiced cards dry if FFXIV's BGM slider is muted or at zero. Turn off to still include the scene's OST on cards even when you mute BGM in-game."); });
        Reg("voice-ratio", "Mining", "Card Media", "Voice detection ratio", "bgm music threshold", true, () => NumberFloat("Voice detection", () => config.VoiceDetectionRatio, v => config.VoiceDetectionRatio = v, 1.2f, 6f, Defaults.VoiceDetectionRatio, "%.1f", "×", "How much louder than the music before it a line must be to count as voiced. Raise it if unvoiced lines get music clips instead of TTS; lower it if quiet voices are missed.", config.Save));
        Reg("max-line-s", "Mining", "Card Media", "Longest voice line", "max clip duration seconds", true, () => NumberInt("Longest voice line (s)", () => config.MaxLineSeconds, v => config.MaxLineSeconds = v, 5, 60, Defaults.MaxLineSeconds, deferSave: config.Save));
        Reg("tts-url", "Mining", "Card Media", "TTS address", "voicevox url port endpoint", true, () => TextInput(config.TtsMode == TtsMode.Voicevox ? "Engine address" : "TTS URL", () => config.TtsUrl, v => config.TtsUrl = v, 512, 260f, 120f, help: config.TtsMode == TtsMode.Voicevox ? "VOICEVOX: http://127.0.0.1:50021 · AivisSpeech: http://127.0.0.1:10101" : "{text} becomes the sentence and {speaker} the speaker below. The URL must return audio (WAV, MP3 or Ogg)."));
        Reg("tts-spk", "Mining", "Card Media", "TTS speaker", "voicevox speaker id", false, () => TextInput("Speaker / voice", () => config.TtsSpeaker, v => config.TtsSpeaker = v, 128, 220f, 110f, trim: false));
        Reg("tts-ost", "Mining", "Card Media", "Mix OST into TTS", "ost bgm music tts inject", true, () => { Toggle("Mix current playing OST into TTS", config.TtsInjectOst, v => config.TtsInjectOst = v); HelpMarker("Mixes the track that is playing, taken clean from the game files, under the TTS voice."); });
        Reg("tts-ost-balance", "Mining", "Card Media", "OST balance", "ost bgm music tts volume level loud quiet subtle balanced prominent ingame in-game slider match mix", true, () => Combo("OST balance", (int)config.TtsOstBalance, TtsOstBalanceChoices, i => { config.TtsOstBalance = (TtsOstBalance)i; config.Save(); }, 260f, 120f, "How loud the music is under the TTS voice. Every track is matched by perceived loudness and sudden swells are held back, so one choice fits quiet and loud music alike.\nFollow in-game sliders: moves with your FFXIV BGM and Voice sliders, never above Prominent.\nUse Preview to hear it."));
        Ctrl("tts-ost-vol", () => NumberFloat("Custom OST level", () => config.TtsOstCustomLevel, v => config.TtsOstCustomLevel = v, 0.05f, 1.0f, Defaults.TtsOstCustomLevel, "%.2f", help: $"Loudness of the music relative to the TTS voice (Subtle = {OstBalance.SubtleLevel:0.00}, Balanced = {OstBalance.BalancedLevel:0.00}, Prominent = {OstBalance.ProminentLevel:0.00}, 1.00 = as loud as the voice).", deferSave: config.Save));
        Ctrl("tts-ost-mute", () => { Toggle("Skip OST when game BGM is muted", config.TtsOstRespectMute, v => config.TtsOstRespectMute = v); HelpMarker("When on, leaves TTS dry if FFXIV's BGM slider is muted or at zero."); });

        Reg(null, "Mining", "Sentence Translation", "Enable AI translation", "ai llm translate gemini groq openai deepl claude codex", false, () => Toggle("Enable AI sentence translation", config.TranslationEnabled, v => config.TranslationEnabled = v));
        Reg("tl-official", "Mining", "Sentence Translation", "Prefer the official translation", "official localisation localization english german french game text story quest", false, () => { Toggle("Prefer the game's official translation", config.UseOfficialTranslation, v => config.UseOfficialTranslation = v); HelpMarker("Uses the published English, German or French text for story lines and your AI provider for everything else. It is instant and free, but the localisation often says something quite different from the Japanese line."); });
        Reg("tl-prov", "Mining", "Sentence Translation", "Translation provider", "gemini groq openai ollama lmstudio deepl codex claude", false, () => Combo("Provider", (int)config.TranslationProvider, ProviderNames, i => { config.TranslationProvider = (TranslationProvider)i; config.Save(); }, 240f, 120f));
        Ctrl("tl-lang", () => TextInput("Translate into", () => config.TranslationLanguage, v => config.TranslationLanguage = v, 64, 200f, 100f));
        Ctrl("tl-ctx", () => NumberInt("Dialogue context lines", () => config.DialogueContextLength, v => config.DialogueContextLength = v, -1, 20, Defaults.DialogueContextLength, "Lines before and after the mined one. 0: none, -1: all captured lines.", config.Save));
        Ctrl("tl-temp", () => NumberFloat("Temperature", () => (float)config.TranslationTemperature, v => config.TranslationTemperature = Math.Round(v, 2), 0f, 2f, (float)Defaults.TranslationTemperature, "%.2f", deferSave: config.Save));
        Ctrl("tl-topp", () => NumberFloat("Top P", () => (float)config.TranslationTopP, v => config.TranslationTopP = Math.Round(v, 2), 0f, 1f, (float)Defaults.TranslationTopP, "%.2f", deferSave: config.Save));
        Ctrl("tl-tok", () => NumberInt("Max output tokens", () => config.TranslationMaxTokens, v => config.TranslationMaxTokens = v, 64, 65536, Defaults.TranslationMaxTokens, deferSave: config.Save));
        Reg("anki-url", "Mining", "AnkiConnect", "AnkiConnect address", "url port 8765 anki", true, () => TextInput("AnkiConnect address", () => config.AnkiConnectUrl, v => config.AnkiConnectUrl = v, 256, 260f, 120f));
        Reg("anki-key", "Mining", "AnkiConnect", "AnkiConnect API key", "anki key auth token", true, () => TextInput("AnkiConnect API key", () => config.AnkiConnectApiKey, v => config.AnkiConnectApiKey = v, 256, 240f, 120f, "blank: use Hachidori's API key", ImGuiInputTextFlags.Password));

        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Enable word highlighting", "jiten moe i+1 highlight unknown mining vocab known words", false, () => Toggle("Enable i+1 & unknown word highlighting", config.MiningHighlightEnabled, v => { config.MiningHighlightEnabled = v; highlights?.NotifySettingsChanged(); }));
        Reg("hl-src", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Known words source", "jiten moe anki ankiconnect source vocabulary", false, () => Combo("Known words source", (int)config.MiningHighlightSource, HighlightSourceChoices, i => { config.MiningHighlightSource = (VocabHighlightSource)i; config.Save(); highlights?.NotifySettingsChanged(); }, 250f, 120f, "Jiten.moe uses your Jiten profile and morphological parser. Anki uses your local AnkiConnect notes + Hachidori's tokenizer. Jiten + Anki overlays your local Anki cards on top of Jiten."));
        Reg("hl-mode", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Highlight mode", "i+1 unknown only all sentence target", false, () => Combo("Highlight mode", (int)config.MiningHighlightMode, HighlightModeChoices, i => { config.MiningHighlightMode = (VocabHighlightMode)i; config.Save(); highlights?.NotifySettingsChanged(); }, 260f, 120f, "i+1 sentences have exactly one unknown word — ideal mining targets."));
        Reg("hl-style", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Highlight style", "underline fill tint visual style color", false, () => Combo("Highlight style", (int)config.MiningHighlightStyle, HighlightStyleChoices, i => { config.MiningHighlightStyle = (HighlightDrawStyle)i; config.Save(); highlights?.NotifySettingsChanged(); }, 220f, 110f));
        Reg("jiten-key", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Jiten.moe API key", "jiten api key token auth", false, () => TextInput("Jiten API key", () => config.JitenApiKey, v => config.JitenApiKey = v, 256, 250f, 110f, "from jiten.moe → Settings", ImGuiInputTextFlags.Password, onCommit: () => { config.Save(); highlights?.ClearCache(); }));
        Reg("jiten-url", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Jiten API URL", "jiten endpoint server url self hosted", true, () => TextInput("Jiten API URL", () => config.JitenApiUrl, v => config.JitenApiUrl = v, 256, 260f, 120f, JitenClient.DefaultApiUrl, onCommit: () => { config.Save(); highlights?.ClearCache(); }));
        Reg("anki-known-q", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Anki known-words query", "anki filter deck query search known words", true, () => TextInput("Anki search filter", () => config.AnkiKnownWordsQuery, v => config.AnkiKnownWordsQuery = v, 256, 260f, 120f, "blank: all notes (e.g. deck:Mining)", onCommit: () => { config.Save(); if (highlights is not null) _ = highlights.Anki.StartSync(); }));
        Reg("hl-max-freq", "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Max frequency rank", "jiten frequency filter common rare limit rank", true, () => NumberInt("Max frequency rank (0 = any)", () => config.MiningHighlightMaxFrequency, v => { config.MiningHighlightMaxFrequency = v; config.Save(); highlights?.NotifySettingsChanged(); }, 0, 100_000, Defaults.MiningHighlightMaxFrequency, "Only highlight unknown words whose Jiten frequency rank is at or below this number (e.g. 30000). Set to 0 to highlight all unknown words."));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Only show in mining mode", "mining mode controller freeze backlog shift modifier hide normal gameplay highlight", true, () => Toggle("Only show in mining mode", config.MiningHighlightOnlyInMiningMode, v => config.MiningHighlightOnlyInMiningMode = v));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Ignore katakana words", "katakana ignore skip loanwords fantasy names ui jiten highlight", true, () => Toggle("Ignore katakana words", config.MiningHighlightIgnoreKatakana, v => { config.MiningHighlightIgnoreKatakana = v; highlights?.NotifySettingsChanged(); }));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Ignore proper nouns (Jiten)", "proper nouns names places jiten ignore highlight", true, () => Toggle("Ignore proper nouns (Jiten)", config.MiningHighlightIgnoreProperNouns, v => { config.MiningHighlightIgnoreProperNouns = v; highlights?.NotifySettingsChanged(); }));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Highlight in menus & other UI", "menus tooltips ui windows highlight", true, () => Toggle("Highlight in menus & other UI", config.MiningHighlightMenus, v => config.MiningHighlightMenus = v));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Highlight in chat log", "chat log highlight unknown words", true, () => Toggle("Highlight in chat log", config.MiningHighlightChat, v => config.MiningHighlightChat = v));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Show Known button in popups", "known button popup checkmark jiten never forget hide toggle", true, () => Toggle("Show Known button in popups", config.MiningHighlightShowKnownButton, v => { config.MiningHighlightShowKnownButton = v; webView?.NotifyVocabActionsChanged(); }));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Show Ignore button in popups", "ignore button popup blacklist hide toggle", true, () => Toggle("Show Ignore button in popups", config.MiningHighlightShowIgnoreButton, v => { config.MiningHighlightShowIgnoreButton = v; webView?.NotifyVocabActionsChanged(); }));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Sync Known to Jiten.moe", "known mastered never forget jiten sync api", true, () => Toggle("Sync Known to Jiten.moe", config.MiningHighlightSyncKnownToJiten, v => { config.MiningHighlightSyncKnownToJiten = v; webView?.NotifyVocabActionsChanged(); }));
        Reg(null, "Mining", "Word Highlighting (i+1 & Jiten.moe)", "Sync Ignore to Jiten.moe (blacklist)", "ignore blacklist jiten sync exclude word popup button", true, () => Toggle("Sync Ignore to Jiten.moe (blacklist)", config.MiningHighlightSyncIgnoreToJiten, v => { config.MiningHighlightSyncIgnoreToJiten = v; webView?.NotifyVocabActionsChanged(); }));
        Reg("hl-known-key", KeybindsTabName, "Popup Vocabulary Shortcuts", "Mark word known keybind", "keybind hotkey shortcut known mastered jiten popup", true, () => DrawKeybindControl(KeybindRecordTarget.MarkKnown, "Mark word known", "mark-known-key", config.MarkKnownKey, config.MarkKnownKeyCtrl, config.MarkKnownKeyShift, config.MarkKnownKeyAlt, "Optional keybind to toggle the selected popup word as Known (works with any open popup, even if the button is hidden). Click Clear to disable."));
        Reg("hl-ignore-key", KeybindsTabName, "Popup Vocabulary Shortcuts", "Ignore word keybind", "keybind hotkey shortcut ignore blacklist jiten popup", true, () => DrawKeybindControl(KeybindRecordTarget.IgnoreWord, "Ignore word", "ignore-word-key", config.IgnoreWordKey, config.IgnoreWordKeyCtrl, config.IgnoreWordKeyShift, config.IgnoreWordKeyAlt, "Optional keybind to toggle ignoring the selected popup word from highlights (works with any open popup, even if the button is hidden). Click Clear to disable."));
        Reg(null, KeybindsTabName, "Controller Behavior", "Auto-focus highlighted word on enter", "controller auto focus jump i+1 unknown jiten dialogue text box", true, () => Toggle("Auto-focus highlighted word on enter", config.ControllerAutoFocusMiningTarget, v => config.ControllerAutoFocusMiningTarget = v));

        Reg(null, WebSocketsTab, "Live Text Feed", "Publish text for GSM", "gsm gamesentenceminer websocket texthooker feed 6677", false, () => Checkbox("Publish text to GSM", () => config.PublishEnabled, v => config.PublishEnabled = v));
        Reg("pub-port", WebSocketsTab, "Live Text Feed", "GSM WebSocket port", "gsm gamesentenceminer textractor lunatranslator agent 6677 websocket", true, () => PortInput("GSM WebSocket port", () => config.PublishPort, v => { config.PublishPort = v; Changed(true); }, Defaults.PublishPort));
        Reg(null, WebSocketsTab, "Import from GSM", "Import Settings from GSM", "gsm gamesentenceminer import anki card mapping fields ai translation ffmpeg", false, () => { if (ImGui.SmallButton("Import Settings from GSM")) ImportGsmSettings(); });

        Reg("clip-mode", "Performance", "Manual Tuning", "Clip encoding mode", "lazy eager on-demand ffmpeg cpu animation", true, () => Combo("Clip encoding", config.EagerEncodeClips ? 1 : 0, ClipEncodingChoices, idx => { config.EagerEncodeClips = idx == 1; SaveWithPerf(); }, 260f, 120f, "The clip is added in the background after the card is saved, so on-demand does not make you wait. Pre-encoding runs FFmpeg for every line, mined or not."));
        Reg(null, "Performance", "Manual Tuning", "Cache line screenshots", "memory cache backlog jpeg screenshots", true, () => Toggle("Cache line screenshots", config.CacheLineScreenshots, v => { config.CacheLineScreenshots = v; media.ApplyPerformanceSettings(); }));
        Reg(null, "Performance", "Manual Tuning", "Cache voice replays", "memory cache backlog replay audio", true, () => Toggle("Cache voice replays", config.CacheReplayAudio, v => { config.CacheReplayAudio = v; media.ApplyPerformanceSettings(); }));
        Reg("c-lookup", "Performance", "Cache Sizes & Buffers", "Lookup cache size", "memory cache lookup results", true, () => NumberInt("Lookup cache", () => config.LookupCacheSize, v => config.LookupCacheSize = v, 0, PerformanceModel.MaxLookupCache, Defaults.LookupCacheSize, "Recent dictionary lookups kept in memory, about a third of a megabyte each (0 disables).", ApplyPerformanceChange));
        Reg("c-seg", "Performance", "Cache Sizes & Buffers", "Word segment cache size", "memory cache tokenizer segment", true, () => NumberInt("Word segment cache", () => config.SegmentCacheSize, v => config.SegmentCacheSize = v, 0, 512, Defaults.SegmentCacheSize, "Max tokenized sentences cached in memory (0 disables).", ApplyPerformanceChange));
        Reg("c-audio", "Performance", "Cache Sizes & Buffers", "Pronunciation audio cache", "memory cache audio pronunciation", true, () => NumberInt("Pronunciation audio cache", () => config.AudioCacheSize, v => config.AudioCacheSize = v, 0, 256, Defaults.AudioCacheSize, "Max fetched word pronunciations kept in RAM (0 disables).", ApplyPerformanceChange));
        Reg("c-shots", "Performance", "Cache Sizes & Buffers", "Max cached screenshots", "memory cache screenshots count", true, () => NumberInt("Max cached screenshots", () => config.MaxCachedScreenshots, v => config.MaxCachedScreenshots = v, 0, 100, Defaults.MaxCachedScreenshots, deferSave: SaveWithPerf));
        Reg("c-replays", "Performance", "Cache Sizes & Buffers", "Max cached voice replays", "memory cache replay audio count", true, () => NumberInt("Max cached voice replays", () => config.MaxCachedReplayAudio, v => config.MaxCachedReplayAudio = v, 0, 100, Defaults.MaxCachedReplayAudio, deferSave: SaveWithPerf));
        Reg("c-clips", "Performance", "Cache Sizes & Buffers", "Cached clips count", "memory cache animation clips", true, () => NumberInt("Cached animated clips", () => config.MaxCachedClips, v => config.MaxCachedClips = v, 0, 40, Defaults.MaxCachedClips, "How many recent lines keep frames/clips ready for retroactive mining (0 uses live buffer only).", SaveWithPerf));
        Reg("c-enc", "Performance", "Cache Sizes & Buffers", "Parallel FFmpeg encodes", "cpu threads concurrent ffmpeg", true, () => NumberInt("Parallel FFmpeg encodes", () => config.MaxConcurrentEncodes, v => config.MaxConcurrentEncodes = v, 1, 4, Defaults.MaxConcurrentEncodes, "Maximum FFmpeg processes allowed to encode clips simultaneously.", ApplyPerformanceChange));
        Reg("c-vbuf", "Performance", "Cache Sizes & Buffers", "Voice ring buffer (s)", "audio memory buffer history seconds", true, () => NumberInt("Voice ring buffer (s)", () => config.VoiceBufferSeconds, v => config.VoiceBufferSeconds = v, 30, 300, Defaults.VoiceBufferSeconds, "How many seconds of game audio are kept in memory.", ApplyPerformanceChange));
        Reg("gif-w", "Performance", "Cache Sizes & Buffers", "Animation width", "gif avif resolution px", true, () => NumberInt("Animation width", () => config.GifWidth, v => config.GifWidth = v, 320, 1280, Defaults.GifWidth, deferSave: ApplyPerformanceChange));
        Reg("gif-fps", "Performance", "Cache Sizes & Buffers", "Animation FPS", "frames per second gif avif", true, () => NumberInt("Animation FPS", () => config.GifFps, v => config.GifFps = v, 4, 24, Defaults.GifFps, deferSave: ApplyPerformanceChange));
        Reg("gif-s", "Performance", "Cache Sizes & Buffers", "Animation length (s)", "duration seconds clip", true, () => NumberInt("Animation length (s)", () => config.GifSeconds, v => config.GifSeconds = v, 1, 8, Defaults.GifSeconds, deferSave: ApplyPerformanceChange));
        Reg(null, "Performance", "Cache Sizes & Buffers", "Max line animation (s)", "whole line full duration max cap seconds clip", true, () => S("gif-max-s"));
        Reg("hist-sz", "Performance", "Cache Sizes & Buffers", "Line history size", "backlog line limit count", true, () => NumberInt("History size", () => config.HistorySize, v => { config.HistorySize = v; Changed(true); }, 10, 500, Defaults.HistorySize));

        Reg(null, KeybindsTabName, "Overview", "Visual keybinds diagram", "keybind keybinds hotkey controller svg diagram remap layout buttons", false, () => { if (ImGui.SmallButton("Open Keybinds tab")) { pendingSelectTab = KeybindsTabName; searchQuery = string.Empty; } });

        Reg(null, KeybindsTabName, "Controller Mode", "Controller reading mode", "controller gamepad pad xbox playstation dualsense", false, () => Toggle("Enable controller reading mode", config.ControllerEnabled, v => config.ControllerEnabled = v));
        Reg("ctrl-hold", KeybindsTabName, "Controller Mode", "Controller trigger", "controller select start l3 r3 hold press toggle", false, () => ButtonCombo("Controller trigger", HoldChoices, () => config.ControllerHoldButton, v => config.ControllerHoldButton = v, "Off (macro only)", 240f, "Button or combo that enters and exits controller mode. FFXIV still sees that press when entering, so pick a button whose game action you don't mind, or use the macro or a keybind."));
        Ctrl("ctrl-trig", () => Combo("Trigger style", (int)config.ControllerTriggerMode, ["Hold to toggle", "Press to toggle"], i => { config.ControllerTriggerMode = (ControllerTriggerMode)i; config.Save(); }, 220f, 110f, "Hold avoids conflicting with normal game actions; Press toggles immediately (useful for unused or extra controller buttons). Using the same trigger again exits controller mode."));
        Ctrl("ctrl-hold-s", () => NumberFloat("Hold for (s)", () => config.ControllerHoldSeconds, v => config.ControllerHoldSeconds = v, 0.2f, 1.5f, Defaults.ControllerHoldSeconds, "%.1f", "s", deferSave: config.Save));
        Reg("ctrl-tkey", KeybindsTabName, "Keyboard & Mouse", "Toggle keybind", "controller keyboard hotkey f13 paddle", true, () => DrawKeybindControl(KeybindRecordTarget.ControllerToggle, "Toggle keybind", "ctrl-toggle-key", config.ControllerToggleKey, config.ControllerToggleKeyCtrl, config.ControllerToggleKeyShift, config.ControllerToggleKeyAlt, "Optional single-press keyboard or extra-button keybind to toggle controller mode on/off. Great for controller back paddles or Steam Deck grip buttons mapped to a key like F13–F24 or Mouse 4/5."));
        Reg("ctrl-qrep", KeybindsTabName, "Voice Repeat", "Cutscene repeat button", "controller replay repeat voice cutscene gamepad r3 l3", false, () => ButtonCombo("Cutscene repeat button", QuickReplayChoices, () => config.ControllerQuickReplayButton, v => config.ControllerQuickReplayButton = v, "Off", 240f, "Controller button or combo that repeats the latest cached voice line directly during cutscenes without entering controller mode. R3 / L3 are unused in FFXIV cutscenes."));
        Reg("ctrl-qrep-t", KeybindsTabName, "Voice Repeat", "Repeat trigger style", "controller hold press repeat voice", false, () => Combo("Repeat trigger style", (int)config.ControllerQuickReplayTriggerMode, ["Hold to repeat", "Press to repeat"], i => { config.ControllerQuickReplayTriggerMode = (ControllerTriggerMode)i; config.Save(); }, 220f, 110f, "Press repeats immediately on tap (best for R3/L3 in cutscenes or combos). Hold avoids conflicting with single-press game actions."));
        Reg("ctrl-rkey", KeybindsTabName, "Keyboard & Mouse", "Repeat line keybind", "controller keyboard hotkey repeat replay voice", true, () => DrawKeybindControl(KeybindRecordTarget.ReplayVoice, "Repeat line keybind", "replay-voice-key", config.ReplayVoiceKey, config.ReplayVoiceKeyCtrl, config.ReplayVoiceKeyShift, config.ReplayVoiceKeyAlt, "Optional single-press keyboard, mouse, or controller back-paddle keybind (e.g. F13–F24, Mouse 4/5, Alt+R) to repeat the current or selected line's cached voice without opening controller mode."));
        Ctrl("ctrl-rep-b", () => ButtonCombo("Backlog / controller mode button", BindChoices, () => config.ControllerReplayVoiceButton, v => config.ControllerReplayVoiceButton = v, width: 200f, help: "Controller button that repeats the selected line's cached voice while in controller mode or the dialogue backlog."));
        Reg("ctrl-blur-b", KeybindsTabName, "Voiced Blur", "Blur toggle button", "blur voiced toggle reveal peek cutscene gamepad controller l3 r3", false, () => ButtonCombo("Blur toggle button", QuickReplayChoices, () => config.ControllerBlurToggleButton, v => config.ControllerBlurToggleButton = v, "Off", 240f, "Controller button or combo to toggle voiced dialogue blur without entering controller reading mode. Works even when controller reading mode is disabled."));
        Reg("ctrl-blur-t", KeybindsTabName, "Voiced Blur", "Blur trigger style", "hold press blur toggle controller", false, () => Combo("Blur trigger style", (int)config.ControllerBlurToggleTriggerMode, ["Hold to toggle", "Press to toggle"], i => { config.ControllerBlurToggleTriggerMode = (ControllerTriggerMode)i; config.Save(); }, 220f, 110f, "Press toggles immediately on tap; Hold avoids conflicting with single-press game actions."));
        Reg("ctrl-blur-a", KeybindsTabName, "Voiced Blur", "Blur button action", "blur toggle reveal current line peek controller", false, () => Combo("Blur button action", (int)config.ControllerBlurToggleAction, ["Toggle blur on / off", "Reveal current line (re-blurs next line)"], i => { config.ControllerBlurToggleAction = (VoicedBlurToggleAction)i; config.Save(); }, 260f, 120f, "Toggle blur on/off flips voiced dialogue blur globally (same as /hachidori blur). Reveal current line peeks at the current line and automatically blurs the next voiced line."));
        Reg("ctrl-bkey", KeybindsTabName, "Keyboard & Mouse", "Toggle blur keybind", "controller keyboard hotkey blur voiced paddle", true, () => DrawKeybindControl(KeybindRecordTarget.ToggleBlur, "Toggle blur keybind", "toggle-blur-key", config.ToggleBlurKey, config.ToggleBlurKeyCtrl, config.ToggleBlurKeyShift, config.ToggleBlurKeyAlt, "Optional single-press keyboard, mouse, or controller back-paddle keybind (e.g. F13–F24, Mouse 4/5, Alt+B) to toggle voiced dialogue blur without opening controller mode."));
        Reg(null, KeybindsTabName, "Controller Behavior", "Auto-scan under cursor", "controller auto scan manual button lookup", true, () => Checkbox("Auto-scan under cursor", () => config.ControllerAutoScan, v => config.ControllerAutoScan = v));
        Reg("ctrl-hints", KeybindsTabName, "Controller Behavior", "Hints position", "controller hints bar position bottom top corner dialogue overlap", true, () => Combo("Hints position", (int)config.ControllerHintsPosition, HintsPositionChoices, i => { config.ControllerHintsPosition = (ControllerHintsPosition)i; config.Save(); }, 250f, 120f, "Auto places the controller hints panel clear of FFXIV dialogue boxes, dictionary popups, and Dalamud's Gamepad Mode banner (typically in a corner while reading dialogue)."));
        Reg(null, KeybindsTabName, "Controller Behavior", "Compact button hints", "controller hints bar compact minimal", true, () => Checkbox("Compact button hints", () => config.ControllerCompactHints, v => config.ControllerCompactHints = v));
        Reg(null, KeybindsTabName, "Controller Behavior", "PlayStation labels", "controller cross circle square triangle xbox", false, () => Checkbox("PlayStation labels", () => config.ControllerPlayStationLabels, v => config.ControllerPlayStationLabels = v));
        Reg(null, KeybindsTabName, "Controller Behavior", "DualSense touchpad", "controller touchpad virtual cursor ps5 ps4", true, () => Checkbox("DualSense/DS4 touchpad", () => config.ControllerUseTouchpad, v => config.ControllerUseTouchpad = v));
        Reg(null, KeybindsTabName, "Controller Behavior", "Hide screen tint while active", "controller tint dim darken overlay backdrop screen", true, () => Checkbox("Hide screen tint while active", () => config.ControllerHideScreenTint, v => config.ControllerHideScreenTint = v));
        Reg(null, KeybindsTabName, "Controller Behavior", "Auto-open backlog in cutscenes", "backlog history cutscene animation previous line auto open controller", true, () => Checkbox("Auto-open backlog in cutscenes", () => config.ControllerAutoOpenBacklog, v => config.ControllerAutoOpenBacklog = v));
        Ctrl("ctrl-scan-b", () => { ButtonCombo("Look up button", BindChoices, () => config.ControllerScanButton, v => config.ControllerScanButton = v, width: 200f, help: "Button to open the popup for the word under the cursor when auto-scan is off. Can share a button with Mine (opens the popup first, then mines once open)."); if (!config.ControllerAutoScan && config.ControllerScanButton == GamepadButtons.None) ImGui.TextColored(ConfigStyle.Emphasis, "Pick a button so you can open popups."); });
        Ctrl("ctrl-speed", () => NumberFloat("Left stick cursor speed", () => config.ControllerCursorSpeed, v => config.ControllerCursorSpeed = v, 300f, 2000f, Defaults.ControllerCursorSpeed, "%.0f", "px/s", deferSave: config.Save));

        Reg(null, ReaderTab, "Voiced Dialogue & Listening", "Show indicator when voice line finishes", "voice finished ended done indicator dot check auto advance listening", false, () => Checkbox("Show indicator when voice line finishes", () => config.ShowVoiceFinishedIndicator, v => config.ShowVoiceFinishedIndicator = v));
        Reg(null, ReaderTab, "Voiced Dialogue & Listening", "Blur dialogue box when voiced", "blur voiced listening practice hide subtitle talk", false, () => Checkbox("Blur dialogue box when voiced", () => config.BlurVoicedDialogue, v => config.BlurVoicedDialogue = v));
        Reg("blur-nonspk", ReaderTab, "Voiced Dialogue Blur", "Exclude dragons & non-spoken creatures", "dragon dragonspeak creature monster exception blur voiced", true, () => { Checkbox("Exclude dragons & non-spoken creatures", () => config.VoicedBlurExceptNonSpoken, v => config.VoicedBlurExceptNonSpoken = v); HelpMarker("Automatically skips blur when the voice track is identical across game languages (such as Dragonspeak and creature vocalizations that don't speak actual words)."); });
        Reg(null, ReaderTab, "Voiced Dialogue Blur", "Reveal blur on mouse hover", "blur hover reveal peek voiced", false, () => Checkbox("Reveal on mouse hover", () => config.VoicedBlurRevealOnHover, v => config.VoicedBlurRevealOnHover = v));
        Reg(null, ReaderTab, "Voiced Dialogue Blur", "Reveal blur when voice finishes", "blur reveal after voice finishes listening", false, () => Checkbox("Reveal when voice finishes", () => config.VoicedBlurRevealAfterVoice, v => config.VoicedBlurRevealAfterVoice = v));
        Reg(null, ReaderTab, "Voiced Dialogue Blur", "Blur battle talk", "blur voiced battle talk boss", true, () => Checkbox("Include battle talk", () => config.VoicedBlurIncludeBattleTalk, v => config.VoicedBlurIncludeBattleTalk = v));
        Reg("blur-str", ReaderTab, "Voiced Dialogue Blur", "Blur strength", "blur radius strength frost voiced", true, () => NumberFloat("Blur strength", () => config.VoicedBlurStrength, v => config.VoicedBlurStrength = v, 6f, 32f, Defaults.VoicedBlurStrength, "%.0f", "px", "Radius of the frosted blur over voiced dialogue text.", config.Save));
        Reg("blur-alpha", ReaderTab, "Voiced Dialogue Blur", "Frost tint opacity", "blur opacity scrim frost voiced", true, () => NumberFloat("Box blend opacity", () => config.VoicedBlurOpacity, v => config.VoicedBlurOpacity = v, 0f, 0.95f, Defaults.VoicedBlurOpacity, "%.2f", help: "How strongly to blend the textbox's own background color over the blur to soften dark text outlines.", deferSave: config.Save));
        Reg("blur-excl", ReaderTab, "Voiced Dialogue Blur", "Extra excluded speakers", "blur excluded speaker dragon creature custom", true, () => TextInput("Extra excluded speakers", () => config.VoicedBlurExcludedSpeakers, v => config.VoicedBlurExcludedSpeakers = v, 512, 240f, 120f, "comma-separated names (optional)", help: "Optional speaker names that will never be blurred (comma or newline separated). Dragonspeak and non-spoken creature voices are already excluded automatically.", trim: false));
        Reg(null, ReaderTab, "Reader Overlay", "Enable reader overlay", "texthooker window dialogue", false, () => Checkbox("Enable reader overlay", () => config.ReaderEnabled, v => config.ReaderEnabled = v));
        Reg("rdr-anchor", ReaderTab, "Reader Overlay", "Reader position", "anchor above below free", false, () => Combo("Position", (int)config.ReaderAnchor, ReaderAnchorChoices, i => { config.ReaderAnchor = (ReaderAnchor)i; Changed(true); }, 240f, 120f));
        Reg("rdr-font", ReaderTab, "Reader Overlay", "Reader font size", "text scale px", false, () => NumberFloat("Reader font size", () => config.ReaderFontSize, v => config.ReaderFontSize = v, 14, 48, Defaults.ReaderFontSize, "%.0f", "px", deferSave: () => Changed(true)));
        Ctrl("rdr-alpha", () => NumberFloat("Reader opacity", () => config.ReaderBackgroundAlpha, v => { config.ReaderBackgroundAlpha = v; Changed(true); }, 0f, 1f, Defaults.ReaderBackgroundAlpha, "%.2f"));
        Reg(null, ReaderTab, "Captured Text", "Katakana character name", "player name furigana katakana", false, () => Checkbox("Read character name as katakana", () => config.KatakanaPlayerName, v => config.KatakanaPlayerName = v));
        Ctrl("pname-kana", () => { var k = config.PlayerNameKatakana; ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Katakana name", 220f, 110f)); if (ImGui.InputTextWithHint("Katakana name", PlayerName.Suggested(), ref k, 64)) { config.PlayerNameKatakana = k.Trim(); Changed(true); } });

        Reg("relay-host", SetupTab, "Dictionaries & Connection", "Relay host", "connection ip address localhost 127.0.0.1", true, () => TextInput("Relay host", () => config.RelayHost, v => config.RelayHost = v, 128, 200f, 110f, onCommit: () => { service.Link.Reconnect(); Changed(true); }));
        Reg("relay-port", SetupTab, "Dictionaries & Connection", "Relay port", "connection 8771 websocket relay", true, () => PortInput("Relay port", () => config.RelayPort, v => { config.RelayPort = v; service.Link.Reconnect(); Changed(true); }, Defaults.RelayPort));
        Reg("api-port", SetupTab, "Dictionaries & Connection", "Audio API port", "connection 19633 audio pronunciation port", true, () => PortInput("Yomitan API port (audio)", () => config.ApiPort, v => { config.ApiPort = v; Changed(true); }, Defaults.ApiPort));
        Reg("doc-title", SetupTab, "General & Diagnostics", "{document-title}", "connection anki document title ffxiv", true, () => { var t = config.DocumentTitle; ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("{document-title}", 240f, 120f)); if (ImGui.InputText("{document-title}", ref t, 256)) { config.DocumentTitle = t; Changed(true); } });
    }

    private void DrawPopupRendererControl()
    {
        if (!PlatformInfo.Current.SupportsWebView2Overlay)
        {
            Combo("Popup renderer", config.FollowHachidoriTheme ? 0 : 1, ["Built-in (Themed)", "Built-in (Minimal)"], idx =>
            {
                (config.UseWebViewPopup, config.FollowHachidoriTheme) = (false, idx == 0);
                config.PerformancePreset = PerformancePresets.Detect(config); config.Save(); webView?.NotifySettingsChanged();
            }, 240f, 120f, $"Built-in Dalamud ImGui renderer (WebView2 is Windows-only and disabled on {PlatformInfo.Current.DisplayName}).");
            return;
        }
        Combo("Popup renderer", config.UseWebViewPopup && config.FollowHachidoriTheme ? 0 : config.FollowHachidoriTheme ? 1 : 2, ["Hachidori Web (WebView2)", "Built-in (Themed)", "Built-in (Minimal)"], idx =>
        {
            (config.UseWebViewPopup, config.FollowHachidoriTheme) = (idx == 0, idx != 2);
            config.PerformancePreset = PerformancePresets.Detect(config); config.Save(); webView?.NotifySettingsChanged();
        }, 240f, 120f, "WebView2 matches Hachidori's Chrome themes exactly (~300 MB in its own process). Built-in renders via Dalamud ImGui with zero extra processes.");
    }

    private void DrawVisualCaptureControl()
    {
        var cur = !config.CaptureScreenshot && !config.CaptureGif ? 0 : !config.CaptureGif ? 1 : config.AnimationFormat switch { AnimationFormat.Avif => 2, AnimationFormat.Webp => 3, _ => 4 };
        Combo("Visual capture", cur, VisualCaptureChoices, idx =>
        {
            (config.CaptureScreenshot, config.CaptureGif) = (idx >= 1, idx >= 2);
            if (idx >= 2) config.AnimationFormat = idx == 2 ? AnimationFormat.Avif : idx == 3 ? AnimationFormat.Webp : AnimationFormat.Gif;
            SaveWithPerf();
        }, 260f, 120f, "Clean game screenshot or short clip with plugin UI hidden.");
    }

    private void DrawSentenceAudioControl()
    {
        var cur = (config.RecordVoiceLines, config.TtsMode) switch { (false, TtsMode.Off) => 0, (true, TtsMode.Off) => 1, (true, TtsMode.Voicevox) => 2, (true, TtsMode.Custom) => 3, (false, TtsMode.Voicevox) => 4, _ => 5 };
        Combo("Sentence audio", cur, SentenceAudioChoices, idx =>
        {
            (config.RecordVoiceLines, config.TtsMode) = idx switch { 0 => (false, TtsMode.Off), 1 => (true, TtsMode.Off), 2 => (true, TtsMode.Voicevox), 3 => (true, TtsMode.Custom), 4 => (false, TtsMode.Voicevox), _ => (false, TtsMode.Custom) };
            if (config.TtsMode == TtsMode.Voicevox && !config.TtsUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) config.TtsUrl = "http://127.0.0.1:50021";
            SaveWithPerf();
        }, 260f, 120f, "Adds the voice of voiced FFXIV lines, with optional TTS for lines without a voice.");
    }

    private void DrawFreezeHotkeyControl()
    {
        Combo("Freeze frame (tooltips)", Array.IndexOf(FreezeHotkeys, config.FreezeFrameHotkey), FreezeHotkeyLabels, idx => { config.FreezeFrameHotkey = FreezeHotkeys[idx]; config.Save(); }, 220f, 110f, "Freezes the screen so you can move onto item and action tooltips to look words up. Also /hachidori freeze.");
        if (triggerFreezeFrame is not null) { UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Freeze now")); if (ImGui.SmallButton("Freeze now")) triggerFreezeFrame(); }
    }

    private void DrawThemeOverrideControl()
    {
        List<string> choices = [string.Empty], labels = ["Same as Hachidori"];
        if (webView?.Bundles.Themes is { Count: > 0 } bt)
        {
            foreach (var t in bt) if (!string.Equals(t.Slug, "default", StringComparison.OrdinalIgnoreCase)) { choices.Add(t.Slug); labels.Add(string.IsNullOrWhiteSpace(t.Name) ? $"{t.Slug} (theme)" : $"{t.Name} ({t.Slug})"); }
            foreach (var p in webView.Bundles.DefaultPalettes is { Count: > 0 } bp ? bp : themes.Palettes) if (!choices.Contains(p, StringComparer.OrdinalIgnoreCase)) { choices.Add(p); labels.Add($"{p} (Default palette)"); }
        }
        else
        {
            foreach (var r in PopupThemeProvider.Renderers.Where(static r => r != "default")) { choices.Add(r); labels.Add($"{r} (theme)"); }
            foreach (var p in themes.Palettes) { choices.Add(p); labels.Add($"{p} (Default palette)"); }
        }
        if (!string.IsNullOrWhiteSpace(config.HachidoriThemeOverride) && !choices.Contains(config.HachidoriThemeOverride, StringComparer.Ordinal)) { choices.Add(config.HachidoriThemeOverride); labels.Add($"{config.HachidoriThemeOverride} (custom)"); }
        Combo("Theme", choices.IndexOf(config.HachidoriThemeOverride), labels.ToArray(), i => { config.HachidoriThemeOverride = choices[i]; config.Save(); webView?.NotifySettingsChanged(); }, 240f, 120f);
    }

    private void DrawVariantOverrideControl()
    {
        var slug = string.IsNullOrWhiteSpace(config.HachidoriThemeOverride) ? service.OptionString("popupTheme", "default") : config.HachidoriThemeOverride;
        var matched = webView?.Bundles.Themes.FirstOrDefault(t => string.Equals(t.Slug, slug, StringComparison.OrdinalIgnoreCase));
        List<string> variants = [string.Empty], labels = ["Same as Hachidori"];
        if (matched is { Variants.Count: > 0 })
        {
            variants.Add("auto"); labels.Add("Automatic");
            foreach (var (id, name) in matched.Variants) if (!string.Equals(id, "auto", StringComparison.OrdinalIgnoreCase)) { variants.Add(id); labels.Add(string.IsNullOrWhiteSpace(name) ? id : name); }
        }
        else foreach (var v in PopupThemeProvider.Variants) { variants.Add(v); labels.Add(v == "auto" ? "Automatic (Grey in game)" : v); }
        if (!string.IsNullOrWhiteSpace(config.HachidoriVariantOverride) && !variants.Contains(config.HachidoriVariantOverride, StringComparer.Ordinal)) { variants.Add(config.HachidoriVariantOverride); labels.Add(config.HachidoriVariantOverride); }
        Combo("Colours", variants.IndexOf(config.HachidoriVariantOverride), labels.ToArray(), i => { config.HachidoriVariantOverride = variants[i]; config.Save(); webView?.NotifySettingsChanged(); }, 240f, 120f, "Colour schemes offered by the theme, such as Crystal's Grey, Beige and Retro blue.");
    }

    private void DrawExtraCssControl()
    {
        ImGui.TextUnformatted("Extra CSS for the game popup");
        HelpMarker("Applied after Hachidori's CSS. Full CSS is supported when rendering with Hachidori Web (WebView2).");
        var extra = config.ExtraPopupCss;
        if (ImGui.InputTextMultiline("##extra-css", ref extra, 16384, new Vector2(-1, 120 * ImGuiHelpers.GlobalScale))) config.ExtraPopupCss = extra;
        if (ImGui.IsItemDeactivatedAfterEdit()) { config.Save(); webView?.NotifySettingsChanged(); }
    }

    private void DrawInGameMixStatus(bool forTts = false)
    {
        var (musicVol, voiceVol, muted) = media.Bgm.InGameMixLevels;
        var equiv = forTts ? OstBalance.Level(TtsOstBalance.MatchInGame, 0f, musicVol, voiceVol, muted) : AudioClips.ComputeInGameOstLevel(musicVol, voiceVol, muted);
        var voicePct = (int)MathF.Round(voiceVol * 100f);
        if (forTts)
        {
            if (muted || equiv <= 0.001f) ImGui.TextColored(ConfigStyle.Emphasis, $"OST level follows in-game sliders (Voice {voicePct}% · BGM muted → skipped)");
            else ImGui.TextDisabled($"OST level follows in-game sliders (Voice {voicePct}% · BGM {(int)MathF.Round(musicVol * 100f)}% → {OstBalance.DecibelsBelowVoice(equiv)} dB below voice)");
            return;
        }
        var snap = media.Bgm.CurrentAt(Stopwatch.GetTimestamp());
        ImGui.TextDisabled($"In-game sliders: Voice {voicePct}% · BGM {(muted ? "muted" : $"{(int)MathF.Round(musicVol * 100f)}% (equiv. OST {equiv:0.00})")}{(snap is not null ? $" · {snap.DisplayName}" : "")}");
    }

    private void DrawCurrentOstStatus()
    {
        var snap = media.Bgm.CurrentAt(Stopwatch.GetTimestamp());
        if (snap is null) { ImGui.TextDisabled("Current OST: none / silent"); return; }
        var mmss = $"{(int)(snap.ElapsedSeconds / 60)}:{(int)(snap.ElapsedSeconds % 60):00}";
        if (snap.Muted && config.TtsOstRespectMute) ImGui.TextColored(ConfigStyle.Emphasis, $"Current OST: {snap.DisplayName} ({mmss}, BGM muted in game — skipped)");
        else ImGui.TextDisabled($"Current OST: {snap.DisplayName} ({mmss} · {(snap.FromEngineClock ? "engine" : "tracked")} timing)");
    }

    private void ButtonCombo(string label, GamepadButtons[] choices, Func<GamepadButtons> get, Action<GamepadButtons> set, string? noneLabel = null, float width = 240f, string? help = null)
    {
        var ps = config.ControllerPlayStationLabels;
        var current = get();
        var effectiveChoices = choices.Contains(current) ? choices : [.. choices, current];
        var labels = effectiveChoices.Select(b => noneLabel is not null ? FormatGamepadComboChoice(b, ps, noneLabel) : GamepadNavigator.ButtonLabel(b, ps)).ToArray();
        Combo(label, Array.IndexOf(effectiveChoices, current), labels, i => { set(effectiveChoices[i]); config.Save(); }, width, 100f, help);
    }

    private static string FormatGamepadComboChoice(GamepadButtons b, bool ps, string noneLabel) =>
        b == GamepadButtons.None ? noneLabel
        : string.Join(" + ", Enum.GetValues<GamepadButtons>().Where(v => v != GamepadButtons.None && b.HasFlag(v)).Select(v => v switch
        {
            GamepadButtons.Select => ps ? "Select / Touchpad" : "Back / View",
            GamepadButtons.Start => ps ? "Options" : "Start / Menu",
            GamepadButtons.South => ps ? "Cross" : "A",
            GamepadButtons.East => ps ? "Circle" : "B",
            GamepadButtons.West => ps ? "Square" : "X",
            GamepadButtons.North => ps ? "Triangle" : "Y",
            GamepadButtons.L1 => ps ? "L1" : "LB", GamepadButtons.R1 => ps ? "R1" : "RB",
            GamepadButtons.L2 => ps ? "L2" : "LT", GamepadButtons.R2 => ps ? "R2" : "RT",
            GamepadButtons.L3 => ps ? "L3" : "LS click", GamepadButtons.R3 => ps ? "R3" : "RS click",
            GamepadButtons.DpadDown => "D-pad down", GamepadButtons.DpadUp => "D-pad up",
            GamepadButtons.DpadLeft => "D-pad left", GamepadButtons.DpadRight => "D-pad right",
            _ => v.ToString(),
        }));

    private void SetKeybind(KeybindRecordTarget target, int vk, bool ctrl, bool shift, bool alt)
    {
        switch (target)
        {
            case KeybindRecordTarget.ControllerToggle: (config.ControllerToggleKey, config.ControllerToggleKeyCtrl, config.ControllerToggleKeyShift, config.ControllerToggleKeyAlt) = (vk, ctrl, shift, alt); if (vk > 0) gamepad?.NotifyToggleKeyBound(); break;
            case KeybindRecordTarget.ReplayVoice: (config.ReplayVoiceKey, config.ReplayVoiceKeyCtrl, config.ReplayVoiceKeyShift, config.ReplayVoiceKeyAlt) = (vk, ctrl, shift, alt); if (vk > 0) gamepad?.NotifyReplayKeyBound(); break;
            case KeybindRecordTarget.ToggleBlur: (config.ToggleBlurKey, config.ToggleBlurKeyCtrl, config.ToggleBlurKeyShift, config.ToggleBlurKeyAlt) = (vk, ctrl, shift, alt); if (vk > 0) gamepad?.NotifyBlurToggleKeyBound(); break;
            case KeybindRecordTarget.MarkKnown: (config.MarkKnownKey, config.MarkKnownKeyCtrl, config.MarkKnownKeyShift, config.MarkKnownKeyAlt) = (vk, ctrl, shift, alt); if (vk > 0) gamepad?.NotifyMarkKnownKeyBound(); break;
            case KeybindRecordTarget.IgnoreWord: (config.IgnoreWordKey, config.IgnoreWordKeyCtrl, config.IgnoreWordKeyShift, config.IgnoreWordKeyAlt) = (vk, ctrl, shift, alt); if (vk > 0) gamepad?.NotifyIgnoreWordKeyBound(); break;
        }
        config.Save();
    }

    private void DrawKeybindControl(KeybindRecordTarget target, string caption, string idSuffix, int vk, bool ctrl, bool shift, bool alt, string help)
    {
        var recording = recordingKeyTarget == target;
        if (recording) { keyRecorderDrawnThisFrame = true; PollKeyRecorder(); }
        var scale = ImGuiHelpers.GlobalScale;
        var label = recording ? "Press any key… (Esc cancels)" : vk > 0 ? KeybindFormat.Format(vk, ctrl, shift, alt) : "None (click to bind)";
        ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(caption);
        var btnW = MathF.Min(MathF.Max(UiLayout.ButtonWidth(label, 12f * scale), 180f * UiLayout.TextScale), MathF.Max(120f * scale, UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X));
        UiLayout.FlowSameLine(btnW, 8 * scale);
        using (recording ? ImRaii.PushColor(ImGuiCol.Button, ConfigStyle.Secondary with { W = 0.50f }) : null)
        {
            if (ImGui.Button($"{label}##{idSuffix}", new Vector2(btnW, 0)))
            {
                recordingKeyTarget = recording ? KeybindRecordTarget.None : target;
                if (gamepad is not null) gamepad.SuppressToggleKey = recordingKeyTarget != KeybindRecordTarget.None;
                if (recordingKeyTarget != KeybindRecordTarget.None) for (var k = 0x04; k < 0xFF; k++) recorderPrevKeys[k] = GamepadNavigator.IsOsKeyDown(k);
            }
        }
        if (vk > 0 && !recording) { UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Clear"), 6 * scale); if (ImGui.SmallButton($"Clear##{idSuffix}-clear")) SetKeybind(target, 0, false, false, false); }
        HelpMarker(help);
    }

    private void PollKeyRecorder()
    {
        var target = recordingKeyTarget;
        if (target == KeybindRecordTarget.None) return;
        for (var vk = 0x04; vk < 0xFF; vk++)
        {
            var down = GamepadNavigator.IsOsKeyDown(vk);
            var newlyPressed = down && !recorderPrevKeys[vk];
            recorderPrevKeys[vk] = down;
            if (!newlyPressed || vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5) continue;
            recordingKeyTarget = KeybindRecordTarget.None;
            if (gamepad is not null) gamepad.SuppressToggleKey = false;
            if (vk != 0x1B) SetKeybind(target, vk, GamepadNavigator.IsOsKeyDown(0x11), GamepadNavigator.IsOsKeyDown(0x10), GamepadNavigator.IsOsKeyDown(0x12));
            return;
        }
    }
}
