using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Offline;

namespace HachidoriFfxiv.Ui;

public sealed partial class ConfigWindow
{
    private const string AnkiConnectPageUrl = "https://ankiweb.net/shared/info/2055492159";
    private static readonly (string Cmd, string Desc)[] ChatCommands =
    [
        ("/hachidori", "Open or close Settings"), ("/hachidori freeze", "Freeze screen & tooltips (Ctrl+Shift+F)"),
        ("/hachidori stats", "Immersion stats & Anki card feed"), ("/hachidori pad", "Controller reading mode (great on cross-hotbar)"),
        ("/hachidori backlog", "Dialogue backlog with cached media"), ("/hachidori replay", "Repeat latest cached voice line"),
        ("/hachidori reader", "Toggle optional line-history Reader"), ("/hachidori search", "Manual search window"),
        ("/hachidori pictures", "Custom NPC picture dictionary"), ("/hachidori logs", "Export redacted diagnostic log"),
    ];

    private void DrawSetupTab()
    {
        var scale = ImGuiHelpers.GlobalScale;
        doctor.EnsureFresh();
        var source = ActiveSource;
        DrawPlatformCompatibilityGuide();

        ConfigStyle.Card("setup-source", "1. Dictionary Source", () => ConfigStyle.PresetTileRow(210f,
            ("##src-builtin", "Built-in Dictionaries", "Import Yomitan .zip dictionaries directly into the plugin and map Anki fields here.", source == DictionarySource.BuiltIn, () => SelectDictionarySource(DictionarySource.BuiltIn)),
            ("##src-ext", "Hachidori Browser Extension", "Link with the Hachidori browser extension through Anki to share its dictionaries and templates.", source == DictionarySource.HachidoriBrowser, () => SelectDictionarySource(DictionarySource.HachidoriBrowser))),
            ConfigStyle.Primary, source == DictionarySource.BuiltIn ? "BUILT-IN" : "EXTENSION", ConfigStyle.Secondary, "Choose where dictionary lookups come from. Only settings for your choice are shown.");

        ConfigStyle.Card("setup-style", "2. Mining Style", () =>
        {
            void ApplyStyle(SetupStyle style, string msg) { PerformancePresets.ApplySetupStyle(config, style); media.ApplyPerformanceSettings(); Changed(true); resetNotice.Set(msg); doctor.RunNow(); }
            var wv = PlatformInfo.Current.SupportsWebView2Overlay;
            ConfigStyle.PresetTileRow(150f,
                ("##style-gsm", "Keep GSM", "Shift hover + GSM feed.\nNo duplicate capture.", config.SetupStyle == SetupStyle.KeepGsm, () => ApplyStyle(SetupStyle.KeepGsm, "Applied Keep GSM preset (Shift hover + GSM WebSocket on).")),
                ("##style-light", "Lightweight", "Shift hover · Still shots.\nVoice clips · Low CPU.", config.SetupStyle == SetupStyle.Lightweight, () => ApplyStyle(SetupStyle.Lightweight, "Applied Lightweight preset (still screenshots + voice lines).")),
                ("##style-full", "Full Media", wv ? "Instant hover · Clips.\nVoice · WebView2 UI." : "Instant hover · Clips.\nVoice · Themed UI.", config.SetupStyle == SetupStyle.FullMedia, () => ApplyStyle(SetupStyle.FullMedia, wv ? "Applied Full Media preset (on-demand clips + voice + WebView2)." : "Applied Full Media preset (on-demand clips + voice + themed ImGui).")));
        }, ConfigStyle.Primary, config.SetupStyle == SetupStyle.Unset ? "PICK ONE" : config.SetupStyle.ToString().ToUpperInvariant(),
            config.SetupStyle == SetupStyle.Unset ? ConfigStyle.Emphasis : ConfigStyle.Secondary, "Choose a starting preset. You can adjust individual options anytime.");

        var detectedPerf = PerformancePresets.Detect(config);
        ConfigStyle.Card("setup-perf", "3. Performance Preset", () => DrawPerformancePresetTiles(refreshDoctor: true),
            ConfigStyle.Primary, detectedPerf.ToString().ToUpperInvariant(), detectedPerf == PerformancePreset.Custom ? ConfigStyle.Emphasis : ConfigStyle.Secondary,
            "Choose a hardware baseline. Fine-tune individual caches anytime in the Performance tab.");

        var dictReady = source == DictionarySource.BuiltIn ? offline is { Ready: true } : service.Link.Connected || service.UsingOffline;
        var installedFfxiv = FindInstalledFfxivDictionary();
        ConfigStyle.Card("setup-dicts", "4. Dictionaries & Connection", () =>
        {
            if (source == DictionarySource.BuiltIn && offline is { } off)
            {
                DrawLocalDictToolbar(scale, off, "Import Yomitan .zip…", includeFfxiv: false);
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

                var localDicts = off.Store.Manifest.Dictionaries.Where(static d => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase)).ToList();
                if (localDicts.Count > 0)
                {
                    ImGui.Spacing();
                    ConfigStyle.SubHeading($"Installed Dictionaries ({localDicts.Count})", ConfigStyle.Secondary);
                    using var tbl = ImRaii.Table("##local-dicts-tbl", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
                    if (tbl.Success)
                    {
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
                    }
                }
            }
            else
            {
                if (service.Link.Connected) ImGui.TextColored(ConfigStyle.Good, $"Linked to Hachidori v{service.Link.HostVersion} ({service.Link.DictionaryCount} dictionaries).");
                else
                {
                    ImGui.TextColored(ConfigStyle.Muted, service.Link.Error ?? "Waiting for Hachidori Relay in Anki.");
                    ImGui.BulletText("Open Anki with the Hachidori Relay add-on.");
                    ImGui.BulletText("Open Hachidori in your browser and enable Settings → Sharing.");
                }
                if (ImGui.SmallButton("Reconnect")) { service.Link.Reconnect(); doctor.RunNow(); }
                if (offline is { } offMode)
                {
                    if (!config.OfflineMode)
                    {
                        UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Enable Offline Sync"), 6 * scale);
                        using (ImRaii.Disabled(!service.Link.Connected || offMode.Sync.Running)) if (ImGui.SmallButton("Enable Offline Sync")) _ = offMode.SetUpAsync();
                    }
                    else
                    {
                        UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Sync Now"), 6 * scale);
                        using (ImRaii.Disabled(!service.Link.Connected || offMode.Sync.Running)) if (ImGui.SmallButton("Sync Now")) _ = offMode.SyncNowAsync();
                        UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(confirmRemoveOffline ? "Confirm delete offline copy" : "Delete Offline Copy"), 6 * scale);
                        using (ImRaii.Disabled(offMode.Sync.Running))
                            if (ConfigStyle.ConfirmButton("Delete Offline Copy", "Confirm delete offline copy", ref confirmRemoveOffline, ConfigStyle.Bad with { W = 0.65f }, ImGui.GetStyle().Colors[(int)ImGuiCol.Button], small: true))
                                _ = offMode.RemoveAsync().ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
                    }
                    if (offMode.Sync.Running) ImGui.TextColored(ConfigStyle.Secondary, offMode.Sync.Progress ?? "Syncing…");
                    else if (offMode.LastSyncError is { } err) ImGui.TextColored(ConfigStyle.Bad, err);
                    else if (offMode.Store.HasDictionaries) ImGui.TextDisabled($"Offline copy: {offMode.Store.Manifest.Dictionaries.Count} dicts, {ConfigStyle.FormatBytes(offMode.Store.DiskBytes)} (synced {ConfigStyle.FormatAgo(offMode.Store.Manifest.SyncedAt)}).");
                    foreach (var w in offMode.Warnings()) ImGui.TextColored(ConfigStyle.Emphasis, $"! {w}");
                }
                if (Advanced)
                {
                    AdvancedDivider();
                    if (offline is { Store.HasDictionaries: true }) S("local-first");
                    if (service.Link.Connected && service.Dictionaries.ToList() is { Count: > 0 } dicts && ImGui.TreeNode($"Host dictionaries ({dicts.Count})"))
                    {
                        foreach (var d in dicts) ImGui.BulletText($"{LookupResult.Str(d["title"])}{(JsonUtil.Bool(d["enabled"], true) ? "" : " (disabled)")}");
                        ImGui.TreePop();
                    }
                    S("relay-host", "relay-port", "api-port");
                }
            }

            ConfigStyle.SubHeading("FFXIV Custom Dictionary (37,729 terms & 190 portraits)", ConfigStyle.Secondary);
            if (installedFfxiv is { Enabled: true }) ImGui.TextColored(ConfigStyle.Good, $"Installed: {installedFfxiv.Title}{(string.IsNullOrWhiteSpace(installedFfxiv.Revision) ? "" : $" (rev {installedFfxiv.Revision})")}");
            else if (installedFfxiv is not null) ImGui.TextColored(ConfigStyle.Emphasis, $"Installed but disabled: {installedFfxiv.Title}");
            else ImGui.TextColored(ConfigStyle.Muted, "Adds FFXIV characters, locations, actions, and JP Party Finder lingo (contains expansion spoilers).");

            if (source == DictionarySource.BuiltIn && offline is { } offFfxiv)
            {
                using (ImRaii.Disabled(offFfxiv.Importing))
                    if (ConfigStyle.AccentButton(installedFfxiv is not null ? "Reinstall / Update FFXIV Dict" : "Install FFXIV Dictionary", ConfigStyle.Secondary))
                        _ = offFfxiv.ImportFromUrlAsync(FfxivDictionary.DownloadUrl, FfxivDictionary.Title).ContinueWith(_ => { service.ClearCache(); doctor.RunNow(); });
            }
            else if (ConfigStyle.AccentButton(installedFfxiv is not null ? "Download Latest FFXIV Dict (.zip)" : "Install FFXIV Dictionary (.zip)", ConfigStyle.Secondary))
                OpenDictionaryLink(FfxivDictionary.DownloadUrl, "Opened download — import the .zip in Hachidori → Settings → Dictionaries.");

            if (openSearchSample is not null && dictReady) { UiLayout.FlowSameLine(UiLayout.ButtonWidth("Try Sample Sentence"), 8 * scale); if (ImGui.Button("Try Sample Sentence")) openSearchSample(SearchWindow.SampleLine); }
            if (dictionaryNotice.TryGet(out var dictNotice)) ImGui.TextColored(dictionaryNotice.IsError ? ConfigStyle.Emphasis : ConfigStyle.Muted, dictNotice);
        }, ConfigStyle.Primary, dictReady ? "READY" : "ACTION NEEDED", dictReady ? ConfigStyle.Good : ConfigStyle.Emphasis);

        bool anyError = doctor.Checks.Any(static c => c.Severity == DoctorSeverity.Error), anyWarn = doctor.Checks.Any(static c => c.Severity == DoctorSeverity.Warn);
        ConfigStyle.Card("setup-doctor", "5. Connection Doctor", () =>
        {
            using (ImRaii.Disabled(doctor.Running)) if (ImGui.SmallButton("Re-check")) doctor.RunNow();
            if (ffmpegDownloadStatus is not null) { ImGui.SameLine(0, 10 * scale); ImGui.TextColored(ffmpegDownloading ? ConfigStyle.Secondary : ffmpegDownloadStatus.Contains("failed", StringComparison.OrdinalIgnoreCase) ? ConfigStyle.Bad : ConfigStyle.Good, ffmpegDownloadStatus); }
            ImGui.Spacing();
            using var tbl = ImRaii.Table("##doctor-tbl", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
            if (!tbl.Success) return;
            ImGui.TableSetupColumn("Component", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(130f, 26f, doctor.Checks.Select(static c => c.Label).ToArray()));
            ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(126f, 24f, doctor.Checks.Select(static c => c.ActionLabel ?? string.Empty).ToArray()));
            foreach (var check in doctor.Checks)
            {
                ImGui.TableNextRow();
                var (dot, col) = check.Severity switch { DoctorSeverity.Ok => ("●", ConfigStyle.Good), DoctorSeverity.Warn => ("●", ConfigStyle.Emphasis), DoctorSeverity.Error => ("●", ConfigStyle.Bad), _ => ("○", ConfigStyle.Muted) };
                ImGui.TableNextColumn(); ImGui.TextColored(col, dot); ImGui.SameLine(0, 6 * scale); ImGui.TextUnformatted(check.Label);
                ImGui.TableNextColumn(); UiLayout.WrapText(check.Detail, check.Severity is DoctorSeverity.Error or DoctorSeverity.Warn ? col : ConfigStyle.Muted);
                ImGui.TableNextColumn();
                if (!string.IsNullOrEmpty(check.ActionLabel) && !string.IsNullOrEmpty(check.ActionId))
                {
                    using var id = ImRaii.PushId(check.Id);
                    using (ImRaii.Disabled(check.ActionId == "download-ffmpeg" && ffmpegDownloading))
                        if (ImGui.SmallButton(check.ActionLabel)) ExecuteDoctorAction(check.ActionId);
                }
            }
        }, ConfigStyle.Primary, doctor.Running ? "CHECKING…" : anyError ? "ACTION NEEDED" : anyWarn ? "PARTIAL" : "ALL GOOD",
            doctor.Running ? ConfigStyle.Secondary : anyError ? ConfigStyle.Bad : anyWarn ? ConfigStyle.Emphasis : ConfigStyle.Good, defaultOpen: anyError || anyWarn);

        ConfigStyle.Card("setup-commands", "Chat Commands", () =>
        {
            using var tbl = ImRaii.Table("##guide-commands", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
            if (!tbl.Success) return;
            ImGui.TableSetupColumn("Command", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(160f, 20f, "/hachidori pictures", "/hachidori backlog"));
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthStretch);
            foreach (var (cmd, desc) in ChatCommands) { ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextColored(ConfigStyle.Secondary, cmd); ImGui.TableNextColumn(); ImGui.TextWrapped(desc); }
        }, ConfigStyle.Primary, defaultOpen: false);

        if (Advanced)
            ConfigStyle.Card("conn-diag", "General & Diagnostics", () =>
            {
                S("doc-title"); ImGui.Spacing();
                if (ImGui.SmallButton("Export Debug Log")) { try { exportedLog = exportLogs(); } catch (Exception ex) { exportedLog = $"Export failed: {ex.Message}"; } }
                if (exportedLog is not null) { ImGui.SameLine(0, 8 * scale); if (ImGui.SmallButton("Copy Log Path")) ImGui.SetClipboardText(exportedLog); ImGui.TextWrapped(exportedLog); }
                if (clearStats is not null)
                {
                    ImGui.Spacing();
                    if (ConfigStyle.ConfirmButton("Delete Immersion Stats", "Click again to delete all stats", ref confirmClearStats, ConfigStyle.Bad with { W = 0.65f }, new(0.28f, 0.16f, 0.16f, 0.75f), small: true,
                        tooltip: "Permanently clears all recorded reading stats, streaks, and history (separate from Reset Setup)."))
                    {
                        resetNotice.Set("Clearing immersion stats…", 10);
                        var clear = clearStats;
                        _ = Task.Run(() => { try { clear(); uiActions.Enqueue(() => resetNotice.Set("All immersion stats have been cleared.", 5)); } catch (Exception ex) { uiActions.Enqueue(() => resetNotice.Set($"Clear incomplete: {ex.Message}", 8)); } });
                    }
                }
            }, ConfigStyle.Primary, defaultOpen: false);

        ImGui.Spacing();
        var dismissed = config.QuickGuideDismissed;
        if (ImGui.Checkbox("Open the Popup tab first next time", ref dismissed)) { config.QuickGuideDismissed = dismissed; config.Save(); }
        ImGui.Spacing(); ImGui.Separator(); ImGui.Spacing();

        if (ConfigStyle.ConfirmButton("Reset Setup (keeps stats)", "Click again to reset setup", ref confirmResetSetup, ConfigStyle.Emphasis with { W = 0.45f }, new(0.22f, 0.22f, 0.27f, 0.9f),
            tooltip: "Resets setup choices and plugin settings to defaults. Your immersion stats and downloaded dictionaries are not deleted."))
        {
            config.ResetSetup(); media.RefreshFfmpegPath(); media.ApplyPerformanceSettings(); service.Link.Reconnect(); Changed(true); doctor.RunNow();
            resetNotice.Set("Setup and settings reset to defaults. Your immersion stats were kept.", 5);
        }
    }

    private void SelectDictionarySource(DictionarySource next)
    {
        config.DictionarySource = next;
        if (next == DictionarySource.BuiltIn)
        {
            ankiMapper.SeedStandaloneFromHostTemplate(false);
            config.StandaloneAnki.PreferStandalone = true;
            config.AnkiTemplateId = ankiMapper.IsStandaloneEmpty() ? string.Empty : StandaloneDictionaries.StandaloneTemplateId;
        }
        else
        {
            config.StandaloneAnki.PreferStandalone = false;
            if (config.AnkiTemplateId == StandaloneDictionaries.StandaloneTemplateId) config.AnkiTemplateId = string.Empty;
        }
        Changed(true); doctor.RunNow();
    }

    private void ExecuteDoctorAction(string actionId)
    {
        switch (actionId)
        {
            case "import-zip": StartBrowseZipImport(); break;
            case "open-ankiconnect": OpenDictionaryLink(AnkiConnectPageUrl, "Opened AnkiConnect add-on page (install code: 2055492159)."); break;
            case "reconnect": service.Link.Reconnect(); doctor.RunNow(); break;
            case "open-mining": pendingSelectTab = "Mining"; break;
            case "download-ffmpeg": StartManagedFfmpegDownload(); break;
            case "sync-webview": if (webView is not null) _ = webView.SyncBundleNowAsync(force: true); break;
        }
    }

    private void DrawPlatformCompatibilityGuide()
    {
        var p = PlatformInfo.Current;
        var missingWebView = p.SupportsWebView2Overlay && webView is { RuntimeAvailable: false };
        if (!p.IsWine && p.SupportsProcessAudioLoopback && !missingWebView) return;
        ConfigStyle.Card("guide-platform", $"Environment: {p.DisplayName}", () =>
        {
            if (p.IsWine)
            {
                ImGui.BulletText("Popups use the built-in ImGui renderer (WebView2 is Windows-only).");
                ImGui.BulletText(media.Voices.HooksActive ? "Voice cards extract clean dialogue + OST directly from FFXIV files (no background app bleed)."
                    : p.HostOs == HostOsKind.MacOs ? "macOS has no audio loopback — use TTS in Mining if native voice hooks are inactive."
                    : "Voice recording falls back to system audio when native voice hooks are inactive.");
                if (p.IsSteamDeck) ImGui.BulletText("Steam Deck: bind /hachidori pad & /hachidori freeze to hotbars, and enable plugin gamepad input in Dalamud.");
            }
            else
            {
                if (!p.SupportsProcessAudioLoopback) ImGui.BulletText("This Windows build uses system audio loopback instead of FFXIV-only capture.");
                if (missingWebView) ImGui.BulletText("Microsoft Edge WebView2 Runtime is not installed — using built-in renderer.");
            }
        }, ConfigStyle.Primary, "FALLBACK", ConfigStyle.Emphasis);
    }
}
