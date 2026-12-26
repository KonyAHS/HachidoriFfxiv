using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.Text;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Publishing;
using HachidoriFfxiv.Rendering.Css;
using HachidoriFfxiv.Vocab;
using HachidoriFfxiv.WebView;

namespace HachidoriFfxiv.Ui;

public sealed partial class ConfigWindow : Window, IDisposable
{
    private static readonly Configuration Defaults = new();
    private static readonly XivChatType[] SelectableChannels =
    [
        XivChatType.NPCDialogue, XivChatType.NPCDialogueAnnouncements, XivChatType.Say, XivChatType.Shout,
        XivChatType.Yell, XivChatType.Party, XivChatType.Alliance, XivChatType.FreeCompany, XivChatType.TellIncoming,
        XivChatType.Ls1, XivChatType.CrossLinkShell1, XivChatType.Echo, XivChatType.SystemMessage,
    ];
    private static readonly (string Name, bool Talk, bool Battle, bool Popups, bool Chat)[] PublishPresets =
        [("Dialogue only", true, true, false, false), ("Dialogue & popups (recommended)", true, true, true, false), ("Everything including chat", true, true, true, true)];
    private static readonly (string Name, int Port)[] PublishPorts = [("Textractor", 6677), ("LunaTranslator", 2333), ("Agent", 9001)];
    private static readonly string[] ProviderNames = ["Gemini", "Groq", "OpenAI-compatible", "Ollama", "LM Studio", "Z.ai", "DeepL", "Codex (local CLI)", "Claude Code (local CLI)"];
    private static readonly GamepadButtons[] HoldChoices =
    [
        GamepadButtons.None, GamepadButtons.Select, GamepadButtons.Start, GamepadButtons.L3, GamepadButtons.R3,
        GamepadButtons.L3 | GamepadButtons.R3, GamepadButtons.L1 | GamepadButtons.R1, GamepadButtons.Select | GamepadButtons.DpadDown,
    ];
    private static readonly GamepadButtons[] QuickReplayChoices =
    [
        GamepadButtons.None, GamepadButtons.R3, GamepadButtons.L3, GamepadButtons.L1, GamepadButtons.R1, GamepadButtons.L2, GamepadButtons.R2,
        GamepadButtons.Select, GamepadButtons.L1 | GamepadButtons.R1, GamepadButtons.L2 | GamepadButtons.R2, GamepadButtons.L3 | GamepadButtons.R3,
        GamepadButtons.L1 | GamepadButtons.L3, GamepadButtons.R1 | GamepadButtons.L3, GamepadButtons.L1 | GamepadButtons.R3, GamepadButtons.R1 | GamepadButtons.R3,
        GamepadButtons.Select | GamepadButtons.L3, GamepadButtons.Select | GamepadButtons.R3, GamepadButtons.Select | GamepadButtons.DpadDown,
    ];
    private static readonly GamepadButtons[] BindChoices =
    [
        GamepadButtons.None, GamepadButtons.South, GamepadButtons.East, GamepadButtons.West, GamepadButtons.North,
        GamepadButtons.L1, GamepadButtons.R1, GamepadButtons.L2, GamepadButtons.R2, GamepadButtons.L3, GamepadButtons.R3,
    ];

    private enum KeybindRecordTarget { None, ControllerToggle, ReplayVoice, ToggleBlur, MarkKnown, IgnoreWord }
    private sealed record SettingEntry(string Tab, string Section, string Label, string Keywords, bool IsAdvanced, Action DrawControl);

    private readonly Configuration config;
    private readonly HachidoriService service;
    private readonly OfflineMode? offline;
    private readonly Fonts fonts;
    private readonly NativeTextHover nativeHover;
    private readonly TextPublisher publisher;
    private readonly PopupThemeProvider themes;
    private readonly MediaMiner media;
    private readonly Func<string> exportLogs;
    private readonly Action<byte[]> playAudio;
    private readonly Action? openStats, openReader, openPictures, triggerFreezeFrame, clearStats;
    private readonly Action<string?>? openSearchSample;
    private readonly WebViewPopupController? webView;
    private readonly GamepadNavigator? gamepad;
    private readonly MiningHighlightService? highlights;
    private readonly ConnectionDoctor doctor;
    private readonly AnkiFieldMapper ankiMapper;
    private readonly KeybindsTab keybindsTab;
    private readonly List<SettingEntry> catalog = [];
    private readonly Dictionary<string, Action> controls = new(StringComparer.Ordinal);
    private readonly bool[] recorderPrevKeys = new bool[256];
    private readonly ConcurrentQueue<Action> uiActions = new();
    private readonly FileDialogManager fileDialog = new();

    private string searchQuery = string.Empty, zipPathInput = string.Empty;
    private string? pendingSelectTab, confirmResetTab, mediaTest, jitenTest, exportedLog, yomitanNotice, lastYomitanJson, gsmNotice, ffmpegDownloadStatus;
    private bool jitenTesting, jitenTestError;
    private YomitanSettingsImport? lastYomitanImport;
    private ExpiringNotice resetNotice, dictionaryNotice;
    private bool confirmResetSetup, confirmClearStats, yomitanImporting, yomitanNoticeIsError, gsmImporting, gsmNoticeIsError, gsmImportedCardMapping, ffmpegDownloading, confirmRemoveOffline, customPublishSources, customPublishPort, keyRecorderDrawnThisFrame, keybindsTabDrawnThisFrame;
    private bool firstDraw = true;
    private KeybindRecordTarget recordingKeyTarget;

    private const string SetupTab = "Setup", PopupTab = "Popup", MiningTab = "Mining", ReaderTab = "Reader", PerformanceTab = "Performance", WebSocketsTab = "WebSockets", KeybindsTabName = "Keybinds";

    public ConfigWindow(
        Configuration config, HachidoriService service, OfflineMode? offline, Fonts fonts, NativeTextHover nativeHover,
        TextPublisher publisher, PopupThemeProvider themes, MediaMiner media, Func<string> exportLogs, Action<byte[]> playAudio,
        Action? openStats = null, Action<string?>? openSearchSample = null, Action? openReader = null, Action? openPictures = null,
        WebViewPopupController? webView = null, Action? triggerFreezeFrame = null, GamepadNavigator? gamepad = null, Action? clearStats = null,
        MiningHighlightService? highlights = null)
        : base("Hachidori Settings##hachidori-ffxiv-config")
    {
        (this.config, this.service, this.offline, this.fonts, this.nativeHover, this.publisher, this.themes, this.media, this.exportLogs, this.playAudio) =
            (config, service, offline, fonts, nativeHover, publisher, themes, media, exportLogs, playAudio);
        (this.openStats, this.openSearchSample, this.openReader, this.openPictures, this.webView, this.triggerFreezeFrame, this.gamepad, this.clearStats, this.highlights) =
            (openStats, openSearchSample, openReader, openPictures, webView, triggerFreezeFrame, gamepad, clearStats, highlights);
        doctor = new ConnectionDoctor(config, service, offline, media, webView);
        ankiMapper = new AnkiFieldMapper(config, service, media, () => Changed(true), StartBrowseYomitanSettingsImport, () => ImportGsmSettings());
        keybindsTab = new KeybindsTab(config, Changed, DrawKeyboardMouseKeybinds);
        Size = PlatformInfo.Current.IsSteamDeck ? new Vector2(680, 600) : new Vector2(720, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(500, 400), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        BuildSettingsRegistry();
    }

    private bool Advanced => config.AdvancedSettings;
    private DictionarySource ActiveSource => doctor.EffectiveSource();
    private void S(string key) => controls[key]();
    private void S(params string[] keys) { foreach (var k in keys) controls[k](); }
    public override void PostDraw() => fileDialog.Draw();
    public override void OnClose() { fileDialog.Reset(); recordingKeyTarget = KeybindRecordTarget.None; keybindsTab.CancelTransientState(); if (gamepad is not null) gamepad.SuppressToggleKey = false; }
    public void Dispose() { fileDialog.Reset(); doctor.Dispose(); }

    public override void Draw()
    {
        while (uiActions.TryDequeue(out var action)) action();
        keyRecorderDrawnThisFrame = false;
        keybindsTabDrawnThisFrame = false;
        var scale = ImGuiHelpers.GlobalScale;
        if (firstDraw) { firstDraw = false; pendingSelectTab = !config.QuickGuideDismissed && !service.Link.Connected && !service.UsingOffline ? SetupTab : PopupTab; }

        DrawHeaderBar(scale);
        DrawSearchAndToolbar(scale);
        if (resetNotice.TryGet(out var notice)) ImGui.TextColored(ConfigStyle.Good, notice);
        ImGui.Separator();

        if (!string.IsNullOrWhiteSpace(searchQuery)) { DrawSearchResults(scale); FinishKeyRecorderFrame(); return; }
        using (var tabs = ImRaii.TabBar("##settings-tabs", ImGuiTabBarFlags.FittingPolicyScroll))
        {
            if (tabs.Success)
            {
                DrawTab(SetupTab, null, DrawSetupTab, scale);
                DrawTab(PopupTab, () => { config.ResetPopupDefaults(); config.ResetThemeDefaults(); Changed(true); }, DrawPopupTab, scale);
                DrawTab(MiningTab, () => { config.ResetMiningDefaults(); media.RefreshFfmpegPath(); highlights?.NotifySettingsChanged(); ApplyPerformanceChange(); }, DrawMiningTab, scale);
                DrawTab(ReaderTab, () => { config.ResetReaderDefaults(); config.ResetCaptureDefaults(); Changed(true); }, DrawReaderTab, scale);
                DrawTab(PerformanceTab, () => { config.ResetPerformanceDefaults(); ApplyPerformanceChange(); }, DrawPerformanceTab, scale);
                DrawTab(WebSocketsTab, () => { config.ResetPublishDefaults(); Changed(true); }, DrawWebSocketsTab, scale);
                DrawTab(KeybindsTabName, () => { config.ResetControllerDefaults(); config.ResetKeybindsDefaults(); Changed(true); }, () => { keybindsTabDrawnThisFrame = true; keybindsTab.Draw(scale, Advanced); }, scale);
                pendingSelectTab = null;
            }
        }
        FinishKeyRecorderFrame();
    }

    private void FinishKeyRecorderFrame()
    {
        if (!keybindsTabDrawnThisFrame) keybindsTab.CancelTransientState();
        if (recordingKeyTarget == KeybindRecordTarget.None || keyRecorderDrawnThisFrame) return;
        recordingKeyTarget = KeybindRecordTarget.None;
        if (gamepad is not null) gamepad.SuppressToggleKey = false;
    }

    private void DrawHeaderBar(float scale)
    {
        var (link, pos, avail) = (service.Link, ImGui.GetCursorScreenPos(), ImGui.GetContentRegionAvail().X);
        var (pillCol, pillText, statusText) = !service.UsingOffline && link.Connected
            ? (ConfigStyle.Good, "CONNECTED", $"Hachidori v{link.HostVersion} · {link.DictionaryCount} dicts{(service.ReadsLocally ? " · read locally" : "")}")
            : service.UsingOffline && offline is { } off
                ? (ConfigStyle.Primary, "BUILT-IN", $"{off.Store.Manifest.Dictionaries.Count} local dict{(off.Store.Manifest.Dictionaries.Count == 1 ? "" : "s")} ready")
                : (ConfigStyle.Emphasis, "SETUP", "Choose a dictionary source in Setup");

        var btnGap = 4f * scale;
        var buttons = new List<(string Label, Action OnClick)>(4);
        if (openStats is not null) buttons.Add(("Stats", openStats));
        if (openSearchSample is not null) buttons.Add(("Search", () => openSearchSample(null)));
        if (openReader is not null) buttons.Add(("Reader", openReader));
        if (openPictures is not null) buttons.Add(("Pictures", openPictures));
        var buttonsW = buttons.Sum(static b => UiLayout.SmallButtonWidth(b.Label)) + Math.Max(0, buttons.Count - 1) * btnGap;
        var pillSize = ImGui.CalcTextSize(pillText) + new Vector2(14f * scale, 4f * scale);
        var singleRow = buttons.Count == 0 || pillSize.X + 128f * scale + buttonsW <= avail;

        ImGui.SetCursorScreenPos(pos + new Vector2(0, scale));
        ConfigStyle.StatusPill(pillText, pillCol);
        ImGui.SameLine(0, 8 * scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(UiLayout.TruncateToWidth(statusText, MathF.Max(40f * scale, avail - pillSize.X - 8f * scale - (singleRow && buttons.Count > 0 ? buttonsW + 10f * scale : 0f))));

        var row1H = MathF.Max(MathF.Max(ImGui.GetFrameHeight(), pillSize.Y + 2f * scale), ImGui.GetItemRectMax().Y - pos.Y);
        if (buttons.Count > 0 && singleRow)
        {
            ImGui.SetCursorScreenPos(new Vector2(pos.X + avail - buttonsW, pos.Y + MathF.Max(0f, (row1H - ImGui.GetFrameHeight()) * 0.5f)));
            for (var i = 0; i < buttons.Count; i++) { if (i > 0) ImGui.SameLine(0, btnGap); if (ImGui.SmallButton(buttons[i].Label)) buttons[i].OnClick(); }
            ImGui.SetCursorScreenPos(pos + new Vector2(0, row1H + 6 * scale)); ImGui.Dummy(Vector2.Zero);
        }
        else if (buttons.Count > 0)
        {
            ImGui.SetCursorScreenPos(pos + new Vector2(0, row1H + 4 * scale));
            for (var i = 0; i < buttons.Count; i++) { if (i > 0) UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(buttons[i].Label), btnGap); if (ImGui.SmallButton(buttons[i].Label)) buttons[i].OnClick(); }
            ImGui.Spacing();
        }
        else { ImGui.SetCursorScreenPos(pos + new Vector2(0, row1H + 6 * scale)); ImGui.Dummy(Vector2.Zero); }
    }

    private void DrawSearchAndToolbar(float scale)
    {
        float avail = ImGui.GetContentRegionAvail().X, advW = UiLayout.CheckboxWidth("Show advanced"), gap = 8f * scale;
        var clearW = searchQuery.Length > 0 ? MathF.Max(ImGui.GetFrameHeight(), UiLayout.ButtonWidth("×")) : 0f;
        var clearReserve = clearW > 0 ? clearW + 4f * scale : 0f;
        var singleRow = avail - advW - clearReserve - gap >= 140f * scale;
        ImGui.SetNextItemWidth(MathF.Max(120f * scale, avail - clearReserve - (singleRow ? advW + gap : 0f)));
        ImGui.InputTextWithHint("##settings-search", "Search all settings…", ref searchQuery, 128);
        if (clearW > 0) { ImGui.SameLine(0, 4 * scale); if (ImGui.Button("×##clear-search", new Vector2(clearW, 0))) searchQuery = string.Empty; }
        if (singleRow) ImGui.SameLine(0, gap);
        var advanced = config.AdvancedSettings;
        if (ImGui.Checkbox("Show advanced", ref advanced)) { config.AdvancedSettings = advanced; config.Save(); }
        UiLayout.Tooltip("Show fine-tuning controls in every tab. Search always finds every setting.");
    }

    private void DrawSearchResults(float scale)
    {
        var tokens = searchQuery.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = catalog.Where(it => tokens.All(t => it.Label.Contains(t, StringComparison.OrdinalIgnoreCase) || it.Section.Contains(t, StringComparison.OrdinalIgnoreCase) || it.Tab.Contains(t, StringComparison.OrdinalIgnoreCase) || it.Keywords.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
        ImGui.TextDisabled($"{matches.Count} matching setting{(matches.Count == 1 ? "" : "s")}");
        ImGui.SameLine(); if (ImGui.SmallButton("Back to tabs")) searchQuery = string.Empty;
        ImGui.Spacing();
        using var scroll = ImRaii.Child("##search-results-scroll", Vector2.Zero, false);
        if (!scroll.Success) return;
        if (matches.Count == 0) { ImGui.TextDisabled($"No settings match “{searchQuery}”."); return; }

        string? lastGroup = null;
        for (var i = 0; i < matches.Count; i++)
        {
            var e = matches[i];
            var group = $"{e.Tab} › {e.Section}";
            if (group != lastGroup)
            {
                if (lastGroup is not null) { ImGui.Spacing(); ImGui.Separator(); ImGui.Spacing(); }
                lastGroup = group;
                ImGui.TextColored(ConfigStyle.Primary, group); ImGui.SameLine(0, 10 * scale);
                using (ImRaii.PushId($"jump-{i}")) if (ImGui.SmallButton($"Open {e.Tab}")) { pendingSelectTab = e.Tab; searchQuery = string.Empty; }
            }
            using var id = ImRaii.PushId($"sr-{i}");
            using (ImRaii.PushIndent(10 * scale))
            {
                e.DrawControl();
                if (e.IsAdvanced && !Advanced) { ImGui.SameLine(0, 8 * scale); ImGui.TextColored(ConfigStyle.Emphasis, "advanced"); }
            }
        }
    }

    private void DrawTab(string name, Action? resetAction, Action drawBody, float scale)
    {
        using var tab = ImRaii.TabItem(name, pendingSelectTab == name ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
        if (!tab.Success) return;
        var footerH = resetAction is not null ? ImGui.GetFrameHeightWithSpacing() + 6 * scale : 0f;
        using (var scroll = ImRaii.Child($"##tab-scroll-{name}", new Vector2(0, Math.Max(120 * scale, ImGui.GetContentRegionAvail().Y - footerH)), false))
            if (scroll.Success) { ImGui.Spacing(); drawBody(); ImGui.Spacing(); }
        if (resetAction is null) return;
        ImGui.Separator();
        var armed = confirmResetTab == name;
        var confirmed = ConfigStyle.ConfirmButton($"Reset {name} defaults##reset-{name}", $"Click again to confirm##reset-{name}", ref armed, new(0.75f, 0.25f, 0.25f, 0.95f), new(0.22f, 0.22f, 0.27f, 0.9f), small: true, tooltip: "Right-click any slider to reset just that single value.");
        confirmResetTab = armed ? name : null;
        if (confirmed) { resetAction(); resetNotice.Set($"Reset {name} settings to defaults."); }
    }

    private static bool Section(string id, string title, bool defaultOpen = true, Vector4? accent = null)
    {
        using var textCol = ImRaii.PushColor(ImGuiCol.Text, accent ?? ConfigStyle.Primary);
        ImGui.Spacing();
        var open = ImGui.CollapsingHeader($"{title}###sec-{id}", defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        if (open) ImGui.Spacing();
        return open;
    }

    private static void AdvancedDivider() => ConfigStyle.SubHeading("Advanced", ConfigStyle.Muted);

    private void Combo(string label, int index, string[] items, Action<int> onPick, float width = 240f, float minW = 110f, string? help = null)
    {
        index = Math.Clamp(index, 0, Math.Max(0, items.Length - 1));
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, width, minW, hasHelpMarker: help is not null));
        if (ImGui.Combo(label, ref index, items, items.Length)) onPick(index);
        if (help is not null) HelpMarker(help);
    }

    private void TextInput(string label, Func<string> get, Action<string> set, int maxLen, float width = 240f, float minW = 110f, string? hint = null, ImGuiInputTextFlags flags = ImGuiInputTextFlags.None, Action? onCommit = null, string? help = null, bool trim = true)
    {
        var val = get();
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, width, minW, hasHelpMarker: help is not null));
        if (hint is not null ? ImGui.InputTextWithHint(label, hint, ref val, maxLen, flags) : ImGui.InputText(label, ref val, maxLen, flags))
            set(trim ? val.Trim() : val);
        if (ImGui.IsItemDeactivatedAfterEdit()) (onCommit ?? config.Save)();
        if (help is not null) HelpMarker(help);
    }

    private void NumberInt(string label, Func<int> get, Action<int> set, int min, int max, int defaultValue, string? help = null, Action? deferSave = null)
    {
        var val = get();
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 240f, 120f, hasHelpMarker: help is not null));
        var changed = ImGui.SliderInt(label, ref val, min, max);
        var (deact, reset) = (ImGui.IsItemDeactivatedAfterEdit(), ImGui.IsItemClicked(ImGuiMouseButton.Right));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Ctrl+click to type ({min}–{max}). Right-click resets to {defaultValue}.");
        if (help is not null) HelpMarker(help);
        if (reset) { set(defaultValue); deferSave?.Invoke(); } else if (changed) set(Math.Clamp(val, min, max));
        if (deact) deferSave?.Invoke();
    }

    private void NumberFloat(string label, Func<float> get, Action<float> set, float min, float max, float defaultValue, string format = "%.2f", string? unit = null, string? help = null, Action? deferSave = null)
    {
        var val = get();
        var defText = defaultValue.ToString(format.Contains(".0") ? "0" : format.Contains(".1") ? "0.0" : "0.00", CultureInfo.InvariantCulture);
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 240f, 120f, hasHelpMarker: help is not null));
        var changed = ImGui.SliderFloat(label, ref val, min, max, unit is not null ? $"{format} {unit}" : format);
        var (deact, reset) = (ImGui.IsItemDeactivatedAfterEdit(), ImGui.IsItemClicked(ImGuiMouseButton.Right));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Ctrl+click to type ({min:0.##}–{max:0.##}). Right-click resets to {defText}{(unit is not null ? $" {unit}" : "")}.");
        if (help is not null) HelpMarker(help);
        if (reset) { set(defaultValue); deferSave?.Invoke(); } else if (changed) set(Math.Clamp(val, min, max));
        if (deact) deferSave?.Invoke();
    }

    private void PortInput(string label, Func<int> get, Action<int> set, int defaultValue)
    {
        var val = get();
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 120f, 80f));
        if (ImGui.InputInt(label, ref val, 0, 0) && val is >= 1 and <= 65535) set(val);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) set(defaultValue);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Right-click resets to {defaultValue}.");
    }

    private void Changed(bool changed)
    {
        if (!changed) return;
        config.PerformancePreset = PerformancePresets.Detect(config);
        config.Save(); fonts.Refresh(); service.ClearCache(); webView?.NotifySettingsChanged();
    }

    private void ApplyPerformanceChange()
    {
        config.PerformancePreset = PerformancePresets.Detect(config);
        config.Save(); service.TrimCaches(); media.ApplyPerformanceSettings(); webView?.NotifySettingsChanged();
    }

    private void Checkbox(string label, Func<bool> get, Action<bool> set) { var v = get(); if (ImGui.Checkbox(label, ref v)) { set(v); Changed(true); } }
    private void FlowCheckbox(string label, Func<bool> get, Action<bool> set, float gap) { UiLayout.FlowSameLine(UiLayout.CheckboxWidth(label), gap); Checkbox(label, get, set); }
    private void Toggle(string label, bool value, Action<bool> set) { if (ImGui.Checkbox(label, ref value)) { set(value); config.PerformancePreset = PerformancePresets.Detect(config); config.Save(); } }

    private static void HelpMarker(string text)
    {
        UiLayout.FlowText("(?)");
        ImGui.TextDisabled("(?)");
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(MathF.Min(360f * UiLayout.TextScale, MathF.Max(200f, ImGui.GetMainViewport().Size.X * 0.45f)));
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static string? PreferredImGuiDialogStartPath() =>
        PlatformInfo.Current.HostDownloadsWindows is { Length: > 0 } dl && Directory.Exists(dl) ? dl
        : PlatformInfo.Current.HostHomeWindows is { Length: > 0 } home && Directory.Exists(home) ? home : null;

    private void BrowseFiles(string title, string imguiFilter, int maxSelect, string? startDir, Func<IReadOnlyList<string>> winPicker, Action<IReadOnlyList<string>> onPicked, Action? onFinished = null)
    {
        if (PlatformInfo.Current.IsWine)
        {
            fileDialog.OpenFileDialog(title, imguiFilter, (ok, paths) => { if (ok && paths is { Count: > 0 }) onPicked(paths); onFinished?.Invoke(); }, maxSelect, startDir ?? PreferredImGuiDialogStartPath(), isModal: false);
            return;
        }
        _ = Task.Run(() => { try { var picked = winPicker(); if (picked.Count > 0) onPicked(picked); } finally { if (onFinished is not null) uiActions.Enqueue(onFinished); } });
    }

    private void StartBrowseZipImport()
    {
        if (offline is null || offline.Importing) return;
        BrowseFiles("Select Yomitan Dictionary (.zip)", "Yomitan Dictionary{.zip},.*", 0, null, () => FilePicker.PickZipFiles(),
            paths => _ = Task.Run(async () => { if (offline is null || offline.Importing) return; await offline.ImportZipsAsync(paths).ConfigureAwait(false); service.ClearCache(); doctor.RunNow(); }));
    }

    private void StartBrowseYomitanSettingsImport()
    {
        if (yomitanImporting) return;
        if (!PlatformInfo.Current.IsWine) yomitanImporting = true;
        BrowseFiles("Select Yomitan Settings Export (.json)", "Yomitan Settings{.json},.*", 1, null,
            () => FilePicker.PickJsonFile("Select Yomitan Settings Export (.json)", "Yomitan Settings (*.json)") is { Length: > 0 } p ? [p] : [],
            paths => { var p = PlatformInfo.Current.NormalizeHostPath(paths[0]); if (p.Length > 0) { yomitanImporting = true; _ = Task.Run(() => ImportYomitanSettingsFromFile(p)); } },
            onFinished: PlatformInfo.Current.IsWine ? null : () => { if (!yomitanImporting) return; });
    }

    private void StartBrowseGsmConfigImport()
    {
        if (gsmImporting) return;
        if (!PlatformInfo.Current.IsWine) gsmImporting = true;
        var startDir = PlatformInfo.Current.HostConfigWindows is { } cfg && Directory.Exists(cfg) ? cfg : null;
        BrowseFiles("Select GameSentenceMiner config.json", "GSM Config{.json},.*", 1, startDir,
            () => FilePicker.PickJsonFile("Select GameSentenceMiner config.json", "GSM Config (config.json)") is { Length: > 0 } p ? [p] : [],
            paths => uiActions.Enqueue(() => ImportGsmSettings(paths[0])), onFinished: () => gsmImporting = false);
    }

    private void ImportYomitanSettingsFromFile(string path)
    {
        try
        {
            if (new FileInfo(path).Length > YomitanSettingsImporter.MaxSettingsFileBytes)
                throw new InvalidDataException("This file is too large for a Yomitan settings export (it looks like a Dictionary Collection database dump). Export Settings JSON from Yomitan → Settings → Backup → Export Settings, and import dictionary .zip files with Import Yomitan .zip…");
            var json = File.ReadAllText(path);
            uiActions.Enqueue(() => { try { ApplyYomitanSettings(json, null); } catch (Exception ex) { (yomitanNotice, yomitanNoticeIsError) = ($"Yomitan import failed: {ex.Message}", true); } });
        }
        catch (Exception ex) { uiActions.Enqueue(() => (yomitanNotice, yomitanNoticeIsError) = ($"Yomitan import failed: {ex.Message}", true)); }
        finally { uiActions.Enqueue(() => yomitanImporting = false); }
    }

    private void ApplyYomitanSettings(string json, int? profileIndex)
    {
        var parsed = YomitanSettingsImporter.Parse(json, profileIndex);
        (lastYomitanJson, lastYomitanImport) = (json, parsed);
        if (!string.IsNullOrWhiteSpace(parsed.AnkiConnectUrl)) config.AnkiConnectUrl = parsed.AnkiConnectUrl;
        if (!string.IsNullOrWhiteSpace(parsed.AnkiConnectApiKey)) config.AnkiConnectApiKey = parsed.AnkiConnectApiKey;
        if (YomitanSettingsImporter.ApplyToStandalone(parsed, config.StandaloneAnki)) config.AnkiTemplateId = StandaloneDictionaries.StandaloneTemplateId;
        if (!string.IsNullOrWhiteSpace(parsed.SentenceAudioField)) config.SentenceAudioField = parsed.SentenceAudioField;
        if (!string.IsNullOrWhiteSpace(parsed.GifField)) config.GifField = parsed.GifField;
        if (!string.IsNullOrWhiteSpace(parsed.TranslationField)) config.TranslationField = parsed.TranslationField;
        if (parsed.ScanLength is { } len) config.ScanLength = len;
        if (parsed.MaxResults is { } mr) config.MaxResults = mr;
        if (parsed.MaxPopupDepth is { } depth) config.MaxPopupDepth = depth;
        if (parsed.ScanModifierName is { Length: > 0 } modName && Enum.TryParse<ScanModifier>(modName, out var mod)) config.ScanModifier = mod;
        if (parsed.Dictionaries.Count > 0) config.YomitanDictionaries = parsed.Dictionaries.Select(static d => new YomitanDictionaryHint { Name = d.Name, Alias = d.Alias, Enabled = d.Enabled }).ToList();

        var summary = YomitanSettingsImporter.FormatSummary(parsed, config.StandaloneAnki, offline?.ApplyYomitanDictionaryOrder() ?? 0);
        config.Save(); service.ClearCache(); ankiMapper.SetStatus(parsed.HasAnkiMapping ? summary : null); ankiMapper.Refresh(); doctor.RunNow();
        (yomitanNotice, yomitanNoticeIsError) = (summary, false);
    }

    private void ImportGsmSettings(string? customPath = null)
    {
        try
        {
            var path = !string.IsNullOrWhiteSpace(customPath) ? PlatformInfo.Current.NormalizeHostPath(customPath) : Translator.FindGsmConfigPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("GSM's config.json was not found.", path ?? "config.json");
            var gsm = GsmAnkiImporter.ParseFile(path);
            List<string> parts = [];
            if (gsm.HasAiSection) parts.Add(media.Translator.ImportFromGsm(path).TrimEnd('.'));
            else if (string.IsNullOrWhiteSpace(config.FfmpegPath) && Translator.FindGsmFfmpeg(Path.GetDirectoryName(path)!) is { } gsmFfmpeg) config.FfmpegPath = gsmFfmpeg;

            if (gsm.HasAnkiSection)
            {
                if (!string.IsNullOrWhiteSpace(gsm.AnkiConnectUrl)) config.AnkiConnectUrl = gsm.AnkiConnectUrl;
                if (!string.IsNullOrWhiteSpace(gsm.SentenceAudioField)) config.SentenceAudioField = gsm.SentenceAudioField;
                if (!string.IsNullOrWhiteSpace(gsm.GifField)) { config.GifField = gsm.GifField; config.GifReplacesScreenshot = !gsm.SeparateGifField; }
                if (!string.IsNullOrWhiteSpace(gsm.TranslationField)) config.TranslationField = gsm.TranslationField;
                var (ankiSummary, missingDeck) = GsmAnkiImporter.ApplyToStandalone(gsm, config.StandaloneAnki, ankiMapper.DefaultDeck);
                if (!missingDeck && gsm.MappedFields > 0 && !string.IsNullOrWhiteSpace(config.StandaloneAnki.Model) && (config.DictionarySource == DictionarySource.BuiltIn || config.StandaloneAnki.PreferStandalone))
                    (config.StandaloneAnki.PreferStandalone, config.AnkiTemplateId) = (true, StandaloneDictionaries.StandaloneTemplateId);
                if (ankiSummary.Length > 0) parts.Add(ankiSummary);
            }
            var summary = parts.Count > 0 ? string.Join(" · ", parts) + "." : "Imported GSM settings.";
            media.RefreshFfmpegPath(); config.Save(); service.ClearCache(); ankiMapper.SetStatus(gsm.MappedFields > 0 ? summary : null); ankiMapper.Refresh(); doctor.RunNow();
            (gsmNotice, gsmNoticeIsError, gsmImportedCardMapping, mediaTest) = (summary, false, gsm.MappedFields > 0, summary);
        }
        catch (Exception ex) { (gsmNotice, gsmNoticeIsError, gsmImportedCardMapping, mediaTest) = ($"Import failed: {ex.Message}", true, false, $"Import failed: {ex.Message}"); }
    }

    private void StartManagedFfmpegDownload()
    {
        if (ffmpegDownloading) return;
        (ffmpegDownloading, ffmpegDownloadStatus) = (true, "Starting FFmpeg download…");
        var dir = DalamudServices.PluginInterface.GetPluginConfigDirectory();
        _ = Task.Run(async () =>
        {
            try { config.FfmpegPath = await Ffmpeg.DownloadManagedAsync(dir, msg => ffmpegDownloadStatus = msg).ConfigureAwait(false); config.Save(); media.RefreshFfmpegPath(); ffmpegDownloadStatus = "FFmpeg installed and ready."; doctor.RunNow(); }
            catch (Exception ex) { ffmpegDownloadStatus = $"FFmpeg download failed: {ex.Message}"; }
            finally { ffmpegDownloading = false; }
        });
    }

    private async Task TestTranslationAsync()
    {
        try { mediaTest = $"Translation OK: {await media.Translator.TranslateAsync("冒険者さん、ちょっと手を貸してもらえないかな？", ["この辺りで魔物が増えているらしい。"], "村人", "FINAL FANTASY XIV").ConfigureAwait(false)}"; }
        catch (Exception ex) { mediaTest = $"Translation failed: {ex.Message}"; }
    }

    private async Task PreviewTtsAsync()
    {
        try
        {
            var (audio, ext, mixedOst, bgm) = await media.TestTtsAsync("冒険者さん、こんにちは。").ConfigureAwait(false);
            playAudio(audio);
            mediaTest = mixedOst && bgm is not null
                ? $"Playing TTS + OST: {audio.Length / 1024} KB {ext} ({bgm.DisplayName} @ {(int)(bgm.ElapsedSeconds / 60)}:{(int)(bgm.ElapsedSeconds % 60):00})."
                : $"Playing TTS{(config.TtsInjectOst ? " without OST (no game music to mix in)" : "")}: {audio.Length / 1024} KB {ext}.";
        }
        catch (Exception ex) { mediaTest = $"TTS failed: {ex.Message}"; }
    }

    private async Task TestJitenAsync()
    {
        if (highlights is null || jitenTesting) return;
        (jitenTesting, jitenTest, jitenTestError) = (true, "Testing Jiten.moe connection…", false);
        try
        {
            var (ok, msg) = await highlights.Jiten.PingAsync().ConfigureAwait(false);
            (jitenTest, jitenTestError) = (msg, !ok);
            if (ok) highlights.NotifySettingsChanged();
        }
        catch (Exception ex) { (jitenTest, jitenTestError) = ($"Jiten test failed: {ex.Message}", true); }
        finally { jitenTesting = false; }
    }
}
