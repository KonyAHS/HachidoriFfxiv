using Dalamud.Bindings.ImGui;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Stats;
using Microsoft.Web.WebView2.Core;

namespace HachidoriFfxiv.WebView;

/// <summary>Coordinates Dalamud-side lifecycle, hitboxes, and mouse forwarding for the DirectComposition WebView2 overlay.</summary>
public sealed class WebViewPopupController : IDisposable
{
    private readonly record struct ConfigWatch(
        WebBridgeOptions Options, DictionarySource DictSource, bool PreferStandalone,
        string StandaloneDeck, string StandaloneModel, string StandaloneDup, int StandaloneFieldsCount,
        bool UsingOffline, bool UseOfflineAnki, bool NpcAvailable,
        bool VocabKnownAvailable, bool VocabIgnoreAvailable, bool SyncKnownToJiten, bool SyncIgnoreToJiten);

    private static readonly string[] HitboxWindowIds = Enumerable.Range(0, 8).Select(static i => $"##hachidori-webview-hit-{i}").ToArray();
    private static readonly string[] HitboxButtonIds = Enumerable.Range(0, 8).Select(static i => $"##wv-btn-{i}").ToArray();

    private static readonly (ImGuiMouseButton Btn, CoreWebView2MouseEventVirtualKeys Key, CoreWebView2MouseEventKind Down, CoreWebView2MouseEventKind Dbl, CoreWebView2MouseEventKind Up)[] MouseButtons =
    [
        (ImGuiMouseButton.Left, CoreWebView2MouseEventVirtualKeys.LeftButton, CoreWebView2MouseEventKind.LeftButtonDown, CoreWebView2MouseEventKind.LeftButtonDoubleClick, CoreWebView2MouseEventKind.LeftButtonUp),
        (ImGuiMouseButton.Right, CoreWebView2MouseEventVirtualKeys.RightButton, CoreWebView2MouseEventKind.RightButtonDown, CoreWebView2MouseEventKind.RightButtonDoubleClick, CoreWebView2MouseEventKind.RightButtonUp),
        (ImGuiMouseButton.Middle, CoreWebView2MouseEventVirtualKeys.MiddleButton, CoreWebView2MouseEventKind.MiddleButtonDown, CoreWebView2MouseEventKind.MiddleButtonDoubleClick, CoreWebView2MouseEventKind.MiddleButtonUp),
    ];

    private readonly Configuration config;
    private readonly HachidoriService service;
    private readonly Offline.OfflineMode? offline;
    private readonly Func<MediaMiner?> getMedia;
    private readonly string userDataRoot;
    private readonly HachidoriWebAdapter adapter;
    private readonly HachidoriWebBridge bridge;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object hostLock = new();
    private readonly bool[] capturedButtons = new bool[3];

    private volatile WebViewPopupHost? host;
    private string? activeSessionDataFolder, lastSyncedHostVersion;
    private volatile string? controllerError;
    private bool controllerMode, startAttempted, snapshotDirty = true, lastUsingOffline, lastUseOfflineAnki, pointerInsideWebView, disposed, ankiPrewarmed;
    private int storagePushRunning, storagePushQueued;
    private ConfigWatch? lastConfigWatch;
    private nint cachedGameHwnd;
    private long nextHwndRetryTicks, lastDrawTicks, nextIdleGeomPollTicks;
    private int cachedClientX, cachedClientY, cachedClientW = 1, cachedClientH = 1;
    private bool cachedGameVisible = true, hasCachedGeom;
    private Vector2 cachedVpPos, cachedVpSize;
    private DateTime lastSyncKick = DateTime.MinValue;
    private float lastScaleX = 1f, lastScaleY = 1f;
    private int lastMouseX = int.MinValue, lastMouseY = int.MinValue;
    private CoreWebView2MouseEventVirtualKeys lastMouseKeys;

    public WebViewPopupController(
        Configuration config, HachidoriService service, Offline.OfflineMode? offline, string configDirectory,
        Func<MediaMiner?> getMedia, Func<StatsTracker?> getStats, Func<bool> npcAvailable,
        Action<string, string> onNpcCapture, Action<string> onOpenSettings)
    {
        (this.config, this.service, this.offline, this.getMedia) = (config, service, offline, getMedia);
        (lastUsingOffline, lastUseOfflineAnki) = (service.UsingOffline, service.UseOfflineAnki);
        userDataRoot = Path.Combine(configDirectory, "webview2-data");
        Bundles = new HachidoriBundleManager(Path.Combine(configDirectory, "hachidori-web"));
        adapter = new HachidoriWebAdapter(config, service, offline, getMedia, getStats, npcAvailable);
        bridge = new HachidoriWebBridge(() => HachidoriWebAdapter.OptionsFrom(config), adapter)
        {
            OnNpcCaptureRequested = onNpcCapture,
            OnOpenExternalUrl = url => { if (!FfxivDictionary.TryOpenUrl(url, out var err) && err is not null) DiagnosticLog.Write("webview", $"Could not open external URL: {err}"); },
            OnOpenSettings = onOpenSettings,
        };

        service.Link.ConnectionChanged += OnConnectionChanged;
        service.Link.SnapshotChanged += OnSnapshotChanged;
        service.Link.WordStatusChanged += OnWordStatusChanged;
        if (offline is not null) offline.Changed += OnOfflineChanged;
        Bundles.BundleChanged += OnBundleChanged;
        DalamudServices.Framework.Update += OnFrameworkUpdate;

        if (config.UseWebViewPopup && config.FollowHachidoriTheme && PlatformSupported) StartInitialSync();
        else if (config.UseWebViewPopup && !PlatformSupported)
            DiagnosticLog.Milestone("webview", $"Skipping WebView2 on {PlatformInfo.Current.DisplayName}; using built-in ImGui popup renderer.");
        _ = Task.Run(() => PruneStaleSessionFolders(userDataRoot));
    }

    public HachidoriBundleManager Bundles { get; }
    public Action<string, double>? OnMiningNotice { get => bridge.OnMiningNotice; set => bridge.OnMiningNotice = value; }
    public bool PlatformSupported => PlatformInfo.Current.SupportsWebView2Overlay;
    public bool Active => !disposed && PlatformSupported && config.UseWebViewPopup && config.FollowHachidoriTheme && host is { IsReady: true };
    public bool RuntimeAvailable => PlatformSupported && WebViewPopupHost.IsRuntimeAvailable(out _);
    public string? LastError => !PlatformSupported ? null : host?.LastError ?? controllerError ?? Bundles.LastError;
    public string StatusText => !PlatformSupported
        ? $"Hachidori Web (WebView2) is Windows-only — using built-in ImGui renderer on {PlatformInfo.Current.DisplayName}."
        : host?.StatusText ?? (Bundles.Ready ? "Starting WebView2 host…" : "Waiting for Hachidori Web bundle…");
    public bool AnyOpen => Active && host is { AnyOpen: true };
    public bool IsPointerCaptured => capturedButtons[0] || capturedButtons[1] || capturedButtons[2];
    public bool Asleep => host is { IsAsleep: true };
    public int VisibleCount => Active && host is { } h ? h.VisibleCount : 0;
    public int MatchedLength => Active && host is { } h ? h.MatchedLength : 0;
    public string? LoadedVersion => host?.LoadedVersion ?? Bundles.ActiveVersion;
    public bool SmokeTestPassed => host?.SmokeTestPassed ?? false;
    public bool UsedFallbackSelector => host?.UsedFallbackSelector ?? false;

    private Vector2 ToViewport(ImGuiViewportPtr vp, Vector2 s) => new((s.X - vp.Pos.X) * lastScaleX, (s.Y - vp.Pos.Y) * lastScaleY);
    private Vector2 ToScreen(ImGuiViewportPtr vp, float x, float y) => new(vp.Pos.X + x / MathF.Max(0.01f, lastScaleX), vp.Pos.Y + y / MathF.Max(0.01f, lastScaleY));

    private void OnFrameworkUpdate(Dalamud.Plugin.Services.IFramework _)
    {
        if (disposed || host is not { IsReady: true } h) return;
        var last = Interlocked.Read(ref lastDrawTicks);
        if (last > 0 && Stopwatch.GetElapsedTime(last).TotalMilliseconds > 250 && (h.AnyOpen || h.VisibleCount > 0))
            h.SyncOverlayFrame(0, 0, 1, 1, gameVisible: false, 0);
    }

    public void NotifySettingsChanged()
    {
        snapshotDirty = true;
        adapter.TrimCaches();
        if (!PlatformSupported || !config.UseWebViewPopup || !config.FollowHachidoriTheme) { ShutdownHostAsync(); return; }
        if (host is null && !startAttempted) StartInitialSync();
    }

    public void TrimCaches() => adapter.TrimCaches();

    public void AttachVocabActions(
        Func<bool> knownAvailable, Func<bool> ignoreAvailable,
        Func<bool> syncKnownToJiten, Func<bool> syncIgnoreToJiten,
        Func<IReadOnlyList<string>> getKnownWords, Func<IReadOnlyList<string>> getIgnoredWords,
        Action<string, string> onToggleKnown, Action<string, string> onToggleIgnore)
    {
        bridge.VocabKnownAvailable = knownAvailable;
        bridge.VocabIgnoreAvailable = ignoreAvailable;
        bridge.SyncKnownToJiten = syncKnownToJiten;
        bridge.SyncIgnoreToJiten = syncIgnoreToJiten;
        bridge.GetKnownWords = getKnownWords;
        bridge.GetIgnoredWords = getIgnoredWords;
        bridge.OnMarkKnownRequested = onToggleKnown;
        bridge.OnIgnoreWordRequested = onToggleIgnore;
        NotifyVocabActionsChanged();
    }

    public void NotifyVocabActionsChanged()
    {
        host?.PushIgnoredWordsUpdate(
            bridge.VocabIgnoreAvailable?.Invoke() ?? false,
            bridge.GetIgnoredWords?.Invoke(),
            bridge.SyncIgnoreToJiten?.Invoke() ?? false,
            bridge.VocabKnownAvailable?.Invoke() ?? false,
            bridge.GetKnownWords?.Invoke(),
            bridge.SyncKnownToJiten?.Invoke() ?? false);
    }

    private void DisposeHostAsync(WebViewPopupHost stale, string? folder)
    {
        stale.OnAudioPlaybackChanged = null;
        _ = Task.Run(async () =>
        {
            try { stale.Dispose(); } catch { }
            SafeIo.TryDeleteDirectory(folder);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                await Task.Delay(500).ConfigureAwait(false);
                SafeIo.TryDeleteDirectory(folder);
            }
        });
    }

    private void ShutdownHostAsync()
    {
        WebViewPopupHost? toDispose; string? folder;
        lock (hostLock)
        {
            startAttempted = false;
            if (host is null) return;
            (toDispose, folder, host, activeSessionDataFolder) = (host, activeSessionDataFolder, null, null);
        }
        getMedia()?.PluginAudio.SetExternalPlaying(false);
        DiagnosticLog.Milestone("webview", "Stopping WebView2 overlay host (disabled in settings / Low preset) to release memory.");
        DisposeHostAsync(toDispose, folder);
    }

    public Task<bool> SyncBundleNowAsync(bool force = true) =>
        !PlatformSupported ? Task.FromResult(false) : Task.Run(async () =>
        {
            var ok = await Bundles.EnsureBundleAsync(service.Link.Connected ? service.Link.HostVersion : null, config.WebViewBundlePath, true, force, lifetime.Token).ConfigureAwait(false);
            if (ok) EnsureHostStarted(restartIfFailed: true);
            return ok;
        });

    public bool ContainsScreenPoint(Vector2 screenPos)
    {
        if (!Active) return false;
        var pt = ToViewport(ImGui.GetMainViewport(), screenPos);
        return host!.ContainsViewportPoint(pt.X, pt.Y);
    }

    public void ShowLookup(string sentence, int charIndex, Vector2 anchorMinScreen, Vector2 anchorMaxScreen, string documentTitle, int tokenLength = 1, long? lineId = null)
    {
        if (!Active) return;
        var vp = ImGui.GetMainViewport();
        host!.ShowLookup(sentence, charIndex, ToViewport(vp, anchorMinScreen), ToViewport(vp, anchorMaxScreen), documentTitle, tokenLength, lineId);
    }

    public void CloseAll() => host?.CloseAll();
    public void CloseFrom(int depth) => host?.CloseFrom(depth);
    public void SendCommand(string action) => host?.SendCommand(action);
    public void ScrollPopup(int depth, float deltaY) => host?.ScrollPopup(depth, deltaY);
    public void SetControllerMode(bool active) { controllerMode = active; host?.SetControllerMode(active); }

    public (Vector2 Min, Vector2 Max)? PopupRectScreen(int depth)
    {
        if (!Active || host!.GetPopupLayerRect(depth) is not { } r) return null;
        var vp = ImGui.GetMainViewport();
        return (ToScreen(vp, r.Left, r.Top), ToScreen(vp, r.Right, r.Bottom));
    }

    public IReadOnlyList<(RichBlock Block, IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)> Cells)> GetScanTargets(int depth)
    {
        if (!Active) return [];
        var raw = host!.GetScanBlocks(depth);
        if (raw.Count == 0) return [];
        var vp = ImGui.GetMainViewport();
        var result = new List<(RichBlock, IReadOnlyList<(int, Vector2, Vector2)>)>(raw.Count);
        foreach (var item in raw)
        {
            var cells = new List<(int, Vector2, Vector2)>(item.Cells.Count);
            foreach (var (idx, l, t, r, b) in item.Cells) cells.Add((idx, ToScreen(vp, l, t), ToScreen(vp, r, b)));
            if (cells.Count > 0) result.Add((item.Block, cells));
        }
        return result;
    }

    public void ScanPopupAt(int parentDepth, Vector2 screenPoint)
    {
        if (!Active) return;
        var pt = ToViewport(ImGui.GetMainViewport(), screenPoint);
        host!.ScanPopupAt(parentDepth, pt.X, pt.Y);
    }

    public void SetControllerCursor(IReadOnlyList<(Vector2 Min, Vector2 Max)>? screenRects, string? colorCss = null)
    {
        if (!Active) return;
        if (screenRects is null || screenRects.Count == 0) { host!.SetControllerCursor(null, colorCss); return; }
        var vp = ImGui.GetMainViewport();
        var mapped = new List<(float, float, float, float)>(screenRects.Count);
        foreach (var (min, max) in screenRects) { var a = ToViewport(vp, min); var b = ToViewport(vp, max); mapped.Add((a.X, a.Y, b.X, b.Y)); }
        host!.SetControllerCursor(mapped, colorCss);
    }

    public void Draw(Vector2 mouseScreenPos)
    {
        if (disposed) return;
        Interlocked.Exchange(ref lastDrawTicks, Stopwatch.GetTimestamp());
        if (!PlatformSupported || !config.UseWebViewPopup || !config.FollowHachidoriTheme)
        {
            ReleasePointerState(0, 0);
            if (host is { } stale) { if (stale.AnyOpen) stale.CloseAll(); ShutdownHostAsync(); }
            return;
        }
        if (host is null && Bundles.Ready && !startAttempted) EnsureHostStarted();
        var activeHost = host;
        if (activeHost is null || !activeHost.IsReady) { ReleasePointerState(0, 0); return; }

        HandleBackendModeChange();
        if (!ankiPrewarmed)
        {
            ankiPrewarmed = true;
            _ = service.AnkiStatusAsync();
        }
        if (HasConfigChanged() || snapshotDirty)
        {
            snapshotDirty = false;
            ScheduleStoragePush(activeHost);
        }

        var vp = ImGui.GetMainViewport();
        var nowTicks = Stopwatch.GetTimestamp();
        var vpChanged = !hasCachedGeom || vp.Pos != cachedVpPos || vp.Size != cachedVpSize;
        nint gameHwnd;
        int clientX, clientY, clientW, clientH;
        bool gameVisible;
        if (activeHost.AnyOpen || activeHost.HasPendingLookup || vpChanged || nowTicks >= nextIdleGeomPollTicks)
        {
            gameHwnd = FindGameWindowHandle();
            clientX = (int)MathF.Round(vp.Pos.X);
            clientY = (int)MathF.Round(vp.Pos.Y);
            clientW = Math.Max(1, (int)MathF.Round(vp.Size.X));
            clientH = Math.Max(1, (int)MathF.Round(vp.Size.Y));
            gameVisible = true;
            if (gameHwnd != 0)
            {
                gameVisible = IsWindowVisible(gameHwnd) && !IsIconic(gameHwnd);
                var pt = default(Point);
                if (gameVisible && GetClientRect(gameHwnd, out var rect) && ClientToScreen(gameHwnd, ref pt) && rect.Right > rect.Left && rect.Bottom > rect.Top)
                    (clientX, clientY, clientW, clientH) = (pt.X, pt.Y, rect.Right - rect.Left, rect.Bottom - rect.Top);
            }
            (cachedClientX, cachedClientY, cachedClientW, cachedClientH, cachedGameVisible, cachedVpPos, cachedVpSize, hasCachedGeom) =
                (clientX, clientY, clientW, clientH, gameVisible, vp.Pos, vp.Size, true);
            nextIdleGeomPollTicks = nowTicks + Stopwatch.Frequency / 10;
        }
        else
        {
            (gameHwnd, clientX, clientY, clientW, clientH, gameVisible) =
                (cachedGameHwnd, cachedClientX, cachedClientY, cachedClientW, cachedClientH, cachedGameVisible);
        }
        lastScaleX = clientW / MathF.Max(1f, vp.Size.X);
        lastScaleY = clientH / MathF.Max(1f, vp.Size.Y);
        activeHost.SyncOverlayFrame(clientX, clientY, clientW, clientH, gameVisible, gameHwnd);
        DrawHitboxesAndForwardInput(vp, mouseScreenPos, clientW, clientH, gameVisible);
    }

    private void ScheduleStoragePush(WebViewPopupHost targetHost)
    {
        Interlocked.Exchange(ref storagePushQueued, 1);
        if (Interlocked.CompareExchange(ref storagePushRunning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                while (!disposed && Interlocked.Exchange(ref storagePushQueued, 0) != 0)
                {
                    var currentHost = host ?? targetHost;
                    if (currentHost is not { IsReady: true }) break;
                    var projected = bridge.BuildProjectedSnapshot();
                    currentHost.PushStorageUpdate(projected, config.AudioVolume, adapter.NpcPicturesAvailable,
                        bridge.VocabIgnoreAvailable?.Invoke() ?? false,
                        bridge.GetIgnoredWords?.Invoke(),
                        bridge.SyncIgnoreToJiten?.Invoke() ?? false,
                        bridge.VocabKnownAvailable?.Invoke() ?? false,
                        bridge.GetKnownWords?.Invoke(),
                        bridge.SyncKnownToJiten?.Invoke() ?? false);
                }
            }
            catch (Exception ex) { DiagnosticLog.Fault("webview", ex, "Background storage projection push failed", DiagLevel.Info); }
            finally
            {
                Volatile.Write(ref storagePushRunning, 0);
                if (!disposed && Volatile.Read(ref storagePushQueued) != 0 && host is { IsReady: true } retryHost)
                    ScheduleStoragePush(retryHost);
            }
        });
    }

    private void DrawHitboxesAndForwardInput(ImGuiViewportPtr vp, Vector2 mouseScreenPos, int clientW, int clientH, bool gameVisible)
    {
        if (host is null || !gameVisible || host.VisibleCount <= 0) { ReleasePointerState(0, 0); return; }
        var rects = host.GetPopupRects();
        if (rects.Length == 0) { ReleasePointerState(0, 0); return; }

        const ImGuiWindowFlags HitboxFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoBringToFrontOnFocus;
        const ImGuiButtonFlags AllButtons = ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle;

        bool anyHovered = false, anyActive = false;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        try
        {
            for (var i = 0; i < rects.Length; i++)
            {
                var r = rects[i];
                var min = ToScreen(vp, r.Left, r.Top);
                var sz = new Vector2(MathF.Max(1f, (r.Right - r.Left) / lastScaleX), MathF.Max(1f, (r.Bottom - r.Top) / lastScaleY));
                ImGui.SetNextWindowPos(min, ImGuiCond.Always);
                ImGui.SetNextWindowSize(sz, ImGuiCond.Always);
                var winId = i < HitboxWindowIds.Length ? HitboxWindowIds[i] : $"##hachidori-webview-hit-{i}";
                var btnId = i < HitboxButtonIds.Length ? HitboxButtonIds[i] : $"##wv-btn-{i}";
                if (ImGui.Begin(winId, HitboxFlags))
                {
                    unsafe { ImGuiP.BringWindowToDisplayFront(ImGuiP.GetCurrentWindow()); }
                    ImGui.InvisibleButton(btnId, sz, AllButtons);
                    anyHovered |= ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
                    anyActive |= ImGui.IsItemActive();
                }
                ImGui.End();
            }
        }
        finally { ImGui.PopStyleVar(3); }

        var mvp = ToViewport(vp, mouseScreenPos);
        int px = Math.Clamp((int)MathF.Round(mvp.X), 0, Math.Max(0, clientW - 1)), py = Math.Clamp((int)MathF.Round(mvp.Y), 0, Math.Max(0, clientH - 1));
        var io = ImGui.GetIO();
        var keys = CoreWebView2MouseEventVirtualKeys.None;
        if (io.KeyShift) keys |= CoreWebView2MouseEventVirtualKeys.Shift;
        if (io.KeyCtrl) keys |= CoreWebView2MouseEventVirtualKeys.Control;
        foreach (var m in MouseButtons) if (ImGui.IsMouseDown(m.Btn)) keys |= m.Key;

        if (anyHovered || anyActive || IsPointerCaptured)
        {
            if (anyHovered) ApplyWebViewCursor(host.SystemCursorId);
            if (!pointerInsideWebView || px != lastMouseX || py != lastMouseY || keys != lastMouseKeys)
            {
                host.SendMouseInput(CoreWebView2MouseEventKind.Move, keys, 0, px, py);
                (pointerInsideWebView, lastMouseX, lastMouseY, lastMouseKeys) = (true, px, py, keys);
            }
        }
        else if (pointerInsideWebView)
        {
            host.SendMouseInput(CoreWebView2MouseEventKind.Leave, CoreWebView2MouseEventVirtualKeys.None, 0, 0, 0);
            (pointerInsideWebView, lastMouseX, lastMouseY) = (false, int.MinValue, int.MinValue);
        }

        for (var i = 0; i < MouseButtons.Length; i++)
        {
            var m = MouseButtons[i];
            if (anyHovered && ImGui.IsMouseDoubleClicked(m.Btn)) { capturedButtons[i] = true; host.SendMouseInput(m.Dbl, keys | m.Key, 0, px, py); }
            else if (anyHovered && ImGui.IsMouseClicked(m.Btn)) { capturedButtons[i] = true; host.SendMouseInput(m.Down, keys | m.Key, 0, px, py); }
            if (capturedButtons[i] && !ImGui.IsMouseDown(m.Btn)) { capturedButtons[i] = false; host.SendMouseInput(m.Up, keys & ~m.Key, 0, px, py); }
        }

        if (anyHovered)
        {
            if (io.MouseWheel != 0f) host.SendMouseInput(CoreWebView2MouseEventKind.Wheel, keys, unchecked((uint)(int)MathF.Round(io.MouseWheel * 120f)), px, py);
            if (io.MouseWheelH != 0f) host.SendMouseInput(CoreWebView2MouseEventKind.HorizontalWheel, keys, unchecked((uint)(int)MathF.Round(io.MouseWheelH * 120f)), px, py);
        }
    }

    private void ReleasePointerState(int px, int py)
    {
        if (host is { IsReady: true } h)
        {
            for (var i = 0; i < MouseButtons.Length; i++)
                if (capturedButtons[i]) h.SendMouseInput(MouseButtons[i].Up, CoreWebView2MouseEventVirtualKeys.None, 0, px, py);
            if (pointerInsideWebView) h.SendMouseInput(CoreWebView2MouseEventKind.Leave, CoreWebView2MouseEventVirtualKeys.None, 0, 0, 0);
        }
        Array.Clear(capturedButtons);
        (pointerInsideWebView, lastMouseX, lastMouseY) = (false, int.MinValue, int.MinValue);
    }

    private static void ApplyWebViewCursor(uint id)
    {
        var cursor = id switch
        {
            32649 => ImGuiMouseCursor.Hand, 32513 => ImGuiMouseCursor.TextInput, 32644 => ImGuiMouseCursor.ResizeEw,
            32645 => ImGuiMouseCursor.ResizeNs, 32642 => ImGuiMouseCursor.ResizeNwse, 32643 => ImGuiMouseCursor.ResizeNesw,
            32646 => ImGuiMouseCursor.ResizeAll, 32648 => ImGuiMouseCursor.NotAllowed, _ => ImGuiMouseCursor.None,
        };
        if (cursor != ImGuiMouseCursor.None) ImGui.SetMouseCursor(cursor);
    }

    private void StartInitialSync()
    {
        if (Bundles.Ready) EnsureHostStarted();
        if (!config.AutoSyncWebViewBundle && Bundles.Ready) return;
        _ = Task.Run(async () =>
        {
            var ok = await Bundles.EnsureBundleAsync(service.Link.Connected ? service.Link.HostVersion : null, config.WebViewBundlePath, true, false, lifetime.Token).ConfigureAwait(false);
            if (ok && !disposed) EnsureHostStarted();
        });
    }

    private void EnsureHostStarted(bool restartIfFailed = false)
    {
        if (!PlatformSupported || !config.UseWebViewPopup || !config.FollowHachidoriTheme) return;
        lock (hostLock)
        {
            if (disposed || !Bundles.Ready || !config.UseWebViewPopup || !config.FollowHachidoriTheme) return;
            if (host is not null)
            {
                if (!restartIfFailed || !host.IsFailed) return;
                var (failedHost, failedFolder) = (host, activeSessionDataFolder);
                (host, activeSessionDataFolder) = (null, null);
                DisposeHostAsync(failedHost, failedFolder);
            }
            startAttempted = true;
            controllerError = null;
            if (!WebViewPopupHost.IsRuntimeAvailable(out _))
            {
                controllerError = "Microsoft Edge WebView2 Runtime is not installed.";
                DiagnosticLog.Milestone("webview", "Microsoft Edge WebView2 Runtime not detected; falling back to ImGui popup renderer.");
                return;
            }
            try
            {
                var sessionFolder = Path.Combine(userDataRoot, $"run-{Guid.NewGuid():N}");
                activeSessionDataFolder = sessionFolder;
                WebViewPopupHost? created = null;
                created = new WebViewPopupHost(sessionFolder, bridge, Bundles, headless: false)
                {
                    OnAudioPlaybackChanged = playing => { if (ReferenceEquals(host, created)) getMedia()?.PluginAudio.SetExternalPlaying(playing); },
                };
                host = created;
                if (controllerMode) host.SetControllerMode(true);
            }
            catch (Exception ex) { controllerError = $"Failed to create WebViewPopupHost: {ex.Message}"; DiagnosticLog.Write("webview", controllerError); }
        }
    }

    private void PruneStaleSessionFolders(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            string? active; lock (hostLock) active = activeSessionDataFolder;
            foreach (var dir in Directory.EnumerateDirectories(root, "run-*"))
                if (active is null || !string.Equals(Path.GetFullPath(dir), Path.GetFullPath(active), StringComparison.OrdinalIgnoreCase))
                    SafeIo.TryDeleteDirectory(dir);
        }
        catch (Exception ex) { DiagnosticLog.Fault("webview", ex, "Could not prune old WebView2 session folders", DiagLevel.Info); }
    }

    private void HandleBackendModeChange()
    {
        if (service.UsingOffline == lastUsingOffline && service.UseOfflineAnki == lastUseOfflineAnki) return;
        (lastUsingOffline, lastUseOfflineAnki) = (service.UsingOffline, service.UseOfflineAnki);
        bridge.InvalidateProjection();
        snapshotDirty = true;
        ankiPrewarmed = false;
        host?.CloseAll();
        host?.NotifyWordStatusChanged();
    }

    private void OnConnectionChanged()
    {
        snapshotDirty = true;
        HandleBackendModeChange();
        if (!PlatformSupported || !service.Link.Connected || !config.UseWebViewPopup || !config.FollowHachidoriTheme || !config.AutoSyncWebViewBundle) return;
        var hostVer = service.Link.HostVersion;
        if (string.IsNullOrWhiteSpace(hostVer) || (hostVer == lastSyncedHostVersion && hostVer == Bundles.ActiveVersion) || (DateTime.UtcNow - lastSyncKick).TotalSeconds < 15) return;
        (lastSyncKick, lastSyncedHostVersion) = (DateTime.UtcNow, hostVer);
        _ = Task.Run(async () =>
        {
            if (await Bundles.EnsureBundleAsync(hostVer, config.WebViewBundlePath, true, false, lifetime.Token).ConfigureAwait(false) && !disposed)
                EnsureHostStarted();
        });
    }

    private void OnOfflineChanged() { snapshotDirty = true; HandleBackendModeChange(); }
    private void OnSnapshotChanged() => snapshotDirty = true;
    private void OnWordStatusChanged() => host?.NotifyWordStatusChanged();
    private void OnBundleChanged() { snapshotDirty = true; if (!disposed && config.UseWebViewPopup && config.FollowHachidoriTheme && host is null && Bundles.Ready) EnsureHostStarted(); }

    private bool HasConfigChanged()
    {
        var sa = config.StandaloneAnki;
        var cur = new ConfigWatch(HachidoriWebAdapter.OptionsFrom(config), config.DictionarySource, sa.PreferStandalone,
            sa.Deck, sa.Model, sa.DuplicateBehavior, sa.Fields.Count, service.UsingOffline, service.UseOfflineAnki, adapter.NpcPicturesAvailable,
            bridge.VocabKnownAvailable?.Invoke() ?? false, bridge.VocabIgnoreAvailable?.Invoke() ?? false,
            bridge.SyncKnownToJiten?.Invoke() ?? false, bridge.SyncIgnoreToJiten?.Invoke() ?? false);
        if (lastConfigWatch == cur) return false;
        lastConfigWatch = cur;
        return true;
    }

    private nint FindGameWindowHandle()
    {
        if (cachedGameHwnd != 0 && IsWindow(cachedGameHwnd)) return cachedGameHwnd;
        var now = Stopwatch.GetTimestamp();
        if (now < nextHwndRetryTicks) return 0;
        nextHwndRetryTicks = now + Stopwatch.Frequency / 2;
        try { using var proc = Process.GetCurrentProcess(); return cachedGameHwnd = proc.MainWindowHandle; }
        catch (Exception ex) { DiagnosticLog.Fault("webview", ex, "Could not read the game window handle"); return cachedGameHwnd = 0; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        DalamudServices.Framework.Update -= OnFrameworkUpdate;
        service.Link.ConnectionChanged -= OnConnectionChanged;
        service.Link.SnapshotChanged -= OnSnapshotChanged;
        service.Link.WordStatusChanged -= OnWordStatusChanged;
        if (offline is not null) offline.Changed -= OnOfflineChanged;
        Bundles.BundleChanged -= OnBundleChanged;
        lifetime.Cancel();
        WebViewPopupHost? toDispose; string? session;
        lock (hostLock) (toDispose, session, host, activeSessionDataFolder) = (host, activeSessionDataFolder, null, null);
        toDispose?.Dispose();
        SafeIo.TryDeleteDirectory(session);
        adapter.Dispose(); Bundles.Dispose(); lifetime.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
}
