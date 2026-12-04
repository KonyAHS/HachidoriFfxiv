using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Game.Text;

namespace HachidoriFfxiv;

public enum ScanModifier
{
    None,
    Shift,
    Ctrl,
    Alt,
}

public enum ReaderAnchor
{
    Free,
    AboveTalk,
    BelowTalk,
}

public enum FreezeHotkey
{
    CtrlShiftF,
    AltF,
    CtrlSpace,
    Pause,
    F9,
    ShiftMiddleClick,
    None,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    // Connection to Hachidori (through the Hachidori Relay add-on running inside Anki).
    public string RelayHost { get; set; } = "127.0.0.1";
    public int RelayPort { get; set; } = 8771;
    public int ApiPort { get; set; } = 19633;

    // Offline mode: a local copy of Hachidori's dictionaries and settings, used
    // only while Hachidori is not linked. Off until set up in the settings.
    public bool OfflineMode { get; set; } = false;

    // Scanning
    public ScanModifier ScanModifier { get; set; } = ScanModifier.None;
    public int ScanLength { get; set; } = 16;
    public int MaxResults { get; set; } = 16;
    public bool ScanOnlyJapanese { get; set; } = true;
    public int MaxPopupDepth { get; set; } = 4;
    public float HideDelaySeconds { get; set; } = 0.25f;
    public bool AutoHideRootPopup { get; set; } = true;
    public bool UsePersonalDictionary { get; set; } = true;
    public bool NativeTextHover { get; set; } = true;
    public bool NativeChatHover { get; set; } = true;
    public bool NativeSpeechBubbleHover { get; set; } = true;
    public bool NativeOtherTextHover { get; set; } = false;
    public bool NativeHoverDebug { get; set; } = false;
    public bool TokenizedHover { get; set; } = true;
    public FreezeHotkey FreezeFrameHotkey { get; set; } = FreezeHotkey.CtrlShiftF;

    // Popup appearance
    public float PopupWidth { get; set; } = 480f;
    public float PopupMaxHeight { get; set; } = 460f;
    public float PopupFontSize { get; set; } = 18f;
    public float PopupBackgroundAlpha { get; set; } = 0.97f;
    public bool ShowFrequencies { get; set; } = true;
    public bool ShowPitchAccent { get; set; } = true;
    public bool ShowInflections { get; set; } = true;
    public bool ShowDefinitionTags { get; set; } = true;
    public bool ShowDictionaryNames { get; set; } = true;
    public bool ShowAttribution { get; set; } = false;
    public bool ShowLookupCounts { get; set; } = true;
    public bool HonourDefinitionBlur { get; set; } = true;
    // Hachidori popup themes: the popup follows the theme, colours and custom CSS chosen in Hachidori.
    public bool FollowHachidoriTheme { get; set; } = true;
    public bool UseWebViewPopup { get; set; } = true;
    public bool AutoSyncWebViewBundle { get; set; } = true;
    public string WebViewBundlePath { get; set; } = string.Empty;
    public bool FollowHachidoriOpacity { get; set; } = true;
    public bool ApplyHachidoriCustomCss { get; set; } = true;
    public string HachidoriThemeOverride { get; set; } = string.Empty;
    public string HachidoriVariantOverride { get; set; } = string.Empty;
    public string ExtraPopupCss { get; set; } = string.Empty;

    public bool AutoPlayAudio { get; set; } = false;
    public float AudioVolume { get; set; } = 0.8f;

    // Reader overlay
    public bool ReaderEnabled { get; set; } = false;
    public bool ReaderAutoShowWithDialogue { get; set; } = true;
    public ReaderAnchor ReaderAnchor { get; set; } = ReaderAnchor.AboveTalk;
    public float ReaderFontSize { get; set; } = 26f;
    public float ReaderBackgroundAlpha { get; set; } = 0.75f;
    public bool ReaderShowHistory { get; set; } = false;
    public int HistorySize { get; set; } = 100;
    public bool ReaderLocked { get; set; } = false;
    public bool ReaderHideUntilHovered { get; set; } = true;

    // Voiced dialogue blur (optional listening practice: conceals dialogue text while voiced)
    public bool BlurVoicedDialogue { get; set; } = false;
    public bool ShowVoiceFinishedIndicator { get; set; } = true;
    public bool VoicedBlurExceptNonSpoken { get; set; } = true;
    public bool VoicedBlurRevealOnHover { get; set; } = true;
    public bool VoicedBlurRevealAfterVoice { get; set; } = false;
    public bool VoicedBlurIncludeBattleTalk { get; set; } = true;
    public float VoicedBlurStrength { get; set; } = 18f;
    public float VoicedBlurOpacity { get; set; } = 0.40f;
    public bool VoicedBlurShowHint { get; set; } = false;
    public string VoicedBlurExcludedSpeakers { get; set; } = string.Empty;

    // Text capture
    public bool KatakanaPlayerName { get; set; } = true;
    public string PlayerNameKatakana { get; set; } = string.Empty;
    public bool CaptureTalk { get; set; } = true;
    public bool CaptureBattleTalk { get; set; } = true;
    public bool CaptureChat { get; set; } = true;
    public HashSet<XivChatType> ChatChannels { get; set; } = new()
    {
        XivChatType.NPCDialogue,
        XivChatType.NPCDialogueAnnouncements,
        XivChatType.Say,
        XivChatType.Shout,
        XivChatType.Yell,
        XivChatType.Party,
        XivChatType.FreeCompany,
        XivChatType.TellIncoming,
    };

    // Text feed for GameSentenceMiner (off unless the user enables it)
    public bool PublishEnabled { get; set; } = false;
    public int PublishPort { get; set; } = 6677;
    public bool PublishTalk { get; set; } = true;
    public bool PublishBattleTalk { get; set; } = true;
    public bool PublishPopups { get; set; } = true;
    public bool PublishChat { get; set; } = false;
    public bool PublishSpeaker { get; set; } = false;

    // Controller reading mode (/hachidori pad, controller trigger, or keybind).
    public bool ControllerEnabled { get; set; } = true;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerHoldButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.Select;
    public Ui.ControllerTriggerMode ControllerTriggerMode { get; set; } = Ui.ControllerTriggerMode.Hold;
    public float ControllerHoldSeconds { get; set; } = 0.6f;
    public int ControllerToggleKey { get; set; } = 0;
    public bool ControllerToggleKeyCtrl { get; set; } = false;
    public bool ControllerToggleKeyShift { get; set; } = false;
    public bool ControllerToggleKeyAlt { get; set; } = false;
    public bool ControllerStartInWordMode { get; set; } = true;
    public bool ControllerAutoScan { get; set; } = true;
    public bool ControllerExitWhenDialogueCloses { get; set; } = true;
    public bool ControllerShowHints { get; set; } = true;
    public Ui.ControllerHintsPosition ControllerHintsPosition { get; set; } = Ui.ControllerHintsPosition.Auto;
    public bool ControllerCompactHints { get; set; } = false;
    public bool ControllerPlayStationLabels { get; set; } = false;
    public bool ControllerUseTouchpad { get; set; } = false;
    public float ControllerCursorSpeed { get; set; } = 900f;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerScanButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.South;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerMineButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.South;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerAudioButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.West;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerWordModeButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.North;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerBackExitButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.East;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerPrevEntryButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.L2;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerNextEntryButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.R2;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerDiveButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.R1;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerWindowButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.L1;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerHistoryButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.L3;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerReplayVoiceButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.R3;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerQuickReplayButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.None;
    public Ui.ControllerTriggerMode ControllerQuickReplayTriggerMode { get; set; } = Ui.ControllerTriggerMode.Press;
    public bool ControllerQuickReplayCutsceneOnly { get; set; } = true;
    public Dalamud.Game.ClientState.GamePad.GamepadButtons ControllerBlurToggleButton { get; set; } = Dalamud.Game.ClientState.GamePad.GamepadButtons.None;
    public Ui.ControllerTriggerMode ControllerBlurToggleTriggerMode { get; set; } = Ui.ControllerTriggerMode.Press;
    public Ui.VoicedBlurToggleAction ControllerBlurToggleAction { get; set; } = Ui.VoicedBlurToggleAction.ToggleSetting;
    public bool ControllerBlurToggleCutsceneOnly { get; set; } = false;
    public int ReplayVoiceKey { get; set; } = 0;
    public bool ReplayVoiceKeyCtrl { get; set; } = false;
    public bool ReplayVoiceKeyShift { get; set; } = false;
    public bool ReplayVoiceKeyAlt { get; set; } = false;
    public int ToggleBlurKey { get; set; } = 0;
    public bool ToggleBlurKeyCtrl { get; set; } = false;
    public bool ToggleBlurKeyShift { get; set; } = false;
    public bool ToggleBlurKeyAlt { get; set; } = false;
    public bool ControllerAutoOpenBacklog { get; set; } = true;
    public bool ControllerPinOnAdvance { get; set; } = true;
    public bool ControllerBacklogIncludeChat { get; set; } = false;
    public bool ControllerHideScreenTint { get; set; } = false;

    // Settings window: everyday options only, unless the user asks for all of them.
    public bool AdvancedSettings { get; set; } = false;
    public bool QuickGuideDismissed { get; set; } = false;
    public bool FirstRunCompleted { get; set; } = false;
    public SetupStyle SetupStyle { get; set; } = SetupStyle.Unset;
    public DictionarySource DictionarySource { get; set; } = DictionarySource.Auto;

    // Performance & caching controls (Performance tab)
    public PerformancePreset PerformancePreset { get; set; } = PerformancePreset.Balanced;
    public int LookupCacheSize { get; set; } = 512;
    public int SegmentCacheSize { get; set; } = 128;
    public int AudioCacheSize { get; set; } = 64;
    public bool CacheLineScreenshots { get; set; } = true;
    public int MaxCachedScreenshots { get; set; } = 24;
    public bool CacheReplayAudio { get; set; } = true;
    public int MaxCachedReplayAudio { get; set; } = 24;
    public bool EagerEncodeClips { get; set; } = false;
    public int MaxCachedClips { get; set; } = 4;
    public int MaxConcurrentEncodes { get; set; } = 1;

    // Built-in standalone Anki template (works without Chrome / Hachidori Relay).
    public StandaloneAnkiConfig StandaloneAnki { get; set; } = new();

    // Imported Yomitan dictionary priority order (from Settings → Backup → Export Settings).
    public List<YomitanDictionaryHint> YomitanDictionaries { get; set; } = new();

    // Card media from the game (replaces GSM): screenshot, voice line or TTS, GIF.
    public bool NotifyOnAnkiMine { get; set; } = true;
    public bool CaptureScreenshot { get; set; } = true;
    public int ScreenshotMaxWidth { get; set; } = 1600;
    public float ScreenshotQuality { get; set; } = 0.85f;
    public bool RecordVoiceLines { get; set; } = true;
    public Media.VoiceBgmMixMode VoiceBgmMixMode { get; set; } = Media.VoiceBgmMixMode.MatchInGame;
    public float VoiceOstVolume { get; set; } = 0.28f;
    public bool VoiceOstRespectMute { get; set; } = true;
    public string SentenceAudioField { get; set; } = string.Empty;
    public float VoiceDetectionRatio { get; set; } = 2f;
    public int MaxLineSeconds { get; set; } = 20;
    public int VoiceBufferSeconds { get; set; } = 120;
    public string VoiceLoadSoundFileSigOverride { get; set; } = string.Empty;
    public string VoicePlaySpecificSoundSigOverride { get; set; } = string.Empty;
    public Media.TtsMode TtsMode { get; set; } = Media.TtsMode.Off;
    public string TtsUrl { get; set; } = "http://127.0.0.1:50021";
    public string TtsSpeaker { get; set; } = "1";
    public bool TtsPost { get; set; } = false;
    public bool TtsInjectOst { get; set; } = true;
    public bool TtsOstMatchInGameMix { get; set; } = false;
    public float TtsOstVolume { get; set; } = 0.28f;
    public bool TtsOstRespectMute { get; set; } = true;
    public bool CaptureGif { get; set; } = true;
    public string GifField { get; set; } = string.Empty;
    public bool GifReplacesScreenshot { get; set; } = true;
    public Media.AnimationFormat AnimationFormat { get; set; } = Media.AnimationFormat.Avif;
    public string FfmpegPath { get; set; } = string.Empty;
    public int AvifCrf { get; set; } = 32;
    public int WebpQuality { get; set; } = 75;
    public int GifWidth { get; set; } = 720;
    public int GifFps { get; set; } = 12;
    public int GifSeconds { get; set; } = 3;
    public bool GifWholeLine { get; set; } = false;
    public int GifMaxSeconds { get; set; } = 15;

    /// <summary>1 once the low early animation defaults (400 px, 8 fps) were raised.</summary>
    public int AnimationDefaults { get; set; } = 0;

    /// <summary>Raises settings saved by earlier builds to the current defaults; true if anything changed.</summary>
    public bool Migrate()
    {
        var changed = false;
        if (AnimationDefaults < 1)
        {
            if (GifWidth <= 400) GifWidth = 720;
            if (GifFps <= 8) GifFps = 12;
            AnimationDefaults = 1;
            changed = true;
        }
        if (Version < 2)
        {
            // The reader overlay is opt-in: turn it off once for settings saved by earlier builds.
            ReaderEnabled = false;
            Version = 2;
            changed = true;
        }
        if (Version < 3)
        {
            // Existing users upgrading from v2 already configured the plugin; don't pop open first-run Setup.
            FirstRunCompleted = true;
            Version = 3;
            changed = true;
        }
        StandaloneAnki ??= new StandaloneAnkiConfig();
        YomitanDictionaries ??= new List<YomitanDictionaryHint>();
        return changed;
    }
    public string AnkiConnectUrl { get; set; } = "http://127.0.0.1:8765";
    public string AnkiConnectApiKey { get; set; } = string.Empty;

    // Sentence translation, with GameSentenceMiner's parameters (Settings → Mining).
    public bool TranslationEnabled { get; set; } = false;
    public Media.TranslationProvider TranslationProvider { get; set; } = Media.TranslationProvider.Gemini;
    public string TranslationField { get; set; } = "SentenceTranslation";
    public string TranslationLanguage { get; set; } = "English";
    public string DeepLTargetLanguage { get; set; } = "EN-US";
    public bool UseCannedTranslationPrompt { get; set; } = true;
    public bool UseCannedContextPrompt { get; set; } = false;
    public string CustomTranslationPrompt { get; set; } = string.Empty;
    public string CustomFullPrompt { get; set; } = string.Empty;
    public int DialogueContextLength { get; set; } = 5;
    public double TranslationTemperature { get; set; } = 0.3;
    public double TranslationTopP { get; set; } = 0.9;
    public int TranslationMaxTokens { get; set; } = 4096;
    public Dictionary<Media.TranslationProvider, Media.AiProviderSettings> AiProviders { get; set; } = new();
    public string CodexPath { get; set; } = string.Empty;
    public string ClaudeCodePath { get; set; } = string.Empty;

    // Anki (mining is done by the Hachidori host with its own Anki Template)
    public string AnkiTemplateId { get; set; } = string.Empty;
    public string DocumentTitle { get; set; } = "FINAL FANTASY XIV";

    // Immersion Stats: customizable goals, expansion tracking, and ecosystem compatibility
    public int DailyCharGoal { get; set; } = 0;
    public int DailyMinutesGoal { get; set; } = 0;
    public int DailyCardsGoal { get; set; } = 0;
    public long CustomCharGoal { get; set; } = 0;
    public string CustomGoalLabel { get; set; } = string.Empty;
    public string GoalExpansionId { get; set; } = "all";
    public long ExpansionStartingChars { get; set; } = 0;
    public string GoalMsqQuestName { get; set; } = string.Empty;
    public bool AutoTrackLiveMsq { get; set; } = true;
    public long LastLiveMsqChars { get; set; } = -1;
    public uint LastLiveMsqRowId { get; set; } = 0;
    public int StatsDayStartHour { get; set; } = 4;
    public bool StatsUseRubiAdaptiveTime { get; set; } = true;
    public bool StatsWriteHistoryCsv { get; set; } = true;
    public bool StatsWriteTidepoolSqlite { get; set; } = true;
    public string GsmApiUrl { get; set; } = "http://127.0.0.1:7275";
    public string KechimochiActivityType { get; set; } = "Playing";

    public void ResetPopupDefaults()
    {
        var d = new Configuration();
        ScanModifier = d.ScanModifier;
        ScanLength = d.ScanLength;
        MaxResults = d.MaxResults;
        ScanOnlyJapanese = d.ScanOnlyJapanese;
        MaxPopupDepth = d.MaxPopupDepth;
        HideDelaySeconds = d.HideDelaySeconds;
        AutoHideRootPopup = d.AutoHideRootPopup;
        UsePersonalDictionary = d.UsePersonalDictionary;
        NativeTextHover = d.NativeTextHover;
        NativeChatHover = d.NativeChatHover;
        NativeSpeechBubbleHover = d.NativeSpeechBubbleHover;
        NativeOtherTextHover = d.NativeOtherTextHover;
        NativeHoverDebug = d.NativeHoverDebug;
        TokenizedHover = d.TokenizedHover;
        FreezeFrameHotkey = d.FreezeFrameHotkey;
        PopupWidth = d.PopupWidth;
        PopupMaxHeight = d.PopupMaxHeight;
        PopupFontSize = d.PopupFontSize;
        PopupBackgroundAlpha = d.PopupBackgroundAlpha;
        ShowFrequencies = d.ShowFrequencies;
        ShowPitchAccent = d.ShowPitchAccent;
        ShowInflections = d.ShowInflections;
        ShowDefinitionTags = d.ShowDefinitionTags;
        ShowDictionaryNames = d.ShowDictionaryNames;
        ShowAttribution = d.ShowAttribution;
        ShowLookupCounts = d.ShowLookupCounts;
        HonourDefinitionBlur = d.HonourDefinitionBlur;
        AutoPlayAudio = d.AutoPlayAudio;
        AudioVolume = d.AudioVolume;
    }

    public void ResetThemeDefaults()
    {
        var d = new Configuration();
        FollowHachidoriTheme = d.FollowHachidoriTheme;
        UseWebViewPopup = d.UseWebViewPopup;
        AutoSyncWebViewBundle = d.AutoSyncWebViewBundle;
        WebViewBundlePath = d.WebViewBundlePath;
        FollowHachidoriOpacity = d.FollowHachidoriOpacity;
        ApplyHachidoriCustomCss = d.ApplyHachidoriCustomCss;
        HachidoriThemeOverride = d.HachidoriThemeOverride;
        HachidoriVariantOverride = d.HachidoriVariantOverride;
        ExtraPopupCss = d.ExtraPopupCss;
    }

    public void ResetMiningDefaults()
    {
        var d = new Configuration();
        NotifyOnAnkiMine = d.NotifyOnAnkiMine;
        CaptureScreenshot = d.CaptureScreenshot;
        ScreenshotMaxWidth = d.ScreenshotMaxWidth;
        ScreenshotQuality = d.ScreenshotQuality;
        RecordVoiceLines = d.RecordVoiceLines;
        VoiceBgmMixMode = d.VoiceBgmMixMode;
        VoiceOstVolume = d.VoiceOstVolume;
        VoiceOstRespectMute = d.VoiceOstRespectMute;
        SentenceAudioField = d.SentenceAudioField;
        VoiceDetectionRatio = d.VoiceDetectionRatio;
        MaxLineSeconds = d.MaxLineSeconds;
        VoiceBufferSeconds = d.VoiceBufferSeconds;
        VoiceLoadSoundFileSigOverride = d.VoiceLoadSoundFileSigOverride;
        VoicePlaySpecificSoundSigOverride = d.VoicePlaySpecificSoundSigOverride;
        TtsMode = d.TtsMode;
        TtsUrl = d.TtsUrl;
        TtsSpeaker = d.TtsSpeaker;
        TtsPost = d.TtsPost;
        TtsInjectOst = d.TtsInjectOst;
        TtsOstMatchInGameMix = d.TtsOstMatchInGameMix;
        TtsOstVolume = d.TtsOstVolume;
        TtsOstRespectMute = d.TtsOstRespectMute;
        CaptureGif = d.CaptureGif;
        GifField = d.GifField;
        GifReplacesScreenshot = d.GifReplacesScreenshot;
        AnimationFormat = d.AnimationFormat;
        FfmpegPath = d.FfmpegPath;
        AvifCrf = d.AvifCrf;
        WebpQuality = d.WebpQuality;
        GifWidth = d.GifWidth;
        GifFps = d.GifFps;
        GifSeconds = d.GifSeconds;
        GifWholeLine = d.GifWholeLine;
        GifMaxSeconds = d.GifMaxSeconds;
        AnkiConnectUrl = d.AnkiConnectUrl;
        AnkiConnectApiKey = d.AnkiConnectApiKey;
        TranslationEnabled = d.TranslationEnabled;
        TranslationProvider = d.TranslationProvider;
        TranslationField = d.TranslationField;
        TranslationLanguage = d.TranslationLanguage;
        DeepLTargetLanguage = d.DeepLTargetLanguage;
        UseCannedTranslationPrompt = d.UseCannedTranslationPrompt;
        UseCannedContextPrompt = d.UseCannedContextPrompt;
        CustomTranslationPrompt = d.CustomTranslationPrompt;
        CustomFullPrompt = d.CustomFullPrompt;
        DialogueContextLength = d.DialogueContextLength;
        TranslationTemperature = d.TranslationTemperature;
        TranslationTopP = d.TranslationTopP;
        TranslationMaxTokens = d.TranslationMaxTokens;
        CodexPath = d.CodexPath;
        ClaudeCodePath = d.ClaudeCodePath;
    }

    public void ResetControllerDefaults()
    {
        var d = new Configuration();
        ControllerEnabled = d.ControllerEnabled;
        ControllerHoldButton = d.ControllerHoldButton;
        ControllerTriggerMode = d.ControllerTriggerMode;
        ControllerHoldSeconds = d.ControllerHoldSeconds;
        ControllerToggleKey = d.ControllerToggleKey;
        ControllerToggleKeyCtrl = d.ControllerToggleKeyCtrl;
        ControllerToggleKeyShift = d.ControllerToggleKeyShift;
        ControllerToggleKeyAlt = d.ControllerToggleKeyAlt;
        ControllerStartInWordMode = d.ControllerStartInWordMode;
        ControllerAutoScan = d.ControllerAutoScan;
        ControllerExitWhenDialogueCloses = d.ControllerExitWhenDialogueCloses;
        ControllerShowHints = d.ControllerShowHints;
        ControllerHintsPosition = d.ControllerHintsPosition;
        ControllerCompactHints = d.ControllerCompactHints;
        ControllerPlayStationLabels = d.ControllerPlayStationLabels;
        ControllerUseTouchpad = d.ControllerUseTouchpad;
        ControllerCursorSpeed = d.ControllerCursorSpeed;
        ControllerScanButton = d.ControllerScanButton;
        ControllerMineButton = d.ControllerMineButton;
        ControllerAudioButton = d.ControllerAudioButton;
        ControllerWordModeButton = d.ControllerWordModeButton;
        ControllerBackExitButton = d.ControllerBackExitButton;
        ControllerPrevEntryButton = d.ControllerPrevEntryButton;
        ControllerNextEntryButton = d.ControllerNextEntryButton;
        ControllerDiveButton = d.ControllerDiveButton;
        ControllerWindowButton = d.ControllerWindowButton;
        ControllerHistoryButton = d.ControllerHistoryButton;
        ControllerReplayVoiceButton = d.ControllerReplayVoiceButton;
        ControllerQuickReplayButton = d.ControllerQuickReplayButton;
        ControllerQuickReplayTriggerMode = d.ControllerQuickReplayTriggerMode;
        ControllerQuickReplayCutsceneOnly = d.ControllerQuickReplayCutsceneOnly;
        ControllerBlurToggleButton = d.ControllerBlurToggleButton;
        ControllerBlurToggleTriggerMode = d.ControllerBlurToggleTriggerMode;
        ControllerBlurToggleAction = d.ControllerBlurToggleAction;
        ControllerBlurToggleCutsceneOnly = d.ControllerBlurToggleCutsceneOnly;
        ReplayVoiceKey = d.ReplayVoiceKey;
        ReplayVoiceKeyCtrl = d.ReplayVoiceKeyCtrl;
        ReplayVoiceKeyShift = d.ReplayVoiceKeyShift;
        ReplayVoiceKeyAlt = d.ReplayVoiceKeyAlt;
        ToggleBlurKey = d.ToggleBlurKey;
        ToggleBlurKeyCtrl = d.ToggleBlurKeyCtrl;
        ToggleBlurKeyShift = d.ToggleBlurKeyShift;
        ToggleBlurKeyAlt = d.ToggleBlurKeyAlt;
        ControllerAutoOpenBacklog = d.ControllerAutoOpenBacklog;
        ControllerPinOnAdvance = d.ControllerPinOnAdvance;
        ControllerBacklogIncludeChat = d.ControllerBacklogIncludeChat;
        ControllerHideScreenTint = d.ControllerHideScreenTint;
    }

    public void ResetReaderDefaults()
    {
        var d = new Configuration();
        ReaderEnabled = d.ReaderEnabled;
        ReaderAutoShowWithDialogue = d.ReaderAutoShowWithDialogue;
        ReaderAnchor = d.ReaderAnchor;
        ReaderFontSize = d.ReaderFontSize;
        ReaderBackgroundAlpha = d.ReaderBackgroundAlpha;
        ReaderShowHistory = d.ReaderShowHistory;
        HistorySize = d.HistorySize;
        ReaderLocked = d.ReaderLocked;
        ReaderHideUntilHovered = d.ReaderHideUntilHovered;
        BlurVoicedDialogue = d.BlurVoicedDialogue;
        ShowVoiceFinishedIndicator = d.ShowVoiceFinishedIndicator;
        VoicedBlurExceptNonSpoken = d.VoicedBlurExceptNonSpoken;
        VoicedBlurRevealOnHover = d.VoicedBlurRevealOnHover;
        VoicedBlurRevealAfterVoice = d.VoicedBlurRevealAfterVoice;
        VoicedBlurIncludeBattleTalk = d.VoicedBlurIncludeBattleTalk;
        VoicedBlurStrength = d.VoicedBlurStrength;
        VoicedBlurOpacity = d.VoicedBlurOpacity;
        VoicedBlurShowHint = d.VoicedBlurShowHint;
        VoicedBlurExcludedSpeakers = d.VoicedBlurExcludedSpeakers;
    }

    public void ResetCaptureDefaults()
    {
        var d = new Configuration();
        KatakanaPlayerName = d.KatakanaPlayerName;
        PlayerNameKatakana = d.PlayerNameKatakana;
        CaptureTalk = d.CaptureTalk;
        CaptureBattleTalk = d.CaptureBattleTalk;
        CaptureChat = d.CaptureChat;
        ChatChannels = new HashSet<XivChatType>(d.ChatChannels);
    }

    public void ResetPublishDefaults()
    {
        var d = new Configuration();
        PublishEnabled = d.PublishEnabled;
        PublishPort = d.PublishPort;
        PublishTalk = d.PublishTalk;
        PublishBattleTalk = d.PublishBattleTalk;
        PublishPopups = d.PublishPopups;
        PublishChat = d.PublishChat;
        PublishSpeaker = d.PublishSpeaker;
    }

    public void ResetConnectionDefaults()
    {
        var d = new Configuration();
        RelayHost = d.RelayHost;
        RelayPort = d.RelayPort;
        ApiPort = d.ApiPort;
        AnkiTemplateId = d.AnkiTemplateId;
        DocumentTitle = d.DocumentTitle;
    }

    public void ResetPerformanceDefaults()
    {
        var d = new Configuration();
        PerformancePreset = d.PerformancePreset;
        LookupCacheSize = d.LookupCacheSize;
        SegmentCacheSize = d.SegmentCacheSize;
        AudioCacheSize = d.AudioCacheSize;
        CacheLineScreenshots = d.CacheLineScreenshots;
        MaxCachedScreenshots = d.MaxCachedScreenshots;
        CacheReplayAudio = d.CacheReplayAudio;
        MaxCachedReplayAudio = d.MaxCachedReplayAudio;
        EagerEncodeClips = d.EagerEncodeClips;
        MaxCachedClips = d.MaxCachedClips;
        MaxConcurrentEncodes = d.MaxConcurrentEncodes;
        VoiceBufferSeconds = d.VoiceBufferSeconds;
        HistorySize = d.HistorySize;
        GifWidth = d.GifWidth;
        GifFps = d.GifFps;
        GifSeconds = d.GifSeconds;
        GifWholeLine = d.GifWholeLine;
        GifMaxSeconds = d.GifMaxSeconds;
        UseWebViewPopup = d.UseWebViewPopup;
    }

    /// <summary>Resets setup choices and plugin settings to defaults without touching immersion stats.</summary>
    public void ResetSetup()
    {
        SetupStyle = SetupStyle.Unset;
        DictionarySource = DictionarySource.Auto;
        QuickGuideDismissed = false;
        StandaloneAnki = new StandaloneAnkiConfig();
        YomitanDictionaries = new List<YomitanDictionaryHint>();
        ResetPopupDefaults();
        ResetThemeDefaults();
        ResetMiningDefaults();
        ResetPerformanceDefaults();
        ResetControllerDefaults();
        ResetReaderDefaults();
        ResetCaptureDefaults();
        ResetPublishDefaults();
        ResetConnectionDefaults();
    }

    public void Save() => DalamudServices.PluginInterface.SavePluginConfig(this);
}
