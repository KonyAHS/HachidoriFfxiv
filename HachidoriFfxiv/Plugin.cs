using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Audio;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Publishing;
using HachidoriFfxiv.Stats;
using HachidoriFfxiv.Ui;
using HachidoriFfxiv.WebView;

namespace HachidoriFfxiv;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/hachidori";
    private const string LegacyCommand = "/hoshi";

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
    private readonly Media.MediaMiner media;
    private readonly StatsTracker stats;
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

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        DalamudServices.Initialize(pluginInterface);
        Ffmpeg.PluginConfigDirectory = DalamudServices.PluginInterface.GetPluginConfigDirectory();
        DiagnosticLog.Forward = ForwardToDalamudLog;
        DiagnosticLog.StartSession(
            System.IO.Path.Combine(DalamudServices.PluginInterface.GetPluginConfigDirectory(), "logs"),
            BuildStamp.Collect(pluginInterface));
        DiagnosticLog.CaptureUnobservedTasks(true);
        DiagnosticLog.Milestone("plugin", $"Starting plugin on {PlatformInfo.Current.DisplayName} (wine={PlatformInfo.Current.IsWine}, steamDeck={PlatformInfo.Current.IsSteamDeck}, gamescope={PlatformInfo.Current.IsGamescope}, dcomp={PlatformInfo.Current.IsDirectCompositionAvailable}).");
        // Floating subtitles are shown in cutscenes, when Dalamud normally hides
        // plugin drawing. Keep dictionary popups usable there; retain user/Gpose hiding.
        DalamudServices.PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        config = LoadConfiguration();
        if (config.Migrate())
            config.Save();
        service = new HachidoriService(config);
        var assemblyDir = DalamudServices.PluginInterface.AssemblyLocation.DirectoryName;
        LocalBackend? localBackend = null;
        if (assemblyDir is not null)
        {
            offline = new OfflineMode(config, service.Link,
                System.IO.Path.Combine(DalamudServices.PluginInterface.GetPluginConfigDirectory(), "offline"),
                assemblyDir);
            localBackend = new LocalBackend(offline, service.Http, () => service.Options);
        }
        var offlineAnki = new OfflineAnkiMiner(
            () => config.StandaloneAnki.PreferStandalone && offline is not null ? offline.EffectiveSnapshot : service.Snapshot,
            () => offline is { Ready: true } o ? o.Loaded() : null,
            service.Http,
            () => service.UsingOffline);
        service.AttachOffline(localBackend, offlineAnki);
        audio = new AudioPlayer(config);
        fonts = new Fonts(config);
        capture = new TextCapture(config);
        nativeHover = new NativeTextHover(config);
        publisher = new TextPublisher(config, capture);
        popups = new PopupManager(config, service, audio, fonts);
        media = new Media.MediaMiner(config, capture, () => !string.IsNullOrWhiteSpace(config.AnkiConnectApiKey) ? config.AnkiConnectApiKey.Trim() : service.AnkiApiKey);
        audio.PlaybackTracker = media.PluginAudio;
        stats = new StatsTracker(
            System.IO.Path.Combine(DalamudServices.PluginInterface.GetPluginConfigDirectory(), "stats"),
            text => service.Link.Connected || (offline?.Ready == true)
                ? service.SegmentAsync(text)
                : System.Threading.Tasks.Task.FromResult<System.Collections.Generic.IReadOnlyList<WordSpan>>([]),
            options: new StatsTrackerOptions
            {
                GameTitle = () => config.DocumentTitle,
                DayStartHour = () => config.StatsDayStartHour,
                UseRubiAdaptiveTime = () => config.StatsUseRubiAdaptiveTime,
                WriteHistoryCsv = () => config.StatsWriteHistoryCsv,
                WriteTidepoolSqlite = () => config.StatsWriteTidepoolSqlite,
            });
        capture.LineCaptured += OnLineCapturedForStats;
        msqResolver = new FfxivMsqResolver(DalamudServices.DataManager);
        ankiFeed = new AnkiCardFeed(media.Anki);
        popups.Media = media;
        popups.Stats = stats;
        webView = new WebViewPopupController(
            config,
            service,
            offline,
            DalamudServices.PluginInterface.GetPluginConfigDirectory(),
            () => media,
            () => stats,
            () => popups.NpcImages.Available,
            (expression, reading) => popups.QueueNpcCapture(expression, reading),
            _ => { if (configWindow is not null) configWindow.IsOpen = true; });
        popups.WebView = webView;
        nativeHover.ChatLinesChanged += OnChatLinesChanged;
        backlog = new DialogueBacklog(config, capture, media, popups, service, audio, fonts);
        voicedBlur = new VoicedDialogueBlurOverlay(config, media, popups);
        gamepad = new GamepadNavigator(
            config,
            popups,
            nativeHover,
            service,
            capture,
            backlog,
            toggleBlur: () => backlog.ShowNotice(voicedBlur.ToggleFromController(), 1.8));
        nativeHover.SuppressAddonHover = voicedBlur.IsAddonBlurred;
        reader = new ReaderWindow(config, capture, popups, fonts, voicedBlur.IsLineBlurred);
        search = new SearchWindow(config, popups, fonts);
        freezeFrame = new FreezeFrameOverlay(config, nativeHover, service, popups, text => search.SetText(text));
        statsWindow = new StatsWindow(config, stats, ankiFeed, popups, fonts, msqResolver);
        configWindow = new ConfigWindow(config, service, offline, fonts, nativeHover, publisher, popups.Themes, media, ExportLogs,
            openStats: statsWindow.Toggle,
            openSearchSample: sample => { if (sample is not null) search.SetText(sample); else search.Toggle(); },
            openReader: () => { reader.Pinned = true; config.ReaderEnabled = true; reader.IsOpen = true; config.Save(); },
            openPictures: popups.NpcImages.Open,
            webView: webView,
            triggerFreezeFrame: freezeFrame.Toggle,
            gamepad: gamepad,
            clearStats: stats.ClearAll);
        windows.AddWindow(reader);
        windows.AddWindow(search);
        windows.AddWindow(statsWindow);
        windows.AddWindow(configWindow);
        windows.AddWindow(popups.NpcImages);
        windows.AddWindow(freezeFrame);

        DalamudServices.CommandManager.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Hachidori for FFXIV settings. /hachidori help lists more commands.",
        });
        DalamudServices.CommandManager.AddHandler(LegacyCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /hachidori.", ShowInHelp = false,
        });

        DalamudServices.PluginInterface.UiBuilder.Draw += Draw;
        DalamudServices.PluginInterface.UiBuilder.OpenConfigUi += configWindow.Toggle;

        // On a brand-new install, tune platform defaults (e.g. Low preset on Steam Deck, disable
        // Windows-only WebView2 flag on Wine) and open the Setup guide once so the user isn't met with silence.
        if (!config.FirstRunCompleted)
        {
            if (PlatformInfo.Current.IsSteamDeck)
            {
                PerformancePresets.Apply(config, PerformancePreset.Low);
                media.ApplyPerformanceSettings();
            }
            else if (!PlatformInfo.Current.SupportsWebView2Overlay)
            {
                config.UseWebViewPopup = false;
            }
            config.FirstRunCompleted = true;
            config.Save();
            configWindow.IsOpen = true;
        }
    }

    private static Configuration LoadConfiguration()
    {
        var current = DalamudServices.PluginInterface.GetPluginConfig() as Configuration;
        if (current is not null) return current;
        var legacy = System.IO.Path.Combine(DalamudServices.PluginInterface.ConfigFile.DirectoryName!, "Hoshidori.json");
        if (System.IO.File.Exists(legacy) && !DalamudServices.PluginInterface.ConfigFile.Exists)
        {
            try
            {
                // Ignore old serialized CLR type names after the namespace/assembly rename.
                var migrated = Newtonsoft.Json.JsonConvert.DeserializeObject<Configuration>(System.IO.File.ReadAllText(legacy),
                    new Newtonsoft.Json.JsonSerializerSettings { TypeNameHandling = Newtonsoft.Json.TypeNameHandling.None });
                if (migrated is not null)
                {
                    DalamudServices.PluginInterface.SavePluginConfig(migrated);
                    return migrated;
                }
            }
            catch (System.Exception ex) { DiagnosticLog.Fault("plugin", ex, "Could not migrate the previous plugin settings"); }
        }
        return new Configuration();
    }

    private void OnLineCapturedForStats(GameLine line) =>
        stats.RecordLine(line.Source.ToString(), line.Speaker, line.Text, line.Time);

    private void OnChatLinesChanged(System.Collections.Generic.IReadOnlyList<string> lines)
    {
        if (!config.TokenizedHover) return;
        foreach (var line in lines)
            _ = service.SegmentAsync(line);
    }

    private void Draw()
    {
        var t0 = DiagnosticLog.Now();
        var g0 = System.GC.CollectionCount(0);
        var g1 = System.GC.CollectionCount(1);
        var g2 = System.GC.CollectionCount(2);

        using var sizedFonts = fonts.LockFrame();

        var tMedia = DiagnosticLog.Now();
        media.Draw();
        var mediaMs = PerfTelemetry.ElapsedMs(tMedia);

        popups.NpcImages.PollOperations();
        freezeFrame.BeforeWindowsDraw();

        double blurMs = 0, hoverMs = 0, gamepadMs = 0;
        if (freezeFrame.Active)
        {
            if (gamepad.Active)
                gamepad.Exit();
            voicedBlur.Draw(controllerActive: false, freezeFrameActive: true);
        }
        else
        {
            var tBlur = DiagnosticLog.Now();
            voicedBlur.Draw(gamepad.Active, freezeFrame.Active);
            blurMs = PerfTelemetry.ElapsedMs(tBlur);

            var tHover = DiagnosticLog.Now();
            nativeHover.Draw(popups);
            hoverMs = PerfTelemetry.ElapsedMs(tHover);

            var tPad = DiagnosticLog.Now();
            gamepad.Draw();
            gamepadMs = PerfTelemetry.ElapsedMs(tPad);
        }

        var tWin = DiagnosticLog.Now();
        reader.IsOpen = config.ReaderEnabled;
        windows.Draw();
        freezeFrame.AfterWindowsDraw();
        var windowsMs = PerfTelemetry.ElapsedMs(tWin);

        // After every scannable window (including freezeFrame), so this frame's hover decides the popups.
        var tPop = DiagnosticLog.Now();
        popups.Draw();
        var popupsMs = PerfTelemetry.ElapsedMs(tPop);

        PerfTelemetry.RecordDrawFrame(
            PerfTelemetry.ElapsedMs(t0),
            mediaMs,
            blurMs,
            hoverMs,
            gamepadMs,
            windowsMs,
            popupsMs,
            System.GC.CollectionCount(0) - g0,
            System.GC.CollectionCount(1) - g1,
            System.GC.CollectionCount(2) - g2);
    }

    private void OnCommand(string command, string args)
    {
        var text = args.Trim();
        switch (text)
        {
            case "":
            case "config":
            case "settings":
                configWindow.Toggle();
                return;
            case "reader":
                reader.Pinned = !reader.Pinned;
                config.ReaderEnabled = true;
                reader.IsOpen = true;
                config.Save();
                return;
            case "search":
                search.Toggle();
                return;
            case "stats":
                statsWindow.Toggle();
                return;
            case "pictures":
                popups.NpcImages.Open();
                return;
            case "pad":
            case "controller":
                gamepad.Toggle();
                return;
            case "backlog":
            case "history":
                gamepad.ToggleBacklog();
                return;
            case "replay":
            case "repeat":
                gamepad.ReplayCurrentOrLatestLine();
                return;
            case "freeze":
            case "tooltip":
            case "tooltips":
                freezeFrame.Toggle();
                return;
            case "blur":
                config.BlurVoicedDialogue = !config.BlurVoicedDialogue;
                config.Save();
                DalamudServices.ChatGui.Print($"Hachidori for FFXIV: Voiced dialogue blur {(config.BlurVoicedDialogue ? "enabled" : "disabled")}.");
                return;
            case "reconnect":
                service.Link.Reconnect();
                return;
            case "diag":
            case "health":
                PrintDiagnostics();
                return;
            case "help":
                DalamudServices.ChatGui.Print("Hachidori for FFXIV: /hachidori (settings) · /hachidori <text> · /hachidori blur (voiced blur) · /hachidori freeze (tooltips) · /hachidori stats · /hachidori reader · /hachidori search · /hachidori pictures · /hachidori pad (controller) · /hachidori backlog (history) · /hachidori replay (repeat line voice) · /hachidori diag · /hachidori logs");
                return;
            case "logs":
                try
                {
                    DalamudServices.ChatGui.Print($"Hachidori for FFXIV debug log: {ExportLogs()}");
                    if (DiagnosticLog.SessionFile is { } sessionLog)
                        DalamudServices.ChatGui.Print($"Hachidori for FFXIV session log (survives crashes): {sessionLog}");
                }
                catch (System.Exception ex) { DalamudServices.ChatGui.PrintError($"Hachidori for FFXIV log export failed: {ex.Message}"); }
                return;
            default:
                search.SetText(text);
                capture.AddManual(text);
                return;
        }
    }

    public void Dispose()
    {
        DalamudServices.PluginInterface.UiBuilder.Draw -= Draw;
        DalamudServices.PluginInterface.UiBuilder.OpenConfigUi -= configWindow.Toggle;
        DalamudServices.CommandManager.RemoveHandler(Command);
        DalamudServices.CommandManager.RemoveHandler(LegacyCommand);
        windows.RemoveAllWindows();
        configWindow.Dispose();
        capture.LineCaptured -= OnLineCapturedForStats;
        nativeHover.ChatLinesChanged -= OnChatLinesChanged;
        freezeFrame.Dispose();
        voicedBlur.Dispose();
        stats.Dispose();
        publisher.Dispose();
        capture.Dispose();
        nativeHover.Dispose();
        gamepad.Dispose();
        backlog.Dispose();
        popups.Dispose();
        media.Dispose();
        audio.Dispose();
        fonts.Dispose();
        service.Dispose();
        offline?.Dispose();
        DiagnosticLog.Milestone("plugin", "Plugin stopped.");
        DiagnosticLog.CaptureUnobservedTasks(false);
        DiagnosticLog.Forward = null;
        DiagnosticLog.StopSession();
    }

    private void PrintDiagnostics()
    {
        var ui = GameUiInterop.InspectHealth();
        var talkSummary = ui.TalkVisible
            ? $"Talk visible (body={ui.TalkBodyResolved}, speaker={ui.TalkSpeakerResolved})"
            : "Talk hidden";
        var chatSummary = ui.ChatLogVisible
            ? $"ChatLog visible (tab={ui.SelectedChatTab}, panels={ui.ChatPanelCount})"
            : $"ChatLog hidden (panels={ui.ChatPanelCount})";
        var bubbleSummary = ui.SpeechBubbleAddonCount > 0
            ? $"bubbles={ui.SpeechBubbleAddonCount} ({ui.SpeechBubbleAddons})"
            : "bubbles=0";
        var relaySummary = service.Link.Connected
            ? $"connected v{service.Link.HostVersion} (proto v{service.Link.PeerProtocolVersion}, dicts={service.Link.DictionaryCount}, caps={service.Link.HostCapabilities.Length})"
            : $"disconnected ({service.Link.Error ?? "not linked"}; backend={service.Backend.Name})";
        var webViewSummary = webView.Active
            ? $"active v{webView.LoadedVersion} (smokeTest={webView.SmokeTestPassed}, fallbackSelector={webView.UsedFallbackSelector})"
            : $"inactive ({webView.LastError ?? webView.StatusText})";
        var msqIndex = msqResolver.Index;
        var msqSummary = msqIndex is not null
            ? $"{msqIndex.Quests.Count} quests across {ExpansionEstimates.All.Count} expansions"
            : msqResolver.LoadError is { } err
                ? $"error: {err}"
                : msqResolver.IsLoading ? "loading" : "not loaded";

        var lines = new[]
        {
            $"[Hachidori Diag] UI: {talkSummary}; {chatSummary}; {bubbleSummary}; hoverRegions={nativeHover.RegionCount}{(nativeHover.LastError is { } he ? $"; err={he}" : "")}",
            $"[Hachidori Diag] Voice: {media.Voices.DetectionModeSummary} (hooks={media.Voices.LoadHookActive}/{media.Voices.PlayHookActive}, pool={media.Voices.PoolAvailable})",
            $"[Hachidori Diag] WebView2: {webViewSummary}",
            $"[Hachidori Diag] Relay: {relaySummary}",
            $"[Hachidori Diag] MSQ: {msqSummary}",
        };
        foreach (var line in lines)
        {
            DalamudServices.ChatGui.Print(line);
            DiagnosticLog.Write("diag", line);
        }
    }

    private static void ForwardToDalamudLog(DiagLevel level, string message)
    {
        if (level >= DiagLevel.Error) DalamudServices.Log.Error("HachidoriFfxiv {Message}", message);
        else DalamudServices.Log.Warning("HachidoriFfxiv {Message}", message);
    }

    private string ExportLogs()
    {
        var context = DiagnosticReport.BuildContext(
            config,
            service,
            offline,
            audio,
            capture,
            nativeHover,
            publisher,
            popups,
            webView,
            media,
            stats,
            msqResolver,
            gamepad,
            freezeFrame);
        return DiagnosticLog.Export(System.IO.Path.Combine(DalamudServices.PluginInterface.GetPluginConfigDirectory(), "logs"), context);
    }
}
