using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv.Ui;

/// <summary>Freezes a snapshot of the FFXIV screen and visible native Japanese text blocks (including transient tooltips) for hover lookup and mining.</summary>
public sealed class FreezeFrameOverlay : Window, IDisposable
{
    private const ImGuiWindowFlags BackdropFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
        | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoBackground;

    private readonly Configuration config;
    private readonly NativeTextHover nativeHover;
    private readonly HachidoriService service;
    private readonly PopupManager popups;
    private readonly Action<string> openSearch;
    private readonly MiningHighlightService? highlights;
    private readonly List<IDalamudTextureWrap> deferredTextureDisposals = new();

    private bool active, capturing, regionsCaptured, needViewportCapture, showRegionOutlines = true;
    private NativeTextHover.FrozenRegion[] frozenRegions = [];
    private Task<IDalamudTextureWrap>? frameTextureTask;
    private IDalamudTextureWrap? frameTexture;
    private string summaryLabel = string.Empty;
    private DateTime enteredAt, suppressKeysUntilUtc;
    private bool primaryWasDown, escWasDown, gamepadBackWasDown, escPressedSinceLastDraw, lastImGuiWantTextInput;
    private VirtualKey suppressedVirtualKey = VirtualKey.NO_KEY;
    private int suppressedOsVk;

    public FreezeFrameOverlay(Configuration config, NativeTextHover nativeHover, HachidoriService service, PopupManager popups, Action<string> openSearch, MiningHighlightService? highlights = null)
        : base("##hachidori-freeze-frame-backdrop", BackdropFlags, forceMainWindow: true)
    {
        (this.config, this.nativeHover, this.service, this.popups, this.openSearch, this.highlights) = (config, nativeHover, service, popups, openSearch, highlights);
        RespectCloseHotkey = ForceMainWindow = InhibitAtkCollision = DisableWindowSounds = DisableFadeInFadeOut = true;
        AllowPinning = AllowClickthrough = ShowCloseButton = false;
        BgAlpha = 0f;
        DalamudServices.Framework.Update += OnFrameworkUpdate;
    }

    public bool Active => active || capturing || IsOpen;
    public new void Toggle() { if (Active) Exit(); else Enter(); }
    public void Enter() { if (!Active) BeginCapture(synchronousSnapshot: false); }
    public void Exit() => Exit(VirtualKey.NO_KEY, 0);
    public override void OnClose() { if (active || capturing) FinishExit(VirtualKey.ESCAPE, NativeInput.VkEscape); }

    public static string HotkeyLabel(FreezeHotkey key) => key switch
    {
        FreezeHotkey.CtrlShiftF => "Ctrl + Shift + F", FreezeHotkey.AltF => "Alt + F", FreezeHotkey.CtrlSpace => "Ctrl + Space",
        FreezeHotkey.Pause => "Pause / Break", FreezeHotkey.F9 => "F9", FreezeHotkey.ShiftMiddleClick => "Shift + Middle Click",
        FreezeHotkey.None => "Disabled (/hachidori freeze)", _ => key.ToString(),
    };

    private void Exit(VirtualKey suppressKey, int suppressOsVk) { if (!active && !capturing && !IsOpen) return; IsOpen = false; FinishExit(suppressKey, suppressOsVk); }

    private void FinishExit(VirtualKey suppressKey, int suppressOsVk)
    {
        capturing = active = regionsCaptured = needViewportCapture = escPressedSinceLastDraw = false;
        (frozenRegions, summaryLabel) = ([], string.Empty);
        popups.CloseAll();
        ReleaseTexture();
        if (suppressOsVk != 0)
        {
            (suppressedVirtualKey, suppressedOsVk, suppressKeysUntilUtc) = (suppressKey, suppressOsVk, DateTime.UtcNow.AddMilliseconds(300));
            NativeInput.ConsumeGameKey(suppressKey);
        }
    }

    private void BeginCapture(bool synchronousSnapshot)
    {
        popups.CloseAll();
        ReleaseTexture();
        capturing = needViewportCapture = true;
        active = regionsCaptured = escPressedSinceLastDraw = false;
        (frozenRegions, summaryLabel, enteredAt) = ([], string.Empty, DateTime.UtcNow);
        if (synchronousSnapshot) AcceptSnapshot(nativeHover.CaptureFreezeSnapshotNow(), $"synchronously via hotkey ({config.FreezeFrameHotkey})");
        else nativeHover.RequestFreezeSnapshot(captured => { if (capturing) AcceptSnapshot(captured, "via command/UI"); });
    }

    private void AcceptSnapshot(NativeTextHover.FrozenRegion[] captured, string source)
    {
        (frozenRegions, regionsCaptured) = (captured, true);
        var tips = frozenRegions.Where(r => r.IsTooltip).Select(r => r.Addon).Distinct(StringComparer.Ordinal).ToArray();
        summaryLabel = tips.Length > 0 ? $"{string.Join(", ", tips)} ({frozenRegions.Length} blocks)"
            : frozenRegions.Length > 0 ? $"{frozenRegions.Length} Japanese text blocks" : "No Japanese text detected";
        if (config.TokenizedHover) foreach (var r in frozenRegions.Where(r => r.IsTooltip).Take(8)) _ = service.SegmentAsync(r.Block.ScanText);
        DiagnosticLog.Write("freeze-frame", $"Captured {frozenRegions.Length} blocks {source}.");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (suppressedOsVk != 0)
        {
            if (now < suppressKeysUntilUtc && NativeInput.IsOsKeyDown(suppressedOsVk)) NativeInput.ConsumeGameKey(suppressedVirtualKey);
            else (suppressedOsVk, suppressedVirtualKey, suppressKeysUntilUtc) = (0, VirtualKey.NO_KEY, DateTime.MinValue);
        }
        if (!NativeInput.IsGameForeground()) { primaryWasDown = escWasDown = gamepadBackWasDown = false; return; }

        if (active || IsOpen)
        {
            var escDown = NativeInput.IsOsKeyDown(NativeInput.VkEscape);
            if (escDown && !escWasDown) escPressedSinceLastDraw = true;
            escWasDown = escDown;

            var padBackDown = false;
            try { padBackDown = DalamudServices.Gamepad.Raw(GamepadButtons.East) > 0; } catch { }
            if (padBackDown && !gamepadBackWasDown && (now - enteredAt).TotalMilliseconds > 250) escPressedSinceLastDraw = true;
            gamepadBackWasDown = padBackDown;
        }
        else escWasDown = gamepadBackWasDown = false;

        var hotkey = config.FreezeFrameHotkey;
        var primaryVk = PrimaryOsVk(hotkey);
        if (primaryVk == 0) { primaryWasDown = false; return; }

        var primaryDown = NativeInput.IsOsKeyDown(primaryVk);
        var primaryPressed = primaryDown && !primaryWasDown;
        primaryWasDown = primaryDown;
        if (!primaryPressed || !ModifiersMatch(hotkey)) return;

        var triggerVk = PrimaryVirtualKey(hotkey);
        if (!Active) { if (ShouldIgnoreHotkeyForTextInput(hotkey)) return; NativeInput.ConsumeGameKey(triggerVk); BeginCapture(synchronousSnapshot: true); }
        else if ((now - enteredAt).TotalMilliseconds > 180) { NativeInput.ConsumeGameKey(triggerVk); Exit(triggerVk, primaryVk); }
    }

    public void BeforeWindowsDraw()
    {
        lastImGuiWantTextInput = ImGui.GetIO().WantTextInput;
        if (capturing && needViewportCapture)
        {
            needViewportCapture = false;
            try
            {
                frameTextureTask = DalamudServices.TextureProvider.CreateFromImGuiViewportAsync(new ImGuiViewportTextureArgs
                    { ViewportId = ImGui.GetMainViewport().ID, TakeBeforeImGuiRender = true, AutoUpdate = false, KeepTransparency = false }, "Hachidori freeze frame");
            }
            catch (Exception ex) { DiagnosticLog.Write("freeze-frame", $"Viewport snapshot unavailable: {ex.Message}"); frameTextureTask = null; }
        }

        FlushDeferredTextures();
        if (frameTextureTask is { IsCompleted: true })
        {
            if (frameTextureTask.IsCompletedSuccessfully) frameTexture = frameTextureTask.Result;
            else if (frameTextureTask.IsFaulted) _ = frameTextureTask.Exception;
            frameTextureTask = null;
        }

        // Wait for the 1-frame GPU capture before opening so InhibitAtkCollision does not dismiss the tooltip first.
        if (capturing && regionsCaptured && (frameTextureTask is null || (DateTime.UtcNow - enteredAt).TotalMilliseconds > 220))
            { capturing = false; active = IsOpen = RequestFocus = true; BringToFront(); }

        var draining = suppressedOsVk != 0 && DateTime.UtcNow < suppressKeysUntilUtc && NativeInput.IsOsKeyDown(suppressedOsVk);
        if (active || IsOpen || draining) ImGui.SetNextFrameWantCaptureKeyboard(true);
    }

    public void AfterWindowsDraw()
    {
        if (!active && !IsOpen) { escPressedSinceLastDraw = false; return; }
        var escTriggered = escPressedSinceLastDraw || ImGui.IsKeyPressed(ImGuiKey.Escape, false);
        escPressedSinceLastDraw = false;
        if (escTriggered && (DateTime.UtcNow - enteredAt).TotalMilliseconds > 180) Exit(VirtualKey.ESCAPE, NativeInput.VkEscape);
    }

    public override bool DrawConditions() => active;

    public override void PreDraw()
    {
        var vp = ImGui.GetMainViewport();
        (Position, PositionCondition, Size, SizeCondition) = (vp.Pos, ImGuiCond.Always, vp.Size, ImGuiCond.Always);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
    }

    public override void PostDraw() => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        if (!IsFocused && !ImGui.IsAnyItemActive() && !ImGui.GetIO().WantTextInput) RequestFocus = true;
        var (vp, mouse, scale, draw) = (ImGui.GetMainViewport(), ImGui.GetMousePos(), ImGuiHelpers.GlobalScale, ImGui.GetWindowDrawList());
        var accent = CssColor.ToAbgr(PopupTheme.Current.Accent with { W = 1f });

        if (frameTexture is not null) draw.AddImage(frameTexture.Handle, vp.Pos, vp.Pos + vp.Size);
        else
        {
            draw.AddRectFilled(vp.Pos, vp.Pos + vp.Size, 0xB8101218);
            var (font, fontSize) = (ImGui.GetFont(), ImGui.GetFontSize());
            foreach (var r in frozenRegions)
            {
                var (min, max) = (r.ClipMin + vp.Pos, r.ClipMax + vp.Pos);
                draw.AddRectFilled(min - new Vector2(4, 3), max + new Vector2(4, 3), r.IsTooltip ? 0xE8181D2B : 0xB814161E, 4f);
                draw.AddRect(min - new Vector2(4, 3), max + new Vector2(4, 3), r.IsTooltip ? accent : 0x558899AA, 4f);
                draw.AddText(font, fontSize, min, 0xFFF2F5FA, r.Block.ScanText);
            }
        }
        draw.AddRect(vp.Pos + Vector2.One, vp.Pos + vp.Size - Vector2.One, (accent & 0x00FFFFFF) | 0xA0000000, 0f, ImDrawFlags.None, 2.5f);

        var topBarHovered = DrawControlPill(vp, scale);
        if (!active) return;

        var blocked = topBarHovered || popups.ContainsMouse(mouse);
        if ((DateTime.UtcNow - enteredAt).TotalMilliseconds > 180 && !blocked && ImGui.IsMouseClicked(ImGuiMouseButton.Right)) { Exit(); return; }

        NativeTextHover.FrozenRegion? hoveredRegion = null;
        NativeTextLayout.Cell? hoveredCell = null;
        foreach (var region in frozenRegions)
        {
            var (origin, clipMin, clipMax) = (region.Min + vp.Pos, region.ClipMin + vp.Pos, region.ClipMax + vp.Pos);
            if (showRegionOutlines && region.IsTooltip)
                draw.AddRect(clipMin - new Vector2(2f), clipMax + new Vector2(2f), (accent & 0x00FFFFFF) | 0x48000000, 3f, ImDrawFlags.None, 1f);

            if (highlights is { Active: true } hlSvc && !GameUiHeuristics.IsHudAddon(region.Addon))
            {
                var wordSpans = hlSvc.GetHighlights(region.Block.ScanText);
                if (wordSpans.Count > 0)
                    RichText.DrawNativeHighlights(draw, region.Layout.Cells, wordSpans, origin, region.Scale, clipMin, clipMax);
            }

            if (popups.HighlightFor(region.Block, 0) is { } hl)
            {
                var theme = PopupTheme.Current;
                var hlCol = theme.IsPlugin ? ImGui.GetColorU32(ImGuiCol.TextSelectedBg) : CssColor.ToAbgr(theme.Highlight);
                foreach (var g in region.Layout.Cells)
                {
                    if (g.Index < hl.Start || g.Index >= hl.End) continue;
                    var (gMin, gMax) = (Vector2.Max(origin + g.Min * region.Scale, clipMin), Vector2.Min(origin + g.Max * region.Scale, clipMax));
                    if (gMax.X > gMin.X && gMax.Y > gMin.Y) draw.AddRectFilled(gMin, gMax, hlCol);
                }
            }
            if (hoveredRegion is null && region.Layout.HitScreen(mouse, origin, region.Scale, clipMin, clipMax) is { } cell) (hoveredRegion, hoveredCell) = (region, cell);
        }

        if (hoveredRegion is not null && hoveredCell is { } hitCell && !blocked)
        {
            var addon = hoveredRegion.Addon;
            popups.Report(new TextHit(hoveredRegion.Block, hitCell.Index, hitCell.Min, hitCell.Max), 0, (block, index) =>
                new ScanContext(NameKana.Apply(block.ScanText, PlayerName.Replacements(config), ref index), index, $"{config.DocumentTitle} — {addon}"));
        }
    }

    private bool DrawControlPill(ImGuiViewportPtr vp, float scale)
    {
        var pad = new Vector2(12f * scale, 6f * scale);
        float margin = 12f * scale, gap = 8f * scale, rowGap = 6f * scale, btnH = ImGui.GetFrameHeight();
        var (label, outlineLabel) = ($"FREEZE FRAME  ·  {summaryLabel}  ·  Hover any text to look up", showRegionOutlines ? "Hide Boxes" : "Show Boxes");
        float outlineW = UiLayout.ButtonWidth(outlineLabel, gap), searchW = UiLayout.ButtonWidth("Send to Search", gap), exitW = UiLayout.ButtonWidth("Exit (Esc)", gap);
        float buttonsRowW = outlineW + gap + searchW + gap + exitW, maxPillW = MathF.Max(220f * scale, vp.Size.X - margin * 2f), maxInnerW = MathF.Max(140f * scale, maxPillW - pad.X * 2f);
        var singleTextSize = ImGui.CalcTextSize(label);
        var singleRow = singleTextSize.X + gap + buttonsRowW <= maxInnerW;
        var textSize = singleRow ? singleTextSize : ImGui.CalcTextSize(label, false, maxInnerW);

        var totalW = singleRow ? pad.X * 2f + singleTextSize.X + gap + buttonsRowW : MathF.Min(maxPillW, pad.X * 2f + MathF.Max(textSize.X, MathF.Min(maxInnerW, buttonsRowW)));
        var totalH = singleRow ? MathF.Max(textSize.Y, btnH) + pad.Y * 2f : pad.Y * 2f + textSize.Y + rowGap + btnH;
        var pillPos = new Vector2(Math.Clamp(vp.Pos.X + (vp.Size.X - totalW) * 0.5f, vp.Pos.X + margin, MathF.Max(vp.Pos.X + margin, vp.Pos.X + vp.Size.X - margin - totalW)), vp.Pos.Y + 14f * scale);

        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(pillPos, pillPos + new Vector2(totalW, totalH), 0xE6141720, 8f * scale);
        draw.AddRect(pillPos, pillPos + new Vector2(totalW, totalH), 0xAA68B8FF, 8f * scale, ImDrawFlags.None, 1.2f);

        float btnX, btnY;
        var textCol = new Vector4(0.86f, 0.94f, 1f, 1f);
        if (singleRow)
        {
            ImGui.SetCursorScreenPos(pillPos + new Vector2(pad.X, (totalH - textSize.Y) * 0.5f));
            ImGui.TextColored(textCol, label);
            (btnX, btnY) = (pillPos.X + pad.X + textSize.X + gap, pillPos.Y + (totalH - btnH) * 0.5f);
        }
        else
        {
            var innerW = totalW - pad.X * 2f;
            ImGui.SetCursorScreenPos(new Vector2(pillPos.X + pad.X + MathF.Max(0f, (innerW - textSize.X) * 0.5f), pillPos.Y + pad.Y));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + innerW); ImGui.TextColored(textCol, label); ImGui.PopTextWrapPos();
            (btnX, btnY) = (pillPos.X + pad.X + MathF.Max(0f, (innerW - buttonsRowW) * 0.5f), pillPos.Y + pad.Y + textSize.Y + rowGap);
        }

        ImGui.SetCursorScreenPos(new Vector2(btnX, btnY));
        if (ImGui.Button($"{outlineLabel}##ff-box", new Vector2(outlineW, btnH))) showRegionOutlines = !showRegionOutlines;
        ImGui.SetCursorScreenPos(new Vector2(btnX + outlineW + gap, btnY));
        if (ImGui.Button("Send to Search##ff-search", new Vector2(searchW, btnH)))
        {
            var src = frozenRegions.Any(r => r.IsTooltip) ? frozenRegions.Where(r => r.IsTooltip) : frozenRegions;
            var dump = string.Join("\n", src.Select(r => r.Block.ScanText.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal));
            Exit();
            if (!string.IsNullOrWhiteSpace(dump)) openSearch(dump);
            return true;
        }
        ImGui.SetCursorScreenPos(new Vector2(btnX + outlineW + gap + searchW + gap, btnY));
        if (ImGui.Button("Exit (Esc)##ff-exit", new Vector2(exitW, btnH))) { Exit(); return true; }

        var mouse = ImGui.GetMousePos();
        return mouse.X >= pillPos.X && mouse.X <= pillPos.X + totalW && mouse.Y >= pillPos.Y && mouse.Y <= pillPos.Y + totalH;
    }

    private bool ShouldIgnoreHotkeyForTextInput(FreezeHotkey hotkey) =>
        hotkey is not (FreezeHotkey.Pause or FreezeHotkey.ShiftMiddleClick) && (lastImGuiWantTextInput || (hotkey != FreezeHotkey.F9 && NativeInput.IsGameTextInputActive()));

    private static int PrimaryOsVk(FreezeHotkey key) => key switch { FreezeHotkey.CtrlShiftF or FreezeHotkey.AltF => NativeInput.VkF, FreezeHotkey.CtrlSpace => NativeInput.VkSpace, FreezeHotkey.Pause => NativeInput.VkPause, FreezeHotkey.F9 => NativeInput.VkF9, FreezeHotkey.ShiftMiddleClick => NativeInput.VkMButton, _ => 0 };
    private static VirtualKey PrimaryVirtualKey(FreezeHotkey key) => key switch { FreezeHotkey.CtrlShiftF or FreezeHotkey.AltF => VirtualKey.F, FreezeHotkey.CtrlSpace => VirtualKey.SPACE, FreezeHotkey.Pause => VirtualKey.PAUSE, FreezeHotkey.F9 => VirtualKey.F9, FreezeHotkey.ShiftMiddleClick => VirtualKey.MBUTTON, _ => VirtualKey.NO_KEY };

    private static bool ModifiersMatch(FreezeHotkey key)
    {
        bool ctrl = NativeInput.IsOsKeyDown(NativeInput.VkControl), shift = NativeInput.IsOsKeyDown(NativeInput.VkShift), alt = NativeInput.IsOsKeyDown(NativeInput.VkMenu);
        return key switch { FreezeHotkey.CtrlShiftF => ctrl && shift && !alt, FreezeHotkey.AltF => alt && !ctrl && !shift, FreezeHotkey.CtrlSpace => ctrl && !shift && !alt, FreezeHotkey.Pause => true, FreezeHotkey.F9 => !ctrl && !shift && !alt, FreezeHotkey.ShiftMiddleClick => shift && !ctrl && !alt, _ => false };
    }

    private void FlushDeferredTextures() { foreach (var tex in deferredTextureDisposals) try { tex.Dispose(); } catch { } deferredTextureDisposals.Clear(); }

    private void ReleaseTexture(bool immediate = false)
    {
        if (frameTexture is not null) { if (immediate) frameTexture.Dispose(); else deferredTextureDisposals.Add(frameTexture); frameTexture = null; }
        if (frameTextureTask is { IsCompletedSuccessfully: true }) { if (immediate) frameTextureTask.Result.Dispose(); else deferredTextureDisposals.Add(frameTextureTask.Result); }
        else if (frameTextureTask is not null) _ = frameTextureTask.ContinueWith(static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else if (t.IsFaulted) _ = t.Exception; }, TaskScheduler.Default);
        frameTextureTask = null;
    }

    public void Dispose() { DalamudServices.Framework.Update -= OnFrameworkUpdate; capturing = active = IsOpen = false; ReleaseTexture(immediate: true); FlushDeferredTextures(); }
}
