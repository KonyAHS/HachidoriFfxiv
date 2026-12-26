using System.Reflection;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.Text;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Ui;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv;

public enum ScanModifier { None, Shift, Ctrl, Alt }
public enum ReaderAnchor { Free, AboveTalk, BelowTalk }
public enum FreezeHotkey { CtrlShiftF, AltF, CtrlSpace, Pause, F9, ShiftMiddleClick, None }

/// <summary>Writes an API key encrypted, and reads both encrypted keys and the plain ones of older versions.</summary>
internal sealed class SecretJsonConverter : Newtonsoft.Json.JsonConverter<string>
{
    public override void WriteJson(Newtonsoft.Json.JsonWriter writer, string? value, Newtonsoft.Json.JsonSerializer serializer) => writer.WriteValue(SecretText.Protect(value));
    public override string ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, string? existingValue, bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer) => SecretText.Reveal(reader.Value as string);
}

[Flags]
internal enum ConfigSection { None = 0, Popup = 1 << 0, Theme = 1 << 1, Mining = 1 << 2, Controller = 1 << 3, Reader = 1 << 4, Capture = 1 << 5, Publish = 1 << 6, Connection = 1 << 7, Performance = 1 << 8 }

[AttributeUsage(AttributeTargets.Property)]
internal sealed class ConfigSectionAttribute(ConfigSection sections) : Attribute { public ConfigSection Sections { get; } = sections; }

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    private static readonly (PropertyInfo Prop, ConfigSection Sections)[] SectionProperties = typeof(Configuration).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Select(p => (Prop: p, Attr: p.GetCustomAttribute<ConfigSectionAttribute>())).Where(x => x.Attr is not null && x.Prop.CanWrite).Select(x => (x.Prop, x.Attr!.Sections)).ToArray();

    public int Version { get; set; } = 4;

    // Connection & Offline
    [ConfigSection(ConfigSection.Connection)] public string RelayHost { get; set; } = "127.0.0.1";
    [ConfigSection(ConfigSection.Connection)] public int RelayPort { get; set; } = 8771;
    [ConfigSection(ConfigSection.Connection)] public int ApiPort { get; set; } = 19633;
    [ConfigSection(ConfigSection.Connection)] public string AnkiTemplateId { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Connection)] public string DocumentTitle { get; set; } = "FINAL FANTASY XIV";
    public bool OfflineMode { get; set; }
    [ConfigSection(ConfigSection.Connection)] public bool PreferLocalDictionaries { get; set; } = true;

    // Scanning & popup appearance
    [ConfigSection(ConfigSection.Popup)] public ScanModifier ScanModifier { get; set; } = ScanModifier.None;
    [ConfigSection(ConfigSection.Popup)] public int ScanLength { get; set; } = 16;
    [ConfigSection(ConfigSection.Popup)] public int MaxResults { get; set; } = 16;
    [ConfigSection(ConfigSection.Popup)] public bool ScanOnlyJapanese { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public int MaxPopupDepth { get; set; } = 4;
    [ConfigSection(ConfigSection.Popup)] public float HideDelaySeconds { get; set; } = 0.25f;
    [ConfigSection(ConfigSection.Popup)] public bool AutoHideRootPopup { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool UsePersonalDictionary { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool NativeTextHover { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool NativeChatHover { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool NativeSpeechBubbleHover { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool NativeOtherTextHover { get; set; }
    [ConfigSection(ConfigSection.Popup)] public bool NativeHoverDebug { get; set; }
    [ConfigSection(ConfigSection.Popup)] public bool TokenizedHover { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool PrepareUpcomingLines { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public FreezeHotkey FreezeFrameHotkey { get; set; } = FreezeHotkey.CtrlShiftF;
    [ConfigSection(ConfigSection.Popup)] public float PopupWidth { get; set; } = 480f;
    [ConfigSection(ConfigSection.Popup)] public float PopupMaxHeight { get; set; } = 460f;
    [ConfigSection(ConfigSection.Popup)] public float PopupFontSize { get; set; } = 18f;
    [ConfigSection(ConfigSection.Popup)] public float PopupBackgroundAlpha { get; set; } = 0.97f;
    [ConfigSection(ConfigSection.Popup)] public bool ShowFrequencies { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool ShowPitchAccent { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool ShowInflections { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool ShowDefinitionTags { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool ShowDictionaryNames { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool ShowAttribution { get; set; }
    [ConfigSection(ConfigSection.Popup)] public bool ShowLookupCounts { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool HonourDefinitionBlur { get; set; } = true;
    [ConfigSection(ConfigSection.Popup)] public bool AutoPlayAudio { get; set; }
    [ConfigSection(ConfigSection.Popup)] public float AudioVolume { get; set; } = 0.8f;

    // Theme & WebView2
    [ConfigSection(ConfigSection.Theme)] public bool FollowHachidoriTheme { get; set; } = true;
    [ConfigSection(ConfigSection.Theme | ConfigSection.Performance)] public bool UseWebViewPopup { get; set; } = true;
    [ConfigSection(ConfigSection.Theme)] public bool AutoSyncWebViewBundle { get; set; } = true;
    [ConfigSection(ConfigSection.Theme)] public string WebViewBundlePath { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Theme)] public bool FollowHachidoriOpacity { get; set; } = true;
    [ConfigSection(ConfigSection.Theme)] public bool ApplyHachidoriCustomCss { get; set; } = true;
    [ConfigSection(ConfigSection.Theme)] public string HachidoriThemeOverride { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Theme)] public string HachidoriVariantOverride { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Theme)] public string ExtraPopupCss { get; set; } = string.Empty;

    // Reader & voiced dialogue blur
    [ConfigSection(ConfigSection.Reader)] public bool ReaderEnabled { get; set; }
    [ConfigSection(ConfigSection.Reader)] public bool ReaderAutoShowWithDialogue { get; set; } = true;
    [ConfigSection(ConfigSection.Reader)] public ReaderAnchor ReaderAnchor { get; set; } = ReaderAnchor.AboveTalk;
    [ConfigSection(ConfigSection.Reader)] public float ReaderFontSize { get; set; } = 26f;
    [ConfigSection(ConfigSection.Reader)] public float ReaderBackgroundAlpha { get; set; } = 0.75f;
    [ConfigSection(ConfigSection.Reader)] public bool ReaderShowHistory { get; set; }
    [ConfigSection(ConfigSection.Reader | ConfigSection.Performance)] public int HistorySize { get; set; } = 100;
    [ConfigSection(ConfigSection.Reader)] public bool ReaderLocked { get; set; }
    [ConfigSection(ConfigSection.Reader)] public bool ReaderHideUntilHovered { get; set; } = true;
    [ConfigSection(ConfigSection.Reader)] public bool BlurVoicedDialogue { get; set; }
    [ConfigSection(ConfigSection.Reader)] public bool ShowVoiceFinishedIndicator { get; set; } = true;
    [ConfigSection(ConfigSection.Reader)] public bool VoicedBlurExceptNonSpoken { get; set; } = true;
    [ConfigSection(ConfigSection.Reader)] public bool VoicedBlurRevealOnHover { get; set; } = true;
    [ConfigSection(ConfigSection.Reader)] public bool VoicedBlurRevealAfterVoice { get; set; }
    [ConfigSection(ConfigSection.Reader)] public bool VoicedBlurIncludeBattleTalk { get; set; } = true;
    [ConfigSection(ConfigSection.Reader)] public float VoicedBlurStrength { get; set; } = 18f;
    [ConfigSection(ConfigSection.Reader)] public float VoicedBlurOpacity { get; set; } = 0.40f;
    [ConfigSection(ConfigSection.Reader)] public bool VoicedBlurShowHint { get; set; }
    [ConfigSection(ConfigSection.Reader)] public string VoicedBlurExcludedSpeakers { get; set; } = string.Empty;

    // Capture & Publish
    [ConfigSection(ConfigSection.Capture)] public bool KatakanaPlayerName { get; set; } = true;
    [ConfigSection(ConfigSection.Capture)] public string PlayerNameKatakana { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Capture)] public bool CaptureTalk { get; set; } = true;
    [ConfigSection(ConfigSection.Capture)] public bool CaptureBattleTalk { get; set; } = true;
    [ConfigSection(ConfigSection.Capture)] public bool CaptureChat { get; set; } = true;
    [ConfigSection(ConfigSection.Capture)] public HashSet<XivChatType> ChatChannels { get; set; } = [XivChatType.NPCDialogue, XivChatType.NPCDialogueAnnouncements, XivChatType.Say, XivChatType.Shout, XivChatType.Yell, XivChatType.Party, XivChatType.FreeCompany, XivChatType.TellIncoming];
    [ConfigSection(ConfigSection.Publish)] public bool PublishEnabled { get; set; }
    [ConfigSection(ConfigSection.Publish)] public int PublishPort { get; set; } = 6677;
    [ConfigSection(ConfigSection.Publish)] public bool PublishTalk { get; set; } = true;
    [ConfigSection(ConfigSection.Publish)] public bool PublishBattleTalk { get; set; } = true;
    [ConfigSection(ConfigSection.Publish)] public bool PublishPopups { get; set; } = true;
    [ConfigSection(ConfigSection.Publish)] public bool PublishChat { get; set; }
    [ConfigSection(ConfigSection.Publish)] public bool PublishSpeaker { get; set; }

    // Controller reading mode
    [ConfigSection(ConfigSection.Controller)] public bool ControllerEnabled { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerHoldButton { get; set; } = GamepadButtons.Select;
    [ConfigSection(ConfigSection.Controller)] public ControllerTriggerMode ControllerTriggerMode { get; set; } = ControllerTriggerMode.Hold;
    [ConfigSection(ConfigSection.Controller)] public float ControllerHoldSeconds { get; set; } = 0.6f;
    [ConfigSection(ConfigSection.Controller)] public int ControllerToggleKey { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerToggleKeyCtrl { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerToggleKeyShift { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerToggleKeyAlt { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerStartInWordMode { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerAutoScan { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerExitWhenDialogueCloses { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerShowHints { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public ControllerHintsPosition ControllerHintsPosition { get; set; } = ControllerHintsPosition.Auto;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerCompactHints { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerPlayStationLabels { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerUseTouchpad { get; set; }
    [ConfigSection(ConfigSection.Controller)] public float ControllerCursorSpeed { get; set; } = 900f;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerScanButton { get; set; } = GamepadButtons.South;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerMineButton { get; set; } = GamepadButtons.South;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerAudioButton { get; set; } = GamepadButtons.West;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerWordModeButton { get; set; } = GamepadButtons.North;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerBackExitButton { get; set; } = GamepadButtons.East;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerPrevEntryButton { get; set; } = GamepadButtons.L2;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerNextEntryButton { get; set; } = GamepadButtons.R2;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerDiveButton { get; set; } = GamepadButtons.R1;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerWindowButton { get; set; } = GamepadButtons.L1;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerHistoryButton { get; set; } = GamepadButtons.L3;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerReplayVoiceButton { get; set; } = GamepadButtons.R3;
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public GamepadButtons ControllerKnownButton { get; set; } = GamepadButtons.None;
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public GamepadButtons ControllerIgnoreButton { get; set; } = GamepadButtons.None;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerQuickReplayButton { get; set; } = GamepadButtons.None;
    [ConfigSection(ConfigSection.Controller)] public ControllerTriggerMode ControllerQuickReplayTriggerMode { get; set; } = ControllerTriggerMode.Press;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerQuickReplayCutsceneOnly { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public GamepadButtons ControllerBlurToggleButton { get; set; } = GamepadButtons.None;
    [ConfigSection(ConfigSection.Controller)] public ControllerTriggerMode ControllerBlurToggleTriggerMode { get; set; } = ControllerTriggerMode.Press;
    [ConfigSection(ConfigSection.Controller)] public VoicedBlurToggleAction ControllerBlurToggleAction { get; set; } = VoicedBlurToggleAction.ToggleSetting;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerBlurToggleCutsceneOnly { get; set; }
    [ConfigSection(ConfigSection.Controller)] public int ReplayVoiceKey { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ReplayVoiceKeyCtrl { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ReplayVoiceKeyShift { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ReplayVoiceKeyAlt { get; set; }
    [ConfigSection(ConfigSection.Controller)] public int ToggleBlurKey { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ToggleBlurKeyCtrl { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ToggleBlurKeyShift { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ToggleBlurKeyAlt { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public int MarkKnownKey { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool MarkKnownKeyCtrl { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool MarkKnownKeyShift { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool MarkKnownKeyAlt { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public int IgnoreWordKey { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool IgnoreWordKeyCtrl { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool IgnoreWordKeyShift { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool IgnoreWordKeyAlt { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerAutoOpenBacklog { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerPinOnAdvance { get; set; } = true;
    [ConfigSection(ConfigSection.Controller)] public bool ControllerBacklogIncludeChat { get; set; }
    [ConfigSection(ConfigSection.Controller)] public bool ControllerHideScreenTint { get; set; }
    [ConfigSection(ConfigSection.Controller | ConfigSection.Mining)] public bool ControllerAutoFocusMiningTarget { get; set; } = true;

    // Vocabulary highlighting (i+1 & Jiten.moe)
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightEnabled { get; set; }
    [ConfigSection(ConfigSection.Mining)] public VocabHighlightSource MiningHighlightSource { get; set; } = VocabHighlightSource.Jiten;
    [ConfigSection(ConfigSection.Mining)] public string JitenApiUrl { get; set; } = "https://api.jiten.moe";
    [Newtonsoft.Json.JsonConverter(typeof(SecretJsonConverter)), ConfigSection(ConfigSection.Mining)] public string JitenApiKey { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public VocabHighlightMode MiningHighlightMode { get; set; } = VocabHighlightMode.IPlusOneAndUnknown;
    [ConfigSection(ConfigSection.Mining)] public HighlightDrawStyle MiningHighlightStyle { get; set; } = HighlightDrawStyle.Underline;
    [ConfigSection(ConfigSection.Mining)] public uint MiningHighlightIPlusOneColor { get; set; } = 0xFF38D4FFu;
    [ConfigSection(ConfigSection.Mining)] public uint MiningHighlightUnknownColor { get; set; } = 0xFF7B6BFFu;
    [ConfigSection(ConfigSection.Mining)] public uint MiningHighlightDueColor { get; set; } = 0xFF4BA8FFu;
    [ConfigSection(ConfigSection.Mining)] public uint MiningHighlightLearningColor { get; set; } = 0xFFE8C456u;
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightDueAndLeeches { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightLearning { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightIgnoreProperNouns { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightIgnoreKatakana { get; set; }
    [ConfigSection(ConfigSection.Mining)] public int MiningHighlightMaxFrequency { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightMenus { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightChat { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightOnlyInMiningMode { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightShowKnownButton { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightShowIgnoreButton { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightSyncKnownToJiten { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool MiningHighlightSyncIgnoreToJiten { get; set; }
    [ConfigSection(ConfigSection.Mining)] public string AnkiKnownWordsQuery { get; set; } = string.Empty;
    public List<string> MiningHighlightIgnoredWords { get; set; } = new();
    public List<string> MiningHighlightKnownWords { get; set; } = new();

    // Settings UI & Performance
    public bool AdvancedSettings { get; set; }
    public bool QuickGuideDismissed { get; set; }
    public bool FirstRunCompleted { get; set; }
    public SetupStyle SetupStyle { get; set; } = SetupStyle.Unset;
    public DictionarySource DictionarySource { get; set; } = DictionarySource.Auto;
    [ConfigSection(ConfigSection.Performance)] public PerformancePreset PerformancePreset { get; set; } = PerformancePreset.Balanced;
    [ConfigSection(ConfigSection.Performance)] public int LookupCacheSize { get; set; } = 64;
    [ConfigSection(ConfigSection.Performance)] public int SegmentCacheSize { get; set; } = 128;
    [ConfigSection(ConfigSection.Performance)] public int AudioCacheSize { get; set; } = 64;
    [ConfigSection(ConfigSection.Performance)] public bool CacheLineScreenshots { get; set; } = true;
    [ConfigSection(ConfigSection.Performance)] public int MaxCachedScreenshots { get; set; } = 24;
    [ConfigSection(ConfigSection.Performance)] public bool CacheReplayAudio { get; set; } = true;
    [ConfigSection(ConfigSection.Performance)] public int MaxCachedReplayAudio { get; set; } = 24;
    [ConfigSection(ConfigSection.Performance)] public bool EagerEncodeClips { get; set; }
    [ConfigSection(ConfigSection.Performance)] public int MaxCachedClips { get; set; } = 4;
    [ConfigSection(ConfigSection.Performance)] public int MaxConcurrentEncodes { get; set; } = 1;
    public StandaloneAnkiConfig StandaloneAnki { get; set; } = new();
    public List<YomitanDictionaryHint> YomitanDictionaries { get; set; } = new();

    // Card media, AnkiConnect & Translation
    [ConfigSection(ConfigSection.Mining)] public bool NotifyOnAnkiMine { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool CaptureScreenshot { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public int ScreenshotMaxWidth { get; set; } = 1600;
    [ConfigSection(ConfigSection.Mining)] public float ScreenshotQuality { get; set; } = 0.85f;
    [ConfigSection(ConfigSection.Mining)] public bool RecordVoiceLines { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public VoiceSource VoiceSource { get; set; } = VoiceSource.GameFiles;
    [ConfigSection(ConfigSection.Mining)] public VoiceBgmMixMode VoiceBgmMixMode { get; set; } = VoiceBgmMixMode.MatchInGame;
    [ConfigSection(ConfigSection.Mining)] public float VoiceOstVolume { get; set; } = 0.28f;
    [ConfigSection(ConfigSection.Mining)] public bool VoiceOstRespectMute { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public string SentenceAudioField { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public float VoiceDetectionRatio { get; set; } = 2f;
    [ConfigSection(ConfigSection.Mining)] public int MaxLineSeconds { get; set; } = 20;
    [ConfigSection(ConfigSection.Mining | ConfigSection.Performance)] public int VoiceBufferSeconds { get; set; } = 120;
    [ConfigSection(ConfigSection.Mining)] public string VoiceLoadSoundFileSigOverride { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public string VoicePlaySpecificSoundSigOverride { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public TtsMode TtsMode { get; set; } = TtsMode.Off;
    [ConfigSection(ConfigSection.Mining)] public string TtsUrl { get; set; } = "http://127.0.0.1:50021";
    [ConfigSection(ConfigSection.Mining)] public string TtsSpeaker { get; set; } = "1";
    [ConfigSection(ConfigSection.Mining)] public bool TtsPost { get; set; }
    [ConfigSection(ConfigSection.Mining)] public bool TtsInjectOst { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public TtsOstBalance TtsOstBalance { get; set; } = TtsOstBalance.Balanced;
    [ConfigSection(ConfigSection.Mining)] public float TtsOstCustomLevel { get; set; } = OstBalance.BalancedLevel;
    // Read-only migration of v2.4 settings, in the order they were saved: slider matching and tuned levels are kept, the old 0.28 default is not.
    public bool TtsOstMatchInGameMix { set { if (value) TtsOstBalance = TtsOstBalance.MatchInGame; } }
    public float TtsOstVolume { set { if (MathF.Abs(value - 0.28f) < 0.001f) return; TtsOstCustomLevel = value; if (TtsOstBalance != TtsOstBalance.MatchInGame) TtsOstBalance = TtsOstBalance.Custom; } }
    [ConfigSection(ConfigSection.Mining)] public bool TtsOstRespectMute { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool CaptureGif { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public string GifField { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public bool GifReplacesScreenshot { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public AnimationFormat AnimationFormat { get; set; } = AnimationFormat.Avif;
    [ConfigSection(ConfigSection.Mining)] public string FfmpegPath { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public int AvifCrf { get; set; } = 32;
    [ConfigSection(ConfigSection.Mining)] public int WebpQuality { get; set; } = 75;
    [ConfigSection(ConfigSection.Mining | ConfigSection.Performance)] public int GifWidth { get; set; } = 720;
    [ConfigSection(ConfigSection.Mining | ConfigSection.Performance)] public int GifFps { get; set; } = 12;
    [ConfigSection(ConfigSection.Mining | ConfigSection.Performance)] public int GifSeconds { get; set; } = 3;
    [ConfigSection(ConfigSection.Mining | ConfigSection.Performance)] public bool GifWholeLine { get; set; }
    [ConfigSection(ConfigSection.Mining | ConfigSection.Performance)] public int GifMaxSeconds { get; set; } = 15;
    public int AnimationDefaults { get; set; }
    [ConfigSection(ConfigSection.Mining)] public string AnkiConnectUrl { get; set; } = "http://127.0.0.1:8765";
    [Newtonsoft.Json.JsonConverter(typeof(SecretJsonConverter)), ConfigSection(ConfigSection.Mining)] public string AnkiConnectApiKey { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public bool TranslationEnabled { get; set; }
    /// <summary>Off by default: the published localisation often says something quite different from the Japanese line.</summary>
    [ConfigSection(ConfigSection.Mining)] public bool UseOfficialTranslation { get; set; }
    [ConfigSection(ConfigSection.Mining)] public TranslationProvider TranslationProvider { get; set; } = TranslationProvider.Gemini;
    [ConfigSection(ConfigSection.Mining)] public string TranslationField { get; set; } = "SentenceTranslation";
    [ConfigSection(ConfigSection.Mining)] public string TranslationLanguage { get; set; } = "English";
    [ConfigSection(ConfigSection.Mining)] public string DeepLTargetLanguage { get; set; } = "EN-US";
    [ConfigSection(ConfigSection.Mining)] public bool UseCannedTranslationPrompt { get; set; } = true;
    [ConfigSection(ConfigSection.Mining)] public bool UseCannedContextPrompt { get; set; }
    [ConfigSection(ConfigSection.Mining)] public string CustomTranslationPrompt { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public string CustomFullPrompt { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public int DialogueContextLength { get; set; } = 5;
    [ConfigSection(ConfigSection.Mining)] public double TranslationTemperature { get; set; } = 0.3;
    [ConfigSection(ConfigSection.Mining)] public double TranslationTopP { get; set; } = 0.9;
    [ConfigSection(ConfigSection.Mining)] public int TranslationMaxTokens { get; set; } = 4096;
    public Dictionary<TranslationProvider, AiProviderSettings> AiProviders { get; set; } = new();
    [ConfigSection(ConfigSection.Mining)] public string CodexPath { get; set; } = string.Empty;
    [ConfigSection(ConfigSection.Mining)] public string ClaudeCodePath { get; set; } = string.Empty;

    // Immersion Stats
    public int DailyCharGoal { get; set; }
    public int DailyMinutesGoal { get; set; }
    public int DailyCardsGoal { get; set; }
    public long CustomCharGoal { get; set; }
    public string CustomGoalLabel { get; set; } = string.Empty;
    public string GoalExpansionId { get; set; } = "all";
    public long ExpansionStartingChars { get; set; }
    public string GoalMsqQuestName { get; set; } = string.Empty;
    public bool AutoTrackLiveMsq { get; set; } = true;
    public long LastLiveMsqChars { get; set; } = -1;
    public uint LastLiveMsqRowId { get; set; }
    public int StatsDayStartHour { get; set; } = 4;
    public bool StatsUseRubiAdaptiveTime { get; set; } = true;
    public bool StatsWriteHistoryCsv { get; set; } = true;
    public bool StatsWriteTidepoolSqlite { get; set; } = true;
    public string GsmApiUrl { get; set; } = "http://127.0.0.1:7275";
    public string KechimochiActivityType { get; set; } = "Playing";
    public bool KechimochiSyncEnabled { get; set; }
    public string KechimochiUrl { get; set; } = string.Empty;
    public string KechimochiTitle { get; set; } = "ファイナルファンタジーXIV";

    public bool Migrate()
    {
        var changed = false;
        if (AnimationDefaults < 1) { if (GifWidth <= 400) GifWidth = 720; if (GifFps <= 8) GifFps = 12; AnimationDefaults = 1; changed = true; }
        if (Version < 2) { ReaderEnabled = false; Version = 2; changed = true; }
        if (Version < 3) { FirstRunCompleted = true; Version = 3; changed = true; }
        if (Version < 4)
        {
            // Cards no longer wait for their clip, so the presets stopped encoding every line in advance. A Custom setup keeps its choice.
            if (PerformancePreset != PerformancePreset.Custom) EagerEncodeClips = false;
            // Lookup replies turned out to be far larger than the old limits assumed.
            LookupCacheSize = PerformancePreset == PerformancePreset.Custom ? Math.Clamp(LookupCacheSize, 0, PerformanceModel.MaxLookupCache) : PerformanceModel.ValuesFor(PerformancePreset, false).LookupCacheSize;
            Version = 4; changed = true;
        }
        StandaloneAnki ??= new StandaloneAnkiConfig();
        YomitanDictionaries ??= new List<YomitanDictionaryHint>();
        MiningHighlightIgnoredWords ??= new List<string>();
        MiningHighlightKnownWords ??= new List<string>();
        return changed;
    }

    internal void ResetSection(ConfigSection section)
    {
        var defaults = new Configuration();
        foreach (var (prop, sections) in SectionProperties) if ((sections & section) != 0) prop.SetValue(this, prop.GetValue(defaults));
    }

    public void ResetPopupDefaults() => ResetSection(ConfigSection.Popup);
    public void ResetThemeDefaults() => ResetSection(ConfigSection.Theme);
    public void ResetMiningDefaults() => ResetSection(ConfigSection.Mining);
    public void ResetControllerDefaults() => ResetSection(ConfigSection.Controller);
    public void ResetKeybindsDefaults()
    {
        var d = new Configuration();
        (ScanModifier, FreezeFrameHotkey) = (d.ScanModifier, d.FreezeFrameHotkey);
        (ControllerHoldButton, ControllerTriggerMode, ControllerHoldSeconds) = (d.ControllerHoldButton, d.ControllerTriggerMode, d.ControllerHoldSeconds);
        (ControllerToggleKey, ControllerToggleKeyCtrl, ControllerToggleKeyShift, ControllerToggleKeyAlt) = (d.ControllerToggleKey, d.ControllerToggleKeyCtrl, d.ControllerToggleKeyShift, d.ControllerToggleKeyAlt);
        (ControllerScanButton, ControllerMineButton, ControllerAudioButton, ControllerWordModeButton, ControllerBackExitButton) =
            (d.ControllerScanButton, d.ControllerMineButton, d.ControllerAudioButton, d.ControllerWordModeButton, d.ControllerBackExitButton);
        (ControllerPrevEntryButton, ControllerNextEntryButton, ControllerDiveButton, ControllerWindowButton, ControllerHistoryButton, ControllerReplayVoiceButton) =
            (d.ControllerPrevEntryButton, d.ControllerNextEntryButton, d.ControllerDiveButton, d.ControllerWindowButton, d.ControllerHistoryButton, d.ControllerReplayVoiceButton);
        (ControllerKnownButton, ControllerIgnoreButton) = (d.ControllerKnownButton, d.ControllerIgnoreButton);
        (ControllerQuickReplayButton, ControllerQuickReplayTriggerMode, ControllerQuickReplayCutsceneOnly) =
            (d.ControllerQuickReplayButton, d.ControllerQuickReplayTriggerMode, d.ControllerQuickReplayCutsceneOnly);
        (ControllerBlurToggleButton, ControllerBlurToggleTriggerMode, ControllerBlurToggleAction, ControllerBlurToggleCutsceneOnly) =
            (d.ControllerBlurToggleButton, d.ControllerBlurToggleTriggerMode, d.ControllerBlurToggleAction, d.ControllerBlurToggleCutsceneOnly);
        (ReplayVoiceKey, ReplayVoiceKeyCtrl, ReplayVoiceKeyShift, ReplayVoiceKeyAlt) = (d.ReplayVoiceKey, d.ReplayVoiceKeyCtrl, d.ReplayVoiceKeyShift, d.ReplayVoiceKeyAlt);
        (ToggleBlurKey, ToggleBlurKeyCtrl, ToggleBlurKeyShift, ToggleBlurKeyAlt) = (d.ToggleBlurKey, d.ToggleBlurKeyCtrl, d.ToggleBlurKeyShift, d.ToggleBlurKeyAlt);
        (MarkKnownKey, MarkKnownKeyCtrl, MarkKnownKeyShift, MarkKnownKeyAlt) = (d.MarkKnownKey, d.MarkKnownKeyCtrl, d.MarkKnownKeyShift, d.MarkKnownKeyAlt);
        (IgnoreWordKey, IgnoreWordKeyCtrl, IgnoreWordKeyShift, IgnoreWordKeyAlt) = (d.IgnoreWordKey, d.IgnoreWordKeyCtrl, d.IgnoreWordKeyShift, d.IgnoreWordKeyAlt);
    }
    public void ResetReaderDefaults() => ResetSection(ConfigSection.Reader);
    public void ResetCaptureDefaults() => ResetSection(ConfigSection.Capture);
    public void ResetPublishDefaults() => ResetSection(ConfigSection.Publish);
    public void ResetConnectionDefaults() => ResetSection(ConfigSection.Connection);
    public void ResetPerformanceDefaults() => ResetSection(ConfigSection.Performance);

    public void ResetSetup()
    {
        (SetupStyle, DictionarySource, QuickGuideDismissed, StandaloneAnki, YomitanDictionaries) = (SetupStyle.Unset, DictionarySource.Auto, false, new(), new());
        ResetSection(ConfigSection.Popup | ConfigSection.Theme | ConfigSection.Mining | ConfigSection.Performance | ConfigSection.Controller | ConfigSection.Reader | ConfigSection.Capture | ConfigSection.Publish | ConfigSection.Connection);
    }

    public void Save() => DalamudServices.PluginInterface.SavePluginConfig(this);
}

/// <summary>Applies <see cref="PerformanceModel"/> presets and setup styles onto <see cref="Configuration"/>.</summary>
public static class PerformancePresets
{
    public static void Apply(Configuration c, PerformancePreset preset)
    {
        c.PerformancePreset = preset;
        if (preset == PerformancePreset.Custom) return;
        var v = PerformanceModel.ValuesFor(preset, PlatformInfo.Current.SupportsWebView2Overlay);
        c.UseWebViewPopup = v.UseWebViewPopup;
        if (v.UseWebViewPopup) c.FollowHachidoriTheme = true;
        if (preset == PerformancePreset.Low || c.SetupStyle is not (SetupStyle.KeepGsm or SetupStyle.Lightweight)) c.CaptureGif = v.CaptureGif;
        (c.EagerEncodeClips, c.VoiceBufferSeconds, c.LookupCacheSize, c.SegmentCacheSize, c.AudioCacheSize) = (v.EagerEncodeClips, v.VoiceBufferSeconds, v.LookupCacheSize, v.SegmentCacheSize, v.AudioCacheSize);
        (c.CacheLineScreenshots, c.MaxCachedScreenshots, c.CacheReplayAudio, c.MaxCachedReplayAudio) = (v.CacheLineScreenshots, v.MaxCachedScreenshots, v.CacheReplayAudio, v.MaxCachedReplayAudio);
        (c.MaxCachedClips, c.MaxConcurrentEncodes, c.HistorySize, c.GifWidth, c.GifFps, c.GifSeconds) = (v.MaxCachedClips, v.MaxConcurrentEncodes, v.HistorySize, v.GifWidth, v.GifFps, v.GifSeconds);
    }

    public static PerformancePreset Detect(Configuration c) => PerformanceModel.Detect(
        c.UseWebViewPopup, c.EagerEncodeClips, c.VoiceBufferSeconds, c.LookupCacheSize, c.SegmentCacheSize, c.AudioCacheSize,
        c.MaxCachedScreenshots, c.MaxCachedReplayAudio, c.MaxCachedClips, c.CaptureGif, c.MaxConcurrentEncodes, c.GifWidth, c.GifFps, c.GifSeconds);

    public static void ApplySetupStyle(Configuration c, SetupStyle style)
    {
        c.SetupStyle = style;
        if (style == SetupStyle.KeepGsm) (c.ScanModifier, c.PublishEnabled, c.CaptureScreenshot, c.RecordVoiceLines, c.CaptureGif, c.EagerEncodeClips) = (ScanModifier.Shift, true, false, false, false, false);
        else if (style == SetupStyle.Lightweight) (c.ScanModifier, c.PublishEnabled, c.CaptureScreenshot, c.RecordVoiceLines, c.CaptureGif, c.EagerEncodeClips) = (ScanModifier.Shift, false, true, true, false, false);
        else if (style == SetupStyle.FullMedia)
        {
            (c.ScanModifier, c.PublishEnabled, c.CaptureScreenshot, c.RecordVoiceLines, c.CaptureGif, c.EagerEncodeClips) = (ScanModifier.None, false, true, true, true, false);
            c.UseWebViewPopup = PlatformInfo.Current.SupportsWebView2Overlay;
            if (c.UseWebViewPopup) c.FollowHachidoriTheme = true;
        }
    }

    public static MemoryEstimate Estimate(Configuration c, bool supportsWebView2, double? viewportAspectRatio = null) => EstimateWith(c, supportsWebView2,
        new(c.UseWebViewPopup, c.CaptureGif, c.EagerEncodeClips, c.VoiceBufferSeconds, c.LookupCacheSize, c.SegmentCacheSize, c.AudioCacheSize,
            c.CacheLineScreenshots, c.MaxCachedScreenshots, c.CacheReplayAudio, c.MaxCachedReplayAudio, c.MaxCachedClips, c.MaxConcurrentEncodes, c.HistorySize, c.GifWidth, c.GifFps, c.GifSeconds),
        c.FollowHachidoriTheme, viewportAspectRatio);

    public static MemoryEstimate EstimateForPreset(Configuration c, PerformancePreset preset, bool supportsWebView2, double? viewportAspectRatio = null)
    {
        if (preset == PerformancePreset.Custom) return Estimate(c, supportsWebView2, viewportAspectRatio);
        var v = PerformanceModel.ValuesFor(preset, supportsWebView2);
        return EstimateWith(c, supportsWebView2, v with { CaptureGif = preset == PerformancePreset.Low || c.SetupStyle is not (SetupStyle.KeepGsm or SetupStyle.Lightweight) ? v.CaptureGif : c.CaptureGif }, v.UseWebViewPopup || c.FollowHachidoriTheme, viewportAspectRatio);
    }

    /// <summary>True when cards are cut from a live recording. Game files need no audio buffer.</summary>
    public static bool RecordsLiveAudio(Configuration c) => c is { RecordVoiceLines: true, VoiceSource: VoiceSource.LiveRecording, VoiceBgmMixMode: VoiceBgmMixMode.MatchInGame };

    private static MemoryEstimate EstimateWith(Configuration c, bool supportsWebView2, PerformancePresetValues v, bool followTheme, double? viewportAspectRatio) =>
        PerformanceModel.Estimate(supportsWebView2, v.UseWebViewPopup, followTheme, RecordsLiveAudio(c), v.VoiceBufferSeconds, v.CaptureGif, v.EagerEncodeClips, v.GifWidth, v.GifFps, v.GifSeconds, v.MaxCachedClips,
            c.CaptureScreenshot, v.CacheLineScreenshots, v.MaxCachedScreenshots, v.CacheReplayAudio, v.MaxCachedReplayAudio, v.LookupCacheSize, v.SegmentCacheSize, v.AudioCacheSize, v.MaxConcurrentEncodes,
            c.AnimationFormat switch { AnimationFormat.Avif => 0.10, AnimationFormat.Webp => 0.45, _ => 2.00 }, c.ScreenshotMaxWidth, c.ScreenshotQuality, c.GifWholeLine, c.GifMaxSeconds, viewportAspectRatio);
}
