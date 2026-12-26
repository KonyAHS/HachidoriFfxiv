using System.Drawing;
using System.Reflection;
using HachidoriFfxiv.Rendering;
using Microsoft.Web.WebView2.Core;

namespace HachidoriFfxiv.WebView;

public readonly record struct OverlayRect(int Left, int Top, int Right, int Bottom)
{
    public bool Contains(float x, float y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
}

public sealed record WebPopupScanBlock(RichBlock Block, IReadOnlyList<(int Index, float Left, float Top, float Right, float Bottom)> Cells);

public sealed record WebViewInspectResult(
    string Renderer, string Theme, string Variant, int VisibleCount, string Text, string Background, string BorderColor, string Color,
    bool HasNpcButton, int NpcButtonCount, int MaxNpcButtonsPerBar, bool HasMineButton, string MineButtonState,
    bool HasAudioButton, bool AudioButtonVisible, OverlayRect[] Rects, OverlayRect? NpcButtonRect = null,
    bool HasIgnoreButton = false, int IgnoreButtonCount = 0, bool HasKnownButton = false, int KnownButtonCount = 0);

/// <summary>Persistent, transparent, visual-only DirectComposition WebView2 overlay running on a dedicated STA thread.</summary>
public sealed class WebViewPopupHost : IDisposable
{
    internal const string AssetHost = "hachidori.ffxiv.local", OverlayHost = "ffxiv-host.local";
    private const string HostPageUrl = $"https://{OverlayHost}/host.html";
    private const uint WmAppInvoke = 0x8000 + 42;
    private static readonly Guid IidIDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
    private static readonly string HostHtmlAsset = ReadEmbeddedAsset("host.html");
    private static readonly string BridgeJsAsset = ReadEmbeddedAsset("ffxiv-bridge.js");
    private static readonly string OverlayModeAsset = ReadEmbeddedAsset("overlay-mode.js");

    private readonly string userDataFolder, windowClassName;
    private readonly HachidoriWebBridge bridge;
    private readonly HachidoriBundleManager bundles;
    private readonly bool headless;
    private readonly ConcurrentQueue<Action> staQueue = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<WebViewInspectResult>> inspectWaiters = new();
    private readonly ManualResetEventSlim hwndReady = new(false);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Thread staThread;
    private readonly WndProcDelegate wndProcDelegate;
    private readonly Timer idleTimer;
    private readonly object rectsLock = new(), scanBlocksLock = new();
    private readonly Dictionary<int, List<WebPopupScanBlock>> popupScanBlocks = new();

    private nint hwnd, dcompDevice, dcompTarget, dcompVisual, lastGameHwnd;
    private int staThreadId, bundleNavigationSeq, nextInspectId, staExited, lastX, lastY, lastW = 1280, lastH = 720;
    private object? dcompVisualRcw;
    private CoreWebView2Environment? environment;
    private CoreWebView2CompositionController? compositionController;
    private CoreWebView2Controller? controller;
    private CoreWebView2? webView;
    private string? mappedBundlePath, mappedBundleVersion, lastCursorJson;
    private volatile bool disposed, initialized, ready, failed, smokeTestPassed, usedFallbackSelector, asleep, audioPlaying;
    private volatile string? lastError;
    private volatile string statusText = "Starting WebView2…";
    private volatile int visibleCount, matchedLength;
    private volatile uint systemCursorId;
    private OverlayRect[] popupRects = [], popupLayerRects = [];
    private bool controllerMode, overlayShown;
    private long lookupPendingUntilUtcTicks, nextZOrderCheckTicks;
    private readonly TaskCompletionSource<bool> readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WebViewPopupHost(
        string userDataFolder, HachidoriWebBridge bridge, HachidoriBundleManager bundles,
        nint ownerHwnd = 0, bool headless = false, int initialWidth = 1280, int initialHeight = 720)
    {
        _ = ownerHwnd;
        (this.userDataFolder, this.bridge, this.bundles, this.headless) = (userDataFolder, bridge, bundles, headless);
        (lastW, lastH) = (Math.Max(320, initialWidth), Math.Max(240, initialHeight));
        windowClassName = $"HachidoriFfxivWebView_{Guid.NewGuid():N}";
        wndProcDelegate = WndProc;
        bundles.BundleChanged += OnBundleChanged;
        idleTimer = new Timer(_ => PostToSta(SleepOnSta));
        staThread = new Thread(RunStaLoop) { Name = "HachidoriFfxiv.WebView2", IsBackground = true };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
    }

    public bool IsReady => ready && !failed && !disposed;
    public bool IsFailed => failed;
    public string? LastError => lastError;
    public string StatusText => statusText;
    public int VisibleCount => visibleCount;
    public bool AnyOpen => visibleCount > 0;
    public bool HasPendingLookup => Interlocked.Read(ref lookupPendingUntilUtcTicks) > DateTime.UtcNow.Ticks;
    public int MatchedLength => matchedLength;
    public uint SystemCursorId => systemCursorId;
    public string? LoadedVersion => mappedBundleVersion;
    public bool SmokeTestPassed => smokeTestPassed;
    public bool UsedFallbackSelector => usedFallbackSelector;
    /// <summary>How long the page stays awake without a popup or a message. Asleep it takes about 20 MB instead of 370, and it wakes within a lookup.</summary>
    public TimeSpan SleepAfter { get; init; } = TimeSpan.FromSeconds(20);
    public bool IsAsleep => asleep;
    internal nint OverlayHwnd => hwnd;
    public Action<bool>? OnAudioPlaybackChanged { get; set; }

    public Task<bool> WaitUntilReadyAsync(TimeSpan timeout) => readyTcs.Task.WaitAsync(timeout);

    public static bool IsRuntimeAvailable(out string? version)
    {
        if (!PlatformInfo.Current.SupportsWebView2Overlay) { version = null; return false; }
        try { version = CoreWebView2Environment.GetAvailableBrowserVersionString(); return !string.IsNullOrWhiteSpace(version); }
        catch { version = null; return false; }
    }

    public bool ContainsViewportPoint(float x, float y)
    {
        OverlayRect[] cur; lock (rectsLock) cur = popupRects;
        for (var i = 0; i < cur.Length; i++) if (cur[i].Contains(x, y)) return true;
        return false;
    }

    public OverlayRect[] GetPopupRects() { lock (rectsLock) return popupRects; }
    public OverlayRect? GetPopupLayerRect(int depth) { lock (rectsLock) return depth >= 0 && depth < popupLayerRects.Length ? popupLayerRects[depth] : null; }
    public IReadOnlyList<WebPopupScanBlock> GetScanBlocks(int depth) { lock (scanBlocksLock) return popupScanBlocks.TryGetValue(depth, out var list) ? [.. list] : []; }

    public void SyncOverlayFrame(int clientScreenX, int clientScreenY, int clientWidth, int clientHeight, bool gameVisible, nint targetGameHwnd = 0)
    {
        if (disposed || headless || hwnd == 0) return;
        lastGameHwnd = targetGameHwnd;
        var shouldShow = gameVisible && IsReady && (visibleCount > 0 || Interlocked.Read(ref lookupPendingUntilUtcTicks) > DateTime.UtcNow.Ticks);
        int w = Math.Max(1, clientWidth), h = Math.Max(1, clientHeight);
        var geomChanged = clientScreenX != lastX || clientScreenY != lastY || w != lastW || h != lastH;
        if (!geomChanged && shouldShow == overlayShown)
        {
            if (!shouldShow || targetGameHwnd == 0) return;
            var nowTicks = Stopwatch.GetTimestamp();
            if (nowTicks < nextZOrderCheckTicks) return;
            nextZOrderCheckTicks = nowTicks + Stopwatch.Frequency / 10;
            if (IsDirectlyAbove(hwnd, targetGameHwnd)) return;
        }
        nextZOrderCheckTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
        (lastX, lastY, lastW, lastH, overlayShown) = (clientScreenX, clientScreenY, w, h, shouldShow);

        PostToSta(() =>
        {
            if (hwnd == 0) return;
            if (controller is not null && controller.Bounds != new Rectangle(0, 0, lastW, lastH))
            {
                controller.Bounds = new Rectangle(0, 0, lastW, lastH);
                CommitDirectComposition();
            }
            if (!shouldShow)
            {
                if (geomChanged) SetWindowPos(hwnd, 0, lastX, lastY, lastW, lastH, SwpNoActivate | SwpNoZOrder | SwpHideWindow);
                else ShowWindow(hwnd, SwHide);
                return;
            }
            ShowOverlayAbove(targetGameHwnd, syncTopMost: true);
        });
    }

    private void ShowOverlayAbove(nint targetGameHwnd, bool syncTopMost)
    {
        if (syncTopMost && targetGameHwnd != 0)
        {
            var gameTopMost = (GetWindowLongPtr(targetGameHwnd, GwlExStyle).ToInt64() & WsExTopMost) != 0;
            var overlayTopMost = (GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() & WsExTopMost) != 0;
            if (overlayTopMost && !gameTopMost) SetWindowPos(hwnd, -2, 0, 0, 0, 0, SwpNoActivate | 0x0003u);
        }
        var insertAfter = ResolveInsertAfter(hwnd, targetGameHwnd);
        var flags = SwpNoActivate | SwpShowWindow | (insertAfter == HwndNoChange ? SwpNoZOrder : 0);
        SetWindowPos(hwnd, insertAfter == HwndNoChange ? 0 : insertAfter, lastX, lastY, lastW, lastH, flags);
        CommitDirectComposition();
    }

    public void SendMouseInput(CoreWebView2MouseEventKind kind, CoreWebView2MouseEventVirtualKeys virtualKeys, uint mouseData, int x, int y)
    {
        if (disposed || !IsReady) return;
        PostToSta(() =>
        {
            if (disposed || compositionController is null) return;
            try { compositionController.SendMouseInput(kind, virtualKeys, mouseData, new Point(x, y)); }
            catch (Exception ex) { DiagnosticLog.Write("webview", $"SendMouseInput({kind}) failed: {ex.Message}"); }
        });
    }

    public void PushStorageUpdate(JsonObject snapshot, float audioVolume, bool npcPicturesAvailable,
        bool vocabIgnoreAvailable = false, IReadOnlyList<string>? ignoredWords = null, bool syncIgnoreToJiten = false,
        bool vocabKnownAvailable = false, IReadOnlyList<string>? knownWords = null, bool syncKnownToJiten = false)
    {
        if (IsReady)
            PostJson(new()
            {
                ["kind"] = "storageUpdate", ["snapshot"] = snapshot.Parent is null ? snapshot : snapshot.DeepClone(),
                ["audioVolume"] = Math.Clamp(audioVolume, 0f, 1f), ["npcPicturesAvailable"] = npcPicturesAvailable,
                ["vocabKnownAvailable"] = vocabKnownAvailable, ["syncKnownToJiten"] = syncKnownToJiten,
                ["knownWords"] = ToJsonArray(knownWords),
                ["vocabIgnoreAvailable"] = vocabIgnoreAvailable, ["syncIgnoreToJiten"] = syncIgnoreToJiten,
                ["ignoredWords"] = ToJsonArray(ignoredWords),
            });
    }

    public void PushIgnoredWordsUpdate(bool vocabIgnoreAvailable, IReadOnlyList<string>? ignoredWords, bool syncIgnoreToJiten,
        bool vocabKnownAvailable = false, IReadOnlyList<string>? knownWords = null, bool syncKnownToJiten = false)
    {
        if (IsReady)
            PostJson(new()
            {
                ["kind"] = "ignoredWordsUpdate",
                ["vocabKnownAvailable"] = vocabKnownAvailable, ["syncKnownToJiten"] = syncKnownToJiten,
                ["knownWords"] = ToJsonArray(knownWords),
                ["vocabIgnoreAvailable"] = vocabIgnoreAvailable, ["syncIgnoreToJiten"] = syncIgnoreToJiten,
                ["ignoredWords"] = ToJsonArray(ignoredWords),
            });
    }

    private static JsonArray ToJsonArray(IReadOnlyList<string>? items)
    {
        var arr = new JsonArray();
        if (items is not null)
            for (var i = 0; i < items.Count; i++) arr.Add(items[i]);
        return arr;
    }

    public void NotifyWordStatusChanged() { if (IsReady) PostJson(new() { ["kind"] = "wordStatusChanged" }); }

    public void ShowLookup(string sentence, int charIndex, Vector2 anchorMin, Vector2 anchorMax, string documentTitle, int tokenLength = 1, long? lineId = null)
    {
        if (!IsReady) return;
        bridge.CancelPendingPreflights();
        var (normSentence, normIndex, normTokenLength) = HachidoriWebBridge.NormalizeLookupContext(sentence, charIndex, tokenLength);
        if (normSentence.Length == 0 || normIndex >= normSentence.Length) return;
        bridge.SetActiveLookupContext(normSentence, normIndex, lineId);
        Interlocked.Exchange(ref lookupPendingUntilUtcTicks, DateTime.UtcNow.AddMilliseconds(750).Ticks);
        var showOverlay = !headless;
        if (showOverlay) overlayShown = true;
        var anchorW = MathF.Max(8f, anchorMax.X - anchorMin.X);
        var anchorH = MathF.Max(12f, anchorMax.Y - anchorMin.Y);
        PostToSta(() =>
        {
            if (showOverlay && hwnd != 0 && !IsWindowVisible(hwnd)) ShowOverlayAbove(lastGameHwnd, syncTopMost: false);
            var json = new JsonObject
            {
                ["kind"] = "showLookup", ["sentence"] = normSentence, ["charIndex"] = normIndex, ["tokenLength"] = normTokenLength, ["documentTitle"] = documentTitle,
                ["anchorRect"] = new JsonObject { ["left"] = anchorMin.X, ["top"] = anchorMin.Y, ["width"] = anchorW, ["height"] = anchorH },
            }.ToJsonString();
            WakeOnSta();
            try { webView?.PostWebMessageAsJson(json); }
            catch (Exception ex) { DiagnosticLog.Write("webview", $"PostWebMessage failed: {ex.Message}"); }
        });
    }

    public void CloseAll()
    {
        bridge.CancelPendingPreflights();
        bridge.ClearActiveLookupContext();
        Interlocked.Exchange(ref lookupPendingUntilUtcTicks, 0);
        if (IsReady) PostJson(new() { ["kind"] = "closeAll" });
    }

    public void CloseFrom(int depth)
    {
        if (depth <= 0) { CloseAll(); return; }
        if (IsReady) PostJson(new() { ["kind"] = "closeFrom", ["depth"] = depth });
    }

    public void SetControllerMode(bool active)
    {
        controllerMode = active;
        if (!active) { lastCursorJson = null; lock (scanBlocksLock) popupScanBlocks.Clear(); }
        if (IsReady) PostJson(new() { ["kind"] = "controllerMode", ["active"] = active });
    }

    public void ScanPopupAt(int parentDepth, float viewportX, float viewportY)
    {
        if (IsReady) PostJson(new() { ["kind"] = "scanPopup", ["depth"] = parentDepth, ["x"] = viewportX, ["y"] = viewportY });
    }

    public void SetControllerCursor(IReadOnlyList<(float Left, float Top, float Right, float Bottom)>? rects, string? colorCss = null)
    {
        if (!IsReady) return;
        var arr = new JsonArray((rects ?? []).Select(r => (JsonNode)new JsonObject
        {
            ["left"] = MathF.Round(r.Left), ["top"] = MathF.Round(r.Top), ["right"] = MathF.Round(r.Right), ["bottom"] = MathF.Round(r.Bottom),
        }).ToArray());
        var json = new JsonObject { ["kind"] = "controllerCursor", ["rects"] = arr, ["color"] = colorCss ?? "" }.ToJsonString();
        if (string.Equals(json, lastCursorJson, StringComparison.Ordinal)) return;
        lastCursorJson = json;
        PostRawJson(json);
    }

    public void SendCommand(string action) { if (IsReady) PostJson(new() { ["kind"] = "command", ["action"] = action }); }
    public void ScrollPopup(int depth, float deltaY) { if (IsReady) PostJson(new() { ["kind"] = "scroll", ["depth"] = depth, ["deltaY"] = deltaY }); }
    public void ReloadBundle(bool force = false) => PostToSta(() => _ = NavigateActiveBundleAsync(force));

    public async Task<WebViewInspectResult> InspectAsync(TimeSpan? timeout = null)
    {
        if (!IsReady) throw new InvalidOperationException(lastError ?? "WebView2 host is not ready.");
        var id = Interlocked.Increment(ref nextInspectId);
        var tcs = new TaskCompletionSource<WebViewInspectResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        inspectWaiters[id] = tcs;
        PostJson(new() { ["kind"] = "inspect", ["id"] = id });
        try { return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        finally { inspectWaiters.TryRemove(id, out _); }
    }

    public Task<byte[]> CapturePngAsync()
    {
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        PostToSta(async () =>
        {
            try
            {
                if (webView is null) throw new InvalidOperationException("WebView2 is not initialized.");
                WakeOnSta();
                using var ms = new MemoryStream();
                await webView.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
                tcs.TrySetResult(ms.ToArray());
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    private void OnBundleChanged() { if (!disposed && initialized) ReloadBundle(force: true); }

    private bool PostToSta(Action action)
    {
        if (disposed || Volatile.Read(ref staExited) != 0) return false;
        staQueue.Enqueue(action);
        if (hwnd != 0) PostMessage(hwnd, WmAppInvoke, 0, 0);
        return true;
    }

    private void ClearPopupState()
    {
        visibleCount = matchedLength = 0;
        Interlocked.Exchange(ref lookupPendingUntilUtcTicks, 0);
        lastCursorJson = null;
        lock (rectsLock) { popupRects = []; popupLayerRects = []; }
        lock (scanBlocksLock) popupScanBlocks.Clear();
    }

    private void HideOverlayImmediate()
    {
        overlayShown = false;
        if (hwnd != 0 && !headless) try { ShowWindow(hwnd, SwHide); } catch { }
    }

    private void PostJson(JsonObject payload) => PostRawJson(payload.ToJsonString());
    private void PostRawJson(string json) => PostToSta(() =>
    {
        WakeOnSta();
        try { webView?.PostWebMessageAsJson(json); }
        catch (Exception ex) { DiagnosticLog.Write("webview", $"PostWebMessage failed: {ex.Message}"); }
    });

    private void WakeOnSta()
    {
        if (disposed) return;
        idleTimer.Change(SleepAfter, Timeout.InfiniteTimeSpan);
        if (!asleep || webView is null || controller is null) return;
        asleep = false;
        try
        {
            webView.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            controller.IsVisible = true;
            webView.Resume();
        }
        catch (Exception ex) { DiagnosticLog.Write("webview", $"Could not wake the popup page: {ex.Message}", DiagLevel.Warn); }
    }

    /// <summary>Suspends the page's processes. The page keeps its state, but receives nothing until <see cref="WakeOnSta"/>.</summary>
    private async void SleepOnSta()
    {
        if (disposed || asleep || webView is null || controller is null) return;
        if (!IsReady || AnyOpen || HasPendingLookup || audioPlaying) { idleTimer.Change(SleepAfter, Timeout.InfiniteTimeSpan); return; }
        asleep = true;
        try
        {
            controller.IsVisible = false;
            webView.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await webView.TrySuspendAsync();
        }
        catch (Exception ex) { DiagnosticLog.Write("webview", $"Could not suspend the idle popup page: {ex.Message}", DiagLevel.Debug); }
    }

    private void RunStaLoop()
    {
        staThreadId = GetCurrentThreadId();
        try
        {
            CreateOverlayWindow();
            SynchronizationContext.SetSynchronizationContext(new Win32SyncContext(this));
            try { hwndReady.Set(); } catch (ObjectDisposedException) { }
            _ = InitializeWebViewAsync();
            while (GetMessage(out var msg, 0, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
        }
        catch (Exception ex) { Fail($"WebView2 STA loop failed: {ex.Message}"); try { hwndReady.Set(); } catch (ObjectDisposedException) { } }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            CleanupOnSta();
            Interlocked.Exchange(ref staExited, 1);
            if (disposed) { try { hwndReady.Dispose(); } catch { } try { lifetime.Dispose(); } catch { } }
        }
    }

    private sealed class Win32SyncContext(WebViewPopupHost owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => owner.PostToSta(() => d(state));
        public override void Send(SendOrPostCallback d, object? state)
        {
            if (GetCurrentThreadId() == owner.staThreadId) { d(state); return; }
            using var done = new ManualResetEventSlim(false);
            Exception? captured = null;
            if (!owner.PostToSta(() => { try { d(state); } catch (Exception ex) { captured = ex; } finally { done.Set(); } })) return;
            done.Wait(TimeSpan.FromSeconds(5));
            if (captured is not null) throw captured;
        }
    }

    private void CreateOverlayWindow()
    {
        var hInst = GetModuleHandle(null);
        var wc = new WndClassEx { cbSize = (uint)Marshal.SizeOf<WndClassEx>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProcDelegate), hInstance = hInst, lpszClassName = windowClassName };
        RegisterClassEx(ref wc);
        hwnd = CreateWindowEx(WsExToolWindow | WsExNoActivate | WsExTransparent | WsExLayered | WsExNoRedirectionBitmap,
            windowClassName, "HachidoriFfxivOverlay", WsPopup, headless ? -32000 : lastX, headless ? -32000 : lastY, lastW, lastH, 0, 0, hInst, 0);
        if (hwnd == 0) throw new InvalidOperationException($"CreateWindowEx failed (Win32 error {Marshal.GetLastWin32Error()}).");
        SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha);
        if (headless) ShowWindow(hwnd, SwShowNoActivate);
    }

    private unsafe void InitializeDirectComposition()
    {
        if (!PlatformInfo.Current.IsDirectCompositionAvailable)
            throw new InvalidOperationException($"DirectComposition is not available on {PlatformInfo.Current.DisplayName}.");
        var iid = IidIDCompositionDevice;
        var hr = DCompositionCreateDevice(0, ref iid, out dcompDevice);
        if (hr != 0 || dcompDevice == 0) throw new InvalidOperationException($"DCompositionCreateDevice failed (HRESULT 0x{hr:X8}).");

        var devVtbl = *(nint**)dcompDevice;
        nint target = 0, visual = 0;
        if ((hr = ((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)devVtbl[6])(dcompDevice, hwnd, 1, &target)) != 0 || target == 0)
            throw new InvalidOperationException($"IDCompositionDevice::CreateTargetForHwnd failed (HRESULT 0x{hr:X8}).");
        dcompTarget = target;
        if ((hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)devVtbl[7])(dcompDevice, &visual)) != 0 || visual == 0)
            throw new InvalidOperationException($"IDCompositionDevice::CreateVisual failed (HRESULT 0x{hr:X8}).");
        dcompVisual = visual;
        if ((hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)dcompTarget)[3])(dcompTarget, dcompVisual)) != 0)
            throw new InvalidOperationException($"IDCompositionTarget::SetRoot failed (HRESULT 0x{hr:X8}).");
        CommitDirectComposition();
    }

    private unsafe void CommitDirectComposition()
    {
        if (dcompDevice != 0) ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)dcompDevice)[3])(dcompDevice);
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            statusText = "Checking WebView2 runtime…";
            if (!IsRuntimeAvailable(out var runtimeVersion)) throw new InvalidOperationException("Microsoft Edge WebView2 Runtime is not installed.");
            statusText = "Initializing DirectComposition…";
            InitializeDirectComposition();
            statusText = "Creating WebView2 environment…";
            Directory.CreateDirectory(userDataFolder);
            var envOptions = new CoreWebView2EnvironmentOptions("--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows --autoplay-policy=no-user-gesture-required");
            environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOptions).WaitAsync(TimeSpan.FromSeconds(15), lifetime.Token);
            if (disposed || hwnd == 0) return;
            environment.ProcessInfosChanged += (_, _) => ReportProcesses();

            statusText = "Creating WebView2 composition controller…";
            var ctrlTask = environment.CreateCoreWebView2CompositionControllerAsync(hwnd);
            try { compositionController = await ctrlTask.WaitAsync(TimeSpan.FromSeconds(15), lifetime.Token); }
            catch { _ = ctrlTask.ContinueWith(t => { if (t.IsCompletedSuccessfully) try { t.Result.Close(); } catch { } }, TaskScheduler.Default); throw; }
            if (disposed || hwnd == 0) { try { compositionController.Close(); } catch { } compositionController = null; return; }

            controller = compositionController;
            controller.DefaultBackgroundColor = Color.Transparent;
            compositionController.RootVisualTarget = dcompVisualRcw = Marshal.GetObjectForIUnknown(dcompVisual);
            CommitDirectComposition();
            controller.Bounds = new Rectangle(0, 0, lastW, lastH);
            controller.IsVisible = true;
            compositionController.CursorChanged += (_, _) => { try { systemCursorId = compositionController.SystemCursorId; } catch { systemCursorId = 0; } };

            webView = controller.CoreWebView2;
            var s = webView.Settings;
            s.IsScriptEnabled = s.IsWebMessageEnabled = true;
            s.AreDefaultScriptDialogsEnabled = s.IsStatusBarEnabled = s.AreDefaultContextMenusEnabled = false;
#if DEBUG
            s.AreDevToolsEnabled = true;
#else
            s.AreDevToolsEnabled = false;
#endif
            webView.NavigationStarting += (_, a) => { if (!IsTrustedHostUrl(a.Uri)) { a.Cancel = true; DiagnosticLog.Warn("webview", $"Blocked WebView2 navigation outside host origin: {a.Uri}"); } };
            // The page's policy already limits scripts, styles and images to the plugin's own files.
            foreach (var context in new[] { CoreWebView2WebResourceContext.Fetch, CoreWebView2WebResourceContext.XmlHttpRequest, CoreWebView2WebResourceContext.Media, CoreWebView2WebResourceContext.EventSource, CoreWebView2WebResourceContext.Ping })
                webView.AddWebResourceRequestedFilter("*", context);
            webView.WebResourceRequested += OnWebResourceRequested;
            webView.NewWindowRequested += (_, a) => { a.Handled = true; if (a.IsUserInitiated && !string.IsNullOrWhiteSpace(a.Uri)) bridge.OnOpenExternalUrl?.Invoke(a.Uri); };
            webView.WebMessageReceived += OnWebMessageReceived;
            webView.NavigationCompleted += (_, a) => { if (!a.IsSuccess) Fail($"WebView2 navigation failed: {a.WebErrorStatus}"); };
            webView.ProcessFailed += (_, a) =>
            {
                DiagnosticLog.Write("webview", $"WebView2 process failed: {a.ProcessFailedKind}");
                if (a.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    Fail($"WebView2 process exited ({a.ProcessFailedKind}).");
            };

            var hostAssetsDir = Path.Combine(userDataFolder, "ffxiv-host");
            Directory.CreateDirectory(hostAssetsDir);
            File.WriteAllText(Path.Combine(hostAssetsDir, "host.html"), HostHtmlAsset, Encoding.UTF8);
            File.WriteAllText(Path.Combine(hostAssetsDir, "ffxiv-bridge.js"), BridgeJsAsset, Encoding.UTF8);
            File.WriteAllText(Path.Combine(hostAssetsDir, "overlay-mode.js"), OverlayModeAsset, Encoding.UTF8);
            webView.SetVirtualHostNameToFolderMapping(OverlayHost, hostAssetsDir, CoreWebView2HostResourceAccessKind.Allow);

            initialized = true;
            statusText = "Loading Hachidori Web…";
            DiagnosticLog.Milestone("webview", $"Initialized DirectComposition WebView2 runtime {runtimeVersion}.");
            await NavigateActiveBundleAsync();
        }
        catch (Exception ex) { Fail($"WebView2 initialization failed: {ex.Message}"); }
    }

    private Task NavigateActiveBundleAsync(bool forceReload = false)
    {
        if (disposed || webView is null) return Task.CompletedTask;
        if (!bundles.Ready || bundles.ActivePath is not { } bundlePath) { lastError = bundles.LastError ?? "Waiting for Hachidori Web bundle sync…"; return Task.CompletedTask; }
        if (!forceReload && string.Equals(mappedBundlePath, bundlePath, StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;

        ready = smokeTestPassed = usedFallbackSelector = false;
        ClearPopupState();
        HideOverlayImmediate();
        SetAudioPlaying(false);
        WakeOnSta();
        (mappedBundlePath, mappedBundleVersion) = (bundlePath, bundles.ActiveVersion);
        var seq = Interlocked.Increment(ref bundleNavigationSeq);
        webView.SetVirtualHostNameToFolderMapping(AssetHost, bundlePath, CoreWebView2HostResourceAccessKind.Allow);
        DiagnosticLog.Write("webview", $"Loading Hachidori Web v{mappedBundleVersion} from {bundlePath}");
        if (seq == 1 || !string.Equals(webView.Source, HostPageUrl, StringComparison.OrdinalIgnoreCase)) webView.Navigate(HostPageUrl);
        else webView.Reload();
        return Task.CompletedTask;
    }

    internal static bool IsTrustedHostUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && uri.Host.Equals(OverlayHost, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Equals("/host.html", StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var origin = e.Request.Headers.Contains("Origin") ? e.Request.Headers.GetHeader("Origin") : null;
        if (bridge.Network.Allows(e.Request.Uri, e.Request.Method, origin)) return;
        e.Response = environment?.CreateWebResourceResponse(null, 403, "Blocked", string.Empty);
        DiagnosticLog.Warn("webview", $"Blocked a popup request to {(Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ? uri.Host : "an invalid address")}, which is not one of the audio sources set up in Hachidori.");
    }

    private void ReportProcesses()
    {
        try { PerfTelemetry.PopupProcesses = environment?.GetProcessInfos().Select(static p => p.ProcessId).ToArray() ?? []; }
        catch (Exception ex) { DiagnosticLog.Write("webview", $"Could not list the popup's processes: {ex.Message}", DiagLevel.Debug); }
    }

    private void SetAudioPlaying(bool playing) { audioPlaying = playing; OnAudioPlaybackChanged?.Invoke(playing); }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsTrustedHostUrl(e.Source)) { DiagnosticLog.Warn("webview", $"Dropped WebView2 message from untrusted source: {e.Source}"); return; }
        JsonObject? msg;
        try { msg = JsonNode.Parse(e.WebMessageAsJson) as JsonObject; } catch { return; }
        if (msg is null) return;

        switch (msg["kind"]?.ToString())
        {
            case "loaded":
                PostJson(new()
                {
                    ["kind"] = "init", ["snapshot"] = bridge.BuildProjectedSnapshot(), ["audioVolume"] = bridge.AudioVolume,
                    ["npcPicturesAvailable"] = bridge.NpcPicturesAvailable?.Invoke() ?? false,
                    ["vocabKnownAvailable"] = bridge.VocabKnownAvailable?.Invoke() ?? false,
                    ["syncKnownToJiten"] = bridge.SyncKnownToJiten?.Invoke() ?? false,
                    ["knownWords"] = ToJsonArray(bridge.GetKnownWords?.Invoke()),
                    ["vocabIgnoreAvailable"] = bridge.VocabIgnoreAvailable?.Invoke() ?? false,
                    ["syncIgnoreToJiten"] = bridge.SyncIgnoreToJiten?.Invoke() ?? false,
                    ["ignoredWords"] = ToJsonArray(bridge.GetIgnoredWords?.Invoke()),
                    ["bundleKey"] = $"{mappedBundleVersion ?? "0"}-{bundleNavigationSeq}",
                });
                return;
            case "ready":
                (ready, failed, lastError, statusText, smokeTestPassed) = (true, false, null, "Ready", true);
                usedFallbackSelector = JsonUtil.Bool(msg["usedFallbackSelector"]) || JsonUtil.Bool(msg["usedFallbackHostTag"]);
                var hostTag = JsonUtil.Str(msg["hostTag"]);
                bundles.MarkBootSuccess(mappedBundleVersion);
                DiagnosticLog.Milestone("webview", $"Hachidori Web v{msg["version"]} popup host ready (hostTag={hostTag}, fallbackSelector={usedFallbackSelector}).");
                if (usedFallbackSelector) DiagnosticLog.Warn("webview", $"Hachidori Web v{msg["version"]} required structural DOM fallback (hostTag={hostTag}); upstream CSS/tag names may have changed.");
                if (controllerMode) PostJson(new() { ["kind"] = "controllerMode", ["active"] = true });
                readyTcs.TrySetResult(true);
                return;
            case "bootError":
                var err = JsonUtil.OptStr(msg["error"]) ?? "Unknown boot error.";
                DiagnosticLog.Milestone("webview", $"Hachidori Web v{mappedBundleVersion} failed boot/smoke test: {err}", DiagLevel.Warn);
                var prevPath = mappedBundlePath;
                if (bundles.MarkBootFailure(mappedBundleVersion, err) && bundles.ActivePath is not null && !string.Equals(bundles.ActivePath, prevPath, StringComparison.OrdinalIgnoreCase))
                {
                    DiagnosticLog.Write("webview", $"Rolled back to Hachidori Web v{bundles.ActiveVersion}; reloading.");
                    if (!string.Equals(mappedBundlePath, bundles.ActivePath, StringComparison.OrdinalIgnoreCase)) _ = NavigateActiveBundleAsync();
                }
                else Fail($"Hachidori Web boot failed: {err}");
                return;
            case "rpc":
                var id = JsonUtil.Int(msg["id"]);
                var inner = msg["message"] as JsonObject ?? new JsonObject();
                _ = Task.Run(async () =>
                {
                    try { PostJson(new() { ["kind"] = "rpcReply", ["id"] = id, ["reply"] = await bridge.HandleRpcAsync(inner, lifetime.Token).ConfigureAwait(false) }); }
                    catch (Exception ex) { PostJson(new() { ["kind"] = "rpcReply", ["id"] = id, ["error"] = ex.Message }); }
                });
                return;
            case "rects":
                var count = JsonUtil.Int(msg["visibleCount"]);
                lock (rectsLock) { popupRects = ParseRects(msg["rects"]); popupLayerRects = ParseRects(msg["layerRects"]); }
                visibleCount = count;
                if (count == 0) lock (scanBlocksLock) popupScanBlocks.Clear();
                return;
            case "popupTexts": HandlePopupTextsMessage(msg); return;
            case "audioPlayback": SetAudioPlaying(JsonUtil.Bool(msg["playing"])); return;
            case "lookupMiss": if (visibleCount == 0) Interlocked.Exchange(ref lookupPendingUntilUtcTicks, 0); return;
            case "match": matchedLength = JsonUtil.Int(msg["length"]); return;
            case "npcCapture": bridge.OnNpcCaptureRequested?.Invoke(JsonUtil.Str(msg["expression"]), JsonUtil.Str(msg["reading"])); return;
            case "markKnown": bridge.OnMarkKnownRequested?.Invoke(JsonUtil.Str(msg["expression"]), JsonUtil.Str(msg["reading"])); return;
            case "ignoreWord": bridge.OnIgnoreWordRequested?.Invoke(JsonUtil.Str(msg["expression"]), JsonUtil.Str(msg["reading"])); return;
            case "openExternal": if (JsonUtil.OptStr(msg["url"]) is { } u) bridge.OnOpenExternalUrl?.Invoke(u); return;
            case "openSettings": bridge.OnOpenSettings?.Invoke(JsonUtil.Str(msg["section"])); return;
            case "inspectReply":
                if (inspectWaiters.TryRemove(JsonUtil.Int(msg["id"]), out var tcs))
                    tcs.TrySetResult(new WebViewInspectResult(
                        JsonUtil.Str(msg["renderer"]), JsonUtil.Str(msg["theme"]), JsonUtil.Str(msg["variant"]), JsonUtil.Int(msg["visibleCount"]),
                        JsonUtil.Str(msg["text"]), JsonUtil.Str(msg["background"]), JsonUtil.Str(msg["borderColor"]), JsonUtil.Str(msg["color"]),
                        JsonUtil.Bool(msg["hasNpcButton"]), JsonUtil.Int(msg["npcButtonCount"]), JsonUtil.Int(msg["maxNpcButtonsPerBar"]),
                        JsonUtil.Bool(msg["hasMineButton"]), JsonUtil.Str(msg["mineButtonState"]),
                        JsonUtil.Bool(msg["hasAudioButton"]), JsonUtil.Bool(msg["audioButtonVisible"]),
                        ParseRects(msg["rects"]), msg["npcButtonRect"] is JsonObject nr ? ParseRect(nr) : null,
                        JsonUtil.Bool(msg["hasIgnoreButton"]), JsonUtil.Int(msg["ignoreButtonCount"]),
                        JsonUtil.Bool(msg["hasKnownButton"]), JsonUtil.Int(msg["knownButtonCount"])));
                return;
        }
    }

    private static OverlayRect ParseRect(JsonObject r) => new(JsonUtil.Int(r["left"]), JsonUtil.Int(r["top"]), JsonUtil.Int(r["right"]), JsonUtil.Int(r["bottom"]));
    private static OverlayRect[] ParseRects(JsonNode? node) => (node as JsonArray ?? []).OfType<JsonObject>().Select(ParseRect).ToArray();

    private void HandlePopupTextsMessage(JsonObject msg)
    {
        lock (scanBlocksLock)
        {
            var prev = new Dictionary<int, List<WebPopupScanBlock>>(popupScanBlocks);
            popupScanBlocks.Clear();
            if (msg["layers"] is not JsonArray layersArr) return;
            foreach (var layerNode in layersArr.OfType<JsonObject>())
            {
                var depth = JsonUtil.Int(layerNode["depth"]);
                prev.TryGetValue(depth, out var prevBlocks);
                var nextBlocks = new List<WebPopupScanBlock>();
                var blockIdx = 0;
                foreach (var bn in (layerNode["blocks"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var text = JsonUtil.Str(bn["text"]);
                    var cells = (bn["cells"] as JsonArray ?? []).OfType<JsonArray>().Where(c => c.Count >= 5)
                        .Select(c => (JsonUtil.Int(c[0]), JsonUtil.Float(c[1]), JsonUtil.Float(c[2]), JsonUtil.Float(c[3]), JsonUtil.Float(c[4]))).ToList();
                    if (text.Length > 0 && cells.Count > 0)
                    {
                        var block = prevBlocks is not null && blockIdx < prevBlocks.Count && prevBlocks[blockIdx].Block.ScanText == text
                            ? prevBlocks[blockIdx].Block
                            : prevBlocks?.FirstOrDefault(b => b.Block.ScanText == text)?.Block ?? new RichBlock().Add(text);
                        nextBlocks.Add(new(block, cells));
                    }
                    blockIdx++;
                }
                if (nextBlocks.Count > 0) popupScanBlocks[depth] = nextBlocks;
            }
        }
    }

    private void Fail(string error)
    {
        (lastError, failed, ready) = (error, true, false);
        ClearPopupState();
        HideOverlayImmediate();
        SetAudioPlaying(false);
        DiagnosticLog.Write("webview", error);
        readyTcs.TrySetResult(false);
    }

    private nint WndProc(nint h, uint msg, nint wParam, nint lParam) => msg switch
    {
        WmAppInvoke => DrainStaQueue(),
        WmMouseActivate => MaNoActivate,
        WmNcHitTest => HtTransparent,
        WmEraseBkgnd => 1,
        WmClose => CloseOnSta(),
        WmDestroy => QuitOnSta(),
        _ => DefWindowProc(h, msg, wParam, lParam),
    };

    private nint DrainStaQueue()
    {
        while (staQueue.TryDequeue(out var a))
            try { a(); } catch (Exception ex) { DiagnosticLog.Write("webview", $"STA invoke error: {ex.Message}"); }
        return 0;
    }

    private nint CloseOnSta() { CleanupOnSta(); PostQuitMessage(0); return 0; }
    private static nint QuitOnSta() { PostQuitMessage(0); return 0; }

    private static bool IsDirectlyAbove(nint overlay, nint game)
    {
        var cur = GetWindow(game, GwHwndPrev);
        for (var i = 0; i < 8 && cur != 0; i++, cur = GetWindow(cur, GwHwndPrev))
            if (cur == overlay) return true;
            else if (IsWindowVisible(cur)) return false;
        return false;
    }

    private static nint ResolveInsertAfter(nint overlay, nint game)
    {
        if (game == 0) return HwndTop;
        var gameTopMost = (GetWindowLongPtr(game, GwlExStyle).ToInt64() & WsExTopMost) != 0;
        var prev = GetWindow(game, GwHwndPrev);
        if (prev == overlay) return HwndNoChange;
        if (prev == 0) return gameTopMost ? HwndTopMost : HwndTop;
        return (GetWindowLongPtr(prev, GwlExStyle).ToInt64() & WsExTopMost) != 0 && !gameTopMost ? HwndTop : prev;
    }

    private void CleanupOnSta()
    {
        try { if (compositionController is not null) compositionController.RootVisualTarget = null; } catch { }
        try { controller?.Close(); } catch { }
        (compositionController, controller, webView, environment) = (null, null, null, null);
        PerfTelemetry.PopupProcesses = [];
        if (dcompVisualRcw is not null) { try { Marshal.ReleaseComObject(dcompVisualRcw); } catch { } dcompVisualRcw = null; }
        foreach (var ptr in new[] { dcompVisual, dcompTarget, dcompDevice }) if (ptr != 0) try { Marshal.Release(ptr); } catch { }
        dcompVisual = dcompTarget = dcompDevice = 0;
        if (hwnd != 0) { try { DestroyWindow(hwnd); } catch { } hwnd = 0; }
        try { UnregisterClass(windowClassName, GetModuleHandle(null)); } catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearPopupState();
        HideOverlayImmediate();
        SetAudioPlaying(false);
        idleTimer.Dispose();
        bundles.BundleChanged -= OnBundleChanged;
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        readyTcs.TrySetResult(false);
        foreach (var (_, w) in inspectWaiters) w.TrySetCanceled();
        inspectWaiters.Clear();

        var joined = false;
        try
        {
            if (hwndReady.Wait(TimeSpan.FromSeconds(2)) && hwnd != 0)
            {
                PostMessage(hwnd, WmClose, 0, 0);
                joined = staThread.Join(TimeSpan.FromSeconds(3));
                if (!joined && staThreadId != 0) { PostThreadMessage(staThreadId, WmQuit, 0, 0); joined = staThread.Join(TimeSpan.FromSeconds(1)); }
            }
            else joined = Volatile.Read(ref staExited) != 0;
        }
        catch (ObjectDisposedException) { joined = true; }
        if (joined || Volatile.Read(ref staExited) != 0) { try { hwndReady.Dispose(); } catch { } try { lifetime.Dispose(); } catch { } }
    }

    private static string ReadEmbeddedAsset(string filename)
    {
        var name = $"HachidoriFfxiv.WebView.Assets.{filename}";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new FileNotFoundException($"Missing embedded WebView asset: {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private const int GwlExStyle = -20, SwHide = 0, SwShowNoActivate = 4;
    private const uint WsPopup = 0x80000000, WsExTopMost = 0x08, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExLayered = 0x80000, WsExNoRedirectionBitmap = 0x200000, WsExNoActivate = 0x08000000;
    private const uint LwaAlpha = 2, WmDestroy = 2, WmClose = 0x10, WmQuit = 0x12, WmEraseBkgnd = 0x14, WmMouseActivate = 0x21, WmNcHitTest = 0x84, SwpNoZOrder = 4, SwpNoActivate = 0x10, SwpShowWindow = 0x40, SwpHideWindow = 0x80, GwHwndPrev = 3;
    private const nint MaNoActivate = 3, HtTransparent = -1;
    private static readonly nint HwndTop = 0, HwndTopMost = new(-1), HwndNoChange = new(-99);

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx { public uint cbSize, style; public nint lpfnWndProc; public int cbClsExtra, cbWndExtra; public nint hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName, lpszClassName; public nint hIconSm; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int ptX, ptY; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? moduleName);
    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WndClassEx lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string className, nint hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(int threadId, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("dcomp.dll")] private static extern int DCompositionCreateDevice(nint dxgiDevice, ref Guid iid, out nint dcompositionDevice);
}
