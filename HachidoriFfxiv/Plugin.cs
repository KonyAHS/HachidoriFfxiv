using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Audio;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Publishing;
using HachidoriFfxiv.Stats;
using HachidoriFfxiv.Ui;
using HachidoriFfxiv.Vocab;
using HachidoriFfxiv.WebView;
using Newtonsoft.Json;

namespace HachidoriFfxiv;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/hachidori", LegacyCommand = "/hoshi";
    private const int UpcomingLines = 8;

    private readonly WindowSystem windows = new("HachidoriFfxiv");
    private readonly Configuration config;
    private readonly HachidoriService service;
    private readonly OfflineMode? offline;
    private readonly AudioPlayer audio;
    private readonly Fonts fonts;
    private readonly TextCapture capture;
    private readonly NativeTextHover nativeHover;
    private readonly TextPublisher publisher;
    private readonly PopupManager popups;
    private readonly WebViewPopupController webView;
    private readonly StoryText story;
    private readonly MediaMiner media;
    private readonly MiningHighlightService highlights;
    private readonly StatsTracker stats;
    private readonly KechimochiSync kechimochiSync;
    private readonly FfxivMsqResolver msqResolver;
    private readonly AnkiCardFeed ankiFeed;
    private readonly DialogueBacklog backlog;
    private readonly GamepadNavigator gamepad;
    private readonly VoicedDialogueBlurOverlay voicedBlur;
    private readonly FreezeFrameOverlay freezeFrame;
    private readonly ReaderWindow reader;
    private readonly SearchWindow search;
    private readonly StatsWindow statsWindow;
    private readonly ConfigWindow configWindow;
    private long storyLine;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        DalamudServices.Initialize(pluginInterface);
        var cfgDir = DalamudServices.PluginInterface.GetPluginConfigDirectory();
        Ffmpeg.PluginConfigDirectory = cfgDir;
        DiagnosticLog.Forward = (lvl, msg) => { if (lvl >= DiagLevel.Error) DalamudServices.Log.Error("HachidoriFfxiv {Message}", msg); else DalamudServices.Log.Warning("HachidoriFfxiv {Message}", msg); };
        DiagnosticLog.StartSession(Path.Combine(cfgDir, "logs"), BuildStamp.Collect(pluginInterface));
        DiagnosticLog.CaptureUnobservedTasks(true);
        var p = PlatformInfo.Current;
        DiagnosticLog.Milestone("plugin", $"Starting plugin on {p.DisplayName} (wine={p.IsWine}, steamDeck={p.IsSteamDeck}, gamescope={p.IsGamescope}, dcomp={p.IsDirectCompositionAvailable}).");
        DalamudServices.PluginInterface.UiBuilder.DisableCutsceneUiHide = true;

        config = LoadConfiguration();
        if (config.Migrate()) config.Save();
        service = new HachidoriService(config);

        LocalBackend? localBackend = null;
        if (DalamudServices.PluginInterface.AssemblyLocation.DirectoryName is { } assemblyDir)
        {
            offline = new OfflineMode(config, service.Link, Path.Combine(cfgDir, "offline"), assemblyDir);
            localBackend = new LocalBackend(offline, service.Http, () => service.Options);
        }
        service.AttachOffline(localBackend, new OfflineAnkiMiner(
            () => config.StandaloneAnki.PreferStandalone && offline is not null ? offline.EffectiveSnapshot : service.Snapshot,
            () => offline is { Ready: true } o ? o.Loaded() : null, service.Http, () => service.UsingOffline));

        (audio, fonts, capture, nativeHover) = (new AudioPlayer(config), new Fonts(config), new TextCapture(config), new NativeTextHover(config));
        (publisher, popups) = (new TextPublisher(config, capture), new PopupManager(config, service, audio, fonts));
        story = new StoryText(Path.Combine(cfgDir, "story-text.bin"));
        media = new MediaMiner(config, capture, story, () => !string.IsNullOrWhiteSpace(config.AnkiConnectApiKey) ? config.AnkiConnectApiKey.Trim() : service.AnkiApiKey);
        highlights = new MiningHighlightService(
            new MiningHighlightSettings
            {
                Enabled = () => config.MiningHighlightEnabled,
                Source = () => config.MiningHighlightSource,
                JitenApiUrl = () => config.JitenApiUrl,
                JitenApiKey = () => config.JitenApiKey,
                Mode = () => config.MiningHighlightMode,
                Style = () => config.MiningHighlightStyle,
                IPlusOneColor = () => config.MiningHighlightIPlusOneColor,
                UnknownColor = () => config.MiningHighlightUnknownColor,
                DueColor = () => config.MiningHighlightDueColor,
                LearningColor = () => config.MiningHighlightLearningColor,
                HighlightDueAndLeeches = () => config.MiningHighlightDueAndLeeches,
                HighlightLearning = () => config.MiningHighlightLearning,
                IgnoreProperNouns = () => config.MiningHighlightIgnoreProperNouns,
                IgnoreKatakana = () => config.MiningHighlightIgnoreKatakana,
                MaxFrequencyRank = () => config.MiningHighlightMaxFrequency,
                AnkiKnownWordsQuery = () => config.AnkiKnownWordsQuery,
                SyncKnownToJiten = () => config.MiningHighlightSyncKnownToJiten,
                SyncIgnoreToJiten = () => config.MiningHighlightSyncIgnoreToJiten,
                InitialKnownWords = () => config.MiningHighlightKnownWords,
                OnKnownWordsChanged = words => { config.MiningHighlightKnownWords = words.ToList(); config.Save(); },
                InitialIgnoredWords = () => config.MiningHighlightIgnoredWords,
                OnIgnoredWordsChanged = words => { config.MiningHighlightIgnoredWords = words.ToList(); config.Save(); },
            },
            media.Anki,
            text => service.Link.Connected || offline?.Ready == true ? service.SegmentAsync(text) : Task.FromResult<IReadOnlyList<WordSpan>>([]));
        service.WordMined += highlights.RecordMined;
        nativeHover.MiningHighlights = highlights.GetHighlights;
        nativeHover.MiningHighlightsActive = ShouldDisplayHighlights;
        audio.PlaybackTracker = media.PluginAudio;
        stats = new StatsTracker(Path.Combine(cfgDir, "stats"),
            text => service.Link.Connected || offline?.Ready == true ? service.SegmentAsync(text) : Task.FromResult<IReadOnlyList<WordSpan>>([]),
            options: new StatsTrackerOptions { GameTitle = () => config.DocumentTitle, DayStartHour = () => config.StatsDayStartHour, UseRubiAdaptiveTime = () => config.StatsUseRubiAdaptiveTime, WriteHistoryCsv = () => config.StatsWriteHistoryCsv, WriteTidepoolSqlite = () => config.StatsWriteTidepoolSqlite });
        kechimochiSync = new KechimochiSync(stats.DailyTotals, () => stats.Version,
            () => new KechimochiSyncSettings(config.KechimochiSyncEnabled, config.KechimochiUrl, config.KechimochiTitle, config.KechimochiActivityType));
        capture.LineCaptured += OnLineCapturedForStats;
        (msqResolver, ankiFeed, popups.Media, popups.Stats, popups.Highlights) = (new FfxivMsqResolver(DalamudServices.DataManager), new AnkiCardFeed(media.Anki), media, stats, highlights);
        webView = new WebViewPopupController(config, service, offline, cfgDir, () => media, () => stats, () => popups.NpcImages.Available, (expr, reading) => popups.QueueNpcCapture(expr, reading), _ => { if (configWindow is not null) configWindow.IsOpen = true; });
        popups.WebView = webView;
        nativeHover.ChatLinesChanged += OnChatLinesChanged;

        (backlog, voicedBlur) = (new DialogueBacklog(config, capture, media, popups, service, audio, fonts, highlights), new VoicedDialogueBlurOverlay(config, media, popups));
        popups.OnVocabActionNotice = msg => backlog.ShowNotice(msg, 1.6);
        popups.OnMiningNotice = webView.OnMiningNotice = (msg, seconds) => _ = DalamudServices.Framework.RunOnFrameworkThread(() => backlog.ShowNotice(msg, seconds));
        webView.AttachVocabActions(
            () => config.MiningHighlightEnabled && config.MiningHighlightShowKnownButton,
            () => config.MiningHighlightEnabled && config.MiningHighlightShowIgnoreButton,
            () => config.MiningHighlightSyncKnownToJiten,
            () => config.MiningHighlightSyncIgnoreToJiten,
            highlights.GetKnownWords,
            highlights.GetIgnoredWords,
            (expr, reading) => { var added = highlights.ToggleKnownWord(expr, reading); backlog.ShowNotice(added ? $"Marked {expr} as known" : $"Removed {expr} from known", 1.6); },
            (expr, reading) => { var added = highlights.ToggleIgnoreWord(expr, reading); backlog.ShowNotice(added ? $"Ignored {expr}" : $"Un-ignored {expr}", 1.6); });
        highlights.UserWordListsChanged += webView.NotifyVocabActionsChanged;
        gamepad = new GamepadNavigator(config, popups, nativeHover, service, capture, backlog, toggleBlur: () => backlog.ShowNotice(voicedBlur.ToggleFromController(), 1.8), highlights: highlights);
        nativeHover.SuppressAddonHover = voicedBlur.IsAddonBlurred;
        (reader, search) = (new ReaderWindow(config, capture, popups, fonts, voicedBlur.IsLineBlurred, highlights, ShouldDisplayHighlights), new SearchWindow(config, popups, fonts, highlights));
        (freezeFrame, statsWindow) = (new FreezeFrameOverlay(config, nativeHover, service, popups, text => search.SetText(text), highlights), new StatsWindow(config, stats, kechimochiSync, ankiFeed, popups, fonts, msqResolver));
        configWindow = new ConfigWindow(config, service, offline, fonts, nativeHover, publisher, popups.Themes, media, ExportLogs, audio.Play,
            openStats: statsWindow.Toggle, openSearchSample: sample => { if (sample is not null) search.SetText(sample); else search.Toggle(); },
            openReader: () => { reader.Pinned = true; config.ReaderEnabled = true; reader.IsOpen = true; config.Save(); },
            openPictures: popups.NpcImages.Open, webView: webView, triggerFreezeFrame: freezeFrame.Toggle, gamepad: gamepad, clearStats: stats.ClearAll, highlights: highlights);

        foreach (Window w in new Window[] { reader, search, statsWindow, configWindow, popups.NpcImages, freezeFrame }) windows.AddWindow(w);
        DalamudServices.CommandManager.AddHandler(Command, new CommandInfo(OnCommand) { HelpMessage = "Open Hachidori for FFXIV settings. /hachidori help lists more commands." });
        DalamudServices.CommandManager.AddHandler(LegacyCommand, new CommandInfo(OnCommand) { HelpMessage = "Alias for /hachidori.", ShowInHelp = false });
        DalamudServices.PluginInterface.UiBuilder.Draw += Draw;
        DalamudServices.PluginInterface.UiBuilder.OpenConfigUi += configWindow.Toggle;

        if (!config.FirstRunCompleted)
        {
            if (p.IsSteamDeck) { PerformancePresets.Apply(config, PerformancePreset.Low); media.ApplyPerformanceSettings(); }
            else if (!p.SupportsWebView2Overlay) config.UseWebViewPopup = false;
            config.FirstRunCompleted = true; config.Save(); configWindow.IsOpen = true;
        }
    }

    private static Configuration LoadConfiguration()
    {
        if (DalamudServices.PluginInterface.GetPluginConfig() is Configuration current) return current;
        var legacy = Path.Combine(DalamudServices.PluginInterface.ConfigFile.DirectoryName!, "Hoshidori.json");
        if (File.Exists(legacy) && !DalamudServices.PluginInterface.ConfigFile.Exists)
            try
            {
                if (JsonConvert.DeserializeObject<Configuration>(File.ReadAllText(legacy), new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None }) is { } migrated)
                    { DalamudServices.PluginInterface.SavePluginConfig(migrated); return migrated; }
            }
            catch (Exception ex) { DiagnosticLog.Fault("plugin", ex, "Could not migrate the previous plugin settings"); }
        return new Configuration();
    }

    private bool IsMiningModeActive() =>
        gamepad?.Active == true || freezeFrame?.Active == true || backlog?.Open == true || IsScanModifierHeld();

    private bool IsScanModifierHeld() => config.ScanModifier switch
    {
        ScanModifier.Shift => NativeInput.IsGameForeground() && NativeInput.IsOsKeyDown(NativeInput.VkShift),
        ScanModifier.Ctrl => NativeInput.IsGameForeground() && NativeInput.IsOsKeyDown(NativeInput.VkControl),
        ScanModifier.Alt => NativeInput.IsGameForeground() && NativeInput.IsOsKeyDown(NativeInput.VkMenu),
        _ => false,
    };

    private bool ShouldDisplayHighlights() =>
        highlights.Active && (!config.MiningHighlightOnlyInMiningMode || IsMiningModeActive());

    private void OnLineCapturedForStats(GameLine line)
    {
        stats.RecordLine(line.Source.ToString(), line.Speaker, line.Text, line.Time);
        if (line.Source is LineSource.Talk or LineSource.BattleTalk or LineSource.Manual) highlights.Prewarm(line.Text);
        if (line.Source is LineSource.Talk or LineSource.BattleTalk) _ = FollowStoryAsync(line);
    }

    /// <summary>Splits the scene's next lines into words while this one is being read. They only go to the dictionary, never to an online service.</summary>
    private async Task FollowStoryAsync(GameLine line)
    {
        Volatile.Write(ref storyLine, line.Id);
        var prepare = config.PrepareUpcomingLines && config.TokenizedHover && (service.Link.Connected || offline?.Ready == true);
        if (!prepare && !(config.TranslationEnabled && config.UseOfficialTranslation)) return;
        try
        {
            foreach (var next in await story.AdvanceAsync(line.Text, prepare ? UpcomingLines : 0).ConfigureAwait(false))
            {
                if (Volatile.Read(ref storyLine) != line.Id) return;
                await service.SegmentAsync(next).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { DiagnosticLog.Write("story", $"Could not prepare the next lines: {ex.Message}", DiagLevel.Debug); }
    }
    private void OnChatLinesChanged(IReadOnlyList<string> lines) { if (config.TokenizedHover) foreach (var line in lines) _ = service.SegmentAsync(line); }
    private void Draw()
    {
        var t0 = DiagnosticLog.Now();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        using var sizedFonts = fonts.LockFrame();

        var ts = DiagnosticLog.Now();
        media.Draw();
        var mediaMs = PerfTelemetry.ElapsedMs(ts);
        popups.NpcImages.PollOperations();
        freezeFrame.BeforeWindowsDraw();

        double blurMs = 0, hoverMs = 0, gamepadMs = 0;
        if (freezeFrame.Active) { if (gamepad.Active) gamepad.Exit(); voicedBlur.Draw(controllerActive: false, freezeFrameActive: true); }
        else
        {
            ts = DiagnosticLog.Now();
            voicedBlur.Draw(gamepad.Active, freezeFrame.Active);
            blurMs = PerfTelemetry.ElapsedMs(ts);

            ts = DiagnosticLog.Now();
            nativeHover.Draw(popups);
            hoverMs = PerfTelemetry.ElapsedMs(ts);

            ts = DiagnosticLog.Now();
            gamepad.Draw();
            gamepadMs = PerfTelemetry.ElapsedMs(ts);
        }

        ts = DiagnosticLog.Now();
        reader.IsOpen = config.ReaderEnabled;
        windows.Draw();
        freezeFrame.AfterWindowsDraw();
        var windowsMs = PerfTelemetry.ElapsedMs(ts);

        ts = DiagnosticLog.Now();
        popups.Draw();
        var popupsMs = PerfTelemetry.ElapsedMs(ts);

        PerfTelemetry.RecordDrawFrame(PerfTelemetry.ElapsedMs(t0), mediaMs, blurMs, hoverMs, gamepadMs, windowsMs, popupsMs, GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2);
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim())
        {
            case "" or "config" or "settings": configWindow.Toggle(); return;
            case "reader": reader.Pinned = !reader.Pinned; config.ReaderEnabled = true; reader.IsOpen = true; config.Save(); return;
            case "search": search.Toggle(); return;
            case "stats": statsWindow.Toggle(); return;
            case "pictures": popups.NpcImages.Open(); return;
            case "pad" or "controller": gamepad.Toggle(); return;
            case "backlog" or "history": gamepad.ToggleBacklog(); return;
            case "replay" or "repeat": gamepad.ReplayCurrentOrLatestLine(); return;
            case "freeze" or "tooltip" or "tooltips": freezeFrame.Toggle(); return;
            case "blur": config.BlurVoicedDialogue = !config.BlurVoicedDialogue; config.Save(); DalamudServices.ChatGui.Print($"Hachidori for FFXIV: Voiced dialogue blur {(config.BlurVoicedDialogue ? "enabled" : "disabled")}."); return;
            case "highlight" or "jiten": config.MiningHighlightEnabled = !config.MiningHighlightEnabled; config.Save(); highlights.NotifySettingsChanged(); DalamudServices.ChatGui.Print($"Hachidori for FFXIV: Word highlighting {(config.MiningHighlightEnabled ? "enabled" : "disabled")}."); return;
            case "reconnect": service.Link.Reconnect(); return;
            case "diag" or "health": foreach (var line in DiagnosticReport.BuildSummaryLines(service, nativeHover, webView, media, msqResolver)) { DalamudServices.ChatGui.Print(line); DiagnosticLog.Write("diag", line); } return;
            case "help": DalamudServices.ChatGui.Print("Hachidori for FFXIV: /hachidori (settings) · /hachidori <text> · /hachidori highlight (i+1/Jiten) · /hachidori blur (voiced blur) · /hachidori freeze (tooltips) · /hachidori stats · /hachidori reader · /hachidori search · /hachidori pictures · /hachidori pad (controller) · /hachidori backlog (history) · /hachidori replay (repeat line voice) · /hachidori diag · /hachidori logs"); return;
            case "logs":
                try { DalamudServices.ChatGui.Print($"Hachidori for FFXIV debug log: {ExportLogs()}"); if (DiagnosticLog.SessionFile is { } s) DalamudServices.ChatGui.Print($"Hachidori for FFXIV session log (survives crashes): {s}"); }
                catch (Exception ex) { DalamudServices.ChatGui.PrintError($"Hachidori for FFXIV log export failed: {ex.Message}"); }
                return;
            default: var text = args.Trim(); search.SetText(text); capture.AddManual(text); return;
        }
    }

    public void Dispose()
    {
        DalamudServices.PluginInterface.UiBuilder.Draw -= Draw;
        DalamudServices.PluginInterface.UiBuilder.OpenConfigUi -= configWindow.Toggle;
        DalamudServices.CommandManager.RemoveHandler(Command);
        DalamudServices.CommandManager.RemoveHandler(LegacyCommand);
        windows.RemoveAllWindows();
        capture.LineCaptured -= OnLineCapturedForStats;
        service.WordMined -= highlights.RecordMined;
        highlights.UserWordListsChanged -= webView.NotifyVocabActionsChanged;
        nativeHover.ChatLinesChanged -= OnChatLinesChanged;
        foreach (IDisposable? d in new IDisposable?[] { configWindow, freezeFrame, voicedBlur, kechimochiSync, stats, publisher, capture, nativeHover, gamepad, backlog, popups, highlights, media, story, audio, fonts, service, offline }) d?.Dispose();
        DiagnosticLog.Milestone("plugin", "Plugin stopped.");
        DiagnosticLog.CaptureUnobservedTasks(false);
        DiagnosticLog.Forward = null;
        DiagnosticLog.StopSession();
    }

    private string ExportLogs() => DiagnosticLog.Export(Path.Combine(DalamudServices.PluginInterface.GetPluginConfigDirectory(), "logs"),
        DiagnosticReport.BuildContext(config, service, offline, audio, capture, nativeHover, publisher, popups, webView, media, stats, msqResolver, gamepad, freezeFrame));
}
