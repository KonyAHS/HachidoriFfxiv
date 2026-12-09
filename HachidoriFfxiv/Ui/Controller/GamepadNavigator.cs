using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Utility;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv.Ui;

/// <summary>Controller reading mode: takes gamepad input from FFXIV to move a word/character cursor across dialogue, backlog, and nested popups.</summary>
public sealed class GamepadNavigator : IDisposable
{
    private const double RepeatDelay = 0.40, RepeatRate = 0.15;
    private static readonly GamepadButtons[] AllButtons = Enum.GetValues<GamepadButtons>().Where(static b => b != GamepadButtons.None).ToArray();

    private readonly Configuration config;
    private readonly PopupManager popups;
    private readonly NativeTextHover nativeHover;
    private readonly HachidoriService service;
    private readonly TextCapture capture;
    private readonly DialogueBacklog backlog;
    private readonly MiningHighlightService? highlights;
    private readonly Action? toggleBlur;

    private readonly ControllerTriggerState triggerState = new(), quickReplayTriggerState = new(), blurToggleTriggerState = new();
    private readonly ControllerScanState scanState = new();
    private readonly TouchpadReader touchpad = new();
    private readonly Dictionary<string, DateTime> repeats = new();
    private readonly List<HintsObstacle> hintObstacles = new(16);
    private readonly List<ControllerHintItem> hintItems = new(16);
    private readonly List<float> hintItemWidths = new(16);
    private readonly List<(RichBlock? Block, int Index)> cursor = new() { (null, -1) };
    private readonly List<RichBlock> stopBlocks = new();
    private readonly List<string> stopAddons = new();
    private readonly List<bool> stopBodies = new();
    private readonly List<IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)>> stopCells = new();
    private readonly List<AutoFocusStopCandidate> autoFocusCandidates = new(64);

    private GamepadButtons previous;
    private bool toggleKeyWasDown, replayKeyWasDown, blurToggleKeyWasDown, markKnownKeyWasDown, ignoreWordKeyWasDown, seenText, pendingAutoBacklogCheck, pendingAutoFocusOnEnter, unfocus, wordMode;
    private DateTime? noTextSince;
    private DateTime lastScroll = DateTime.MinValue, lastPointerMoved = DateTime.MinValue, autoFocusDeadlineUtc = DateTime.MinValue;
    private Vector2 lastPointer = new(-10000), virtualPointer = new(-10000);
    private long trackedLiveLineId;
    private int trackedLiveCharIndex, level;
    private ControllerHintsPosition? lastAutoHintsSlot;
    private float lastBottomHintsReserve;

    public GamepadNavigator(Configuration config, PopupManager popups, NativeTextHover nativeHover, HachidoriService service, TextCapture capture, DialogueBacklog backlog, Action? toggleBlur = null, MiningHighlightService? highlights = null)
    {
        (this.config, this.popups, this.nativeHover, this.service, this.capture, this.backlog, this.toggleBlur, this.highlights) = (config, popups, nativeHover, service, capture, backlog, toggleBlur, highlights);
        wordMode = config.ControllerStartInWordMode;
    }

    public bool Active { get; private set; }
    public bool SuppressToggleKey { get; set; }
    public bool BlockingRefused { get; private set; }
    public string? Notice { get; private set; }
    public void NotifyToggleKeyBound() => toggleKeyWasDown = true;
    public void NotifyReplayKeyBound() => replayKeyWasDown = true;
    public void NotifyBlurToggleKeyBound() => blurToggleKeyWasDown = true;
    public void NotifyMarkKnownKeyBound() => markKnownKeyWasDown = true;
    public void NotifyIgnoreWordKeyBound() => ignoreWordKeyWasDown = true;
    public void Toggle() { if (Active) Exit(); else Enter(); }

    public void ReplayCurrentOrLatestLine() =>
        backlog.ReplayVoice(ControllerBacklogState.ResolveReplayTargetLineId(backlog.Open, backlog.SelectedLine?.Id, Active ? trackedLiveLineId : 0, backlog.LatestDialogueLineId));

    public void ToggleBacklog()
    {
        if (Active)
        {
            if (backlog.Open) CloseBacklogToLive();
            else if (backlog.OpenAtOffset(IsLiveDialogueVisible() && backlog.LineCount >= 2 ? 1 : 0)) ResetForBacklogSwitch();
            return;
        }
        if (config.ControllerEnabled) { Enter(openBacklog: true); return; }
        if (backlog.Open) backlog.Close(); else backlog.OpenAtOffset(0, standalone: true);
    }

    public void Enter(bool openBacklog = false)
    {
        if (!config.ControllerEnabled || Active) return;
        Active = unfocus = true;
        level = trackedLiveCharIndex = 0; trackedLiveLineId = 0;
        cursor.Clear(); cursor.Add((null, -1));
        (noTextSince, seenText, lastAutoHintsSlot, lastBottomHintsReserve, Notice) = (null, false, null, 0f, null);
        pendingAutoBacklogCheck = !openBacklog && config.ControllerAutoOpenBacklog;
        pendingAutoFocusOnEnter = config.ControllerAutoFocusMiningTarget && highlights is { Active: true };
        autoFocusDeadlineUtc = DateTime.UtcNow.AddMilliseconds(700);
        scanState.Reset();
        nativeHover.ControllerScan = popups.ControllerActive = true;
        if (!config.ControllerAutoScan) popups.CloseAll();
        (lastPointer, virtualPointer, lastPointerMoved) = (ImGui.IsMousePosValid() ? ImGui.GetMousePos() : new Vector2(-10000), new Vector2(-10000), DateTime.MinValue);
        if (config.ControllerUseTouchpad) touchpad.Start();
        wordMode = config.ControllerStartInWordMode;
        if (openBacklog) backlog.OpenAtOffset(IsLiveDialogueVisible() && backlog.LineCount >= 2 ? 1 : 0);
        if (backlog.Open && backlog.SelectedLine is { } sel) highlights?.Prewarm(sel.Text);
        SyncButtonReleaseGuards(ReadButtons());
    }

    public void Exit()
    {
        if (!Active) return;
        Active = pendingAutoBacklogCheck = pendingAutoFocusOnEnter = false;
        backlog.Close();
        (trackedLiveLineId, trackedLiveCharIndex, lastAutoHintsSlot, lastBottomHintsReserve) = (0, 0, null, 0f);
        touchpad.Stop();
        DalamudServices.Gamepad.EnableGamepadNav = false;
        nativeHover.ControllerScan = popups.ControllerActive = false;
        popups.SetWebControllerCursor(null);
        popups.CloseAll();
        scanState.Reset();
        repeats.Clear();
        SyncButtonReleaseGuards(ReadButtons());
    }

    private void SyncButtonReleaseGuards(GamepadButtons cur)
    {
        previous = cur;
        triggerState.RequireReleaseIfDown(HasBound(cur, config.ControllerHoldButton));
        quickReplayTriggerState.RequireReleaseIfDown(HasBound(cur, config.ControllerQuickReplayButton));
        blurToggleTriggerState.RequireReleaseIfDown(HasBound(cur, config.ControllerBlurToggleButton));
    }

    private static GamepadButtons ReadButtons()
    {
        var mask = GamepadButtons.None;
        for (var i = 0; i < AllButtons.Length; i++)
        {
            var b = AllButtons[i];
            if (DalamudServices.Gamepad.Raw(b) > 0) mask |= b;
        }
        return mask;
    }

    private static GamepadButtons ReadButtons(GamepadButtons filter)
    {
        if (filter == GamepadButtons.None) return GamepadButtons.None;
        var mask = GamepadButtons.None;
        for (var i = 0; i < AllButtons.Length; i++)
        {
            var b = AllButtons[i];
            if ((filter & b) != 0 && DalamudServices.Gamepad.Raw(b) > 0) mask |= b;
        }
        return mask;
    }

    public void Draw()
    {
        if (PollKeybind(config.ReplayVoiceKey, config.ReplayVoiceKeyCtrl, config.ReplayVoiceKeyShift, config.ReplayVoiceKeyAlt, ref replayKeyWasDown)) ReplayCurrentOrLatestLine();
        if (PollKeybind(config.ToggleBlurKey, config.ToggleBlurKeyCtrl, config.ToggleBlurKeyShift, config.ToggleBlurKeyAlt, ref blurToggleKeyWasDown)) toggleBlur?.Invoke();
        var popupDepth = popups.VisibleCount - 1;
        if (PollKeybind(config.MarkKnownKey, config.MarkKnownKeyCtrl, config.MarkKnownKeyShift, config.MarkKnownKeyAlt, ref markKnownKeyWasDown, allowed: popupDepth >= 0)) popups.MarkKnownSelected(popupDepth);
        if (PollKeybind(config.IgnoreWordKey, config.IgnoreWordKeyCtrl, config.IgnoreWordKeyShift, config.IgnoreWordKeyAlt, ref ignoreWordKeyWasDown, allowed: popupDepth >= 0)) popups.IgnoreSelected(popupDepth);

        void DrawBacklogIdle() { if (backlog.Open) backlog.Draw(controllerActive: false); else backlog.DrawReplayNoticeOverlay(); }

        if (!Active && !config.ControllerEnabled && config.ControllerQuickReplayButton == GamepadButtons.None && config.ControllerBlurToggleButton == GamepadButtons.None)
            { previous = GamepadButtons.None; DrawBacklogIdle(); return; }

        var now = DateTime.UtcNow;
        var raw = Active
            ? ReadButtons()
            : ReadButtons((config.ControllerEnabled ? config.ControllerHoldButton : GamepadButtons.None)
                | config.ControllerQuickReplayButton | config.ControllerBlurToggleButton);
        var pressed = raw & ~previous;
        previous = raw;

        if (!config.ControllerEnabled) { Exit(); PollOutsideBinds(raw, now); DrawBacklogIdle(); return; }

        var trigger = config.ControllerHoldButton;
        var triggerDown = HasBound(raw, trigger);
        if (PollKeybind(config.ControllerToggleKey, config.ControllerToggleKeyCtrl, config.ControllerToggleKeyShift, config.ControllerToggleKeyAlt, ref toggleKeyWasDown)) { Toggle(); return; }
        var triggerFired = triggerState.Update(triggerDown, config.ControllerTriggerMode, config.ControllerHoldSeconds, now);

        if (!Active) { if (triggerFired) { Enter(); return; } PollOutsideBinds(raw, now); DrawBacklogIdle(); return; }

        quickReplayTriggerState.RequireReleaseIfDown(HasBound(raw, config.ControllerQuickReplayButton));
        blurToggleTriggerState.RequireReleaseIfDown(HasBound(raw, config.ControllerBlurToggleButton));
        if (triggerState.WaitingForRelease && triggerDown) pressed &= ~trigger;
        if (unfocus) { ImGui.SetWindowFocus((string?)null); unfocus = false; }

        DalamudServices.Gamepad.EnableGamepadNav = true;
        BlockingRefused = !DalamudServices.Gamepad.EnableGamepadNav;
        if (config.ControllerHideScreenTint) ControllerScreenTint.ClearBackgroundTint();
        nativeHover.ControllerScan = popups.ControllerActive = true;
        if (config.ControllerUseTouchpad != touchpad.Active) { if (config.ControllerUseTouchpad) touchpad.Start(); else touchpad.Stop(); }

        if (triggerFired || Has(pressed, GamepadButtons.Select) || Has(pressed, GamepadButtons.Start)) { Exit(); return; }

        if (pendingAutoBacklogCheck && !backlog.Open && nativeHover.HasControllerScanSnapshot)
        {
            pendingAutoBacklogCheck = false;
            var targets = nativeHover.Targets();
            if (ControllerBacklogState.ShouldAutoOpenOnEnter(config.ControllerAutoOpenBacklog, IsInCutscene(),
                    targets.Any(static t => IsDialogueAddon(t.Addon)),
                    targets.Any(static t => !string.IsNullOrEmpty(t.Addon) && !GameUiHeuristics.IsHudAddon(t.Addon) && !IsDialogueAddon(t.Addon)),
                    backlog.LineCount) && backlog.OpenAtOffset(0, autoOpened: true))
                ResetForBacklogSwitch();
        }

        if (!backlog.Open && ControllerBacklogState.ShouldPinOnLiveAdvance(config.ControllerPinOnAdvance, trackedLiveLineId, backlog.LatestDialogueLineId, IsLiveDialogueVisible()))
        {
            var (pinId, pinIdx) = (trackedLiveLineId, trackedLiveCharIndex);
            trackedLiveLineId = 0;
            if (backlog.OpenPinned(pinId)) { level = 0; cursor.Clear(); cursor.Add((backlog.SelectedLine?.Block, pinIdx)); }
        }

        if (HasBound(pressed, config.ControllerHistoryButton))
        {
            pendingAutoBacklogCheck = pendingAutoFocusOnEnter = false;
            if (backlog.Open) CloseBacklogToLive();
            else if (backlog.OpenAtOffset(IsLiveDialogueVisible() && backlog.LineCount >= 2 ? 1 : 0)) ResetForBacklogSwitch();
            else Notice = "No dialogue history yet";
        }
        if (HasBound(pressed, config.ControllerReplayVoiceButton)) ReplayCurrentOrLatestLine();

        if (backlog.Open) backlog.Draw(controllerActive: true, hintsBottomReserve: config.ControllerShowHints ? lastBottomHintsReserve : 0f);
        else backlog.DrawReplayNoticeOverlay();

        var prevLevel = level;
        level = Math.Min(level, popups.VisibleCount);
        while (cursor.Count <= level) cursor.Add((null, -1));
        if (level < prevLevel) scanState.RestoreParent(cursor[level].Block, cursor[level].Index, popups.VisibleCount > level);
        if (!config.ControllerAutoScan) scanState.SyncVisibility(popups.VisibleCount > level);

        var stops = Stops(level, out var contexts);
        if (stops.Count == 0)
        {
            if (level > 0) { PopLevel(false); return; }
            if (!config.ControllerAutoScan && scanState.Active) { scanState.Reset(); popups.CloseAll(); }
            if (HasBound(pressed, config.ControllerBackExitButton)) { Exit(); return; }
            if (backlog.Open) { seenText = true; noTextSince = null; DrawHints(); return; }
            noTextSince ??= now; Notice = "Waiting for text..."; popups.SetWebControllerCursor(null);
            if (seenText && config.ControllerExitWhenDialogueCloses && (now - noTextSince.Value).TotalSeconds > 1.5) Exit();
            DrawHints();
            return;
        }

        seenText = true; noTextSince = null; Notice = null;
        var current = FindCurrent(stops);
        if (level == 0 && backlog.Open && backlog.State.ConsumePendingSnap(stops) is { } snapped) current = snapped;
        if (pendingAutoFocusOnEnter && level == 0 && (backlog.Open || nativeHover.HasControllerScanSnapshot))
        {
            if (TryResolveAutoFocus(stops, now) is { } autoIdx) current = autoIdx;
        }

        var moved = false;
        if (Repeat("left", Has(raw, GamepadButtons.DpadLeft), now)) { current = CursorMoves.Horizontal(stops, current, -1); moved = true; }
        if (Repeat("right", Has(raw, GamepadButtons.DpadRight), now)) { current = CursorMoves.Horizontal(stops, current, 1); moved = true; }
        if (Repeat("up", Has(raw, GamepadButtons.DpadUp), now))
        {
            var nextUp = CursorMoves.Vertical(stops, current, -1);
            if (nextUp != current) { current = nextUp; moved = true; }
            else if (level == 0 && backlog.Open && backlog.StepLine(-1, stops[current].Center.X)) { pendingAutoFocusOnEnter = false; OnBacklogLineChanged(); DrawHints(); return; }
            else if (level == 0 && !backlog.Open && IsDialogueAddon(StopAddon(stops[current])) && backlog.LineCount >= 2
                     && backlog.OpenAtOffset(1, snap: BacklogSnapEdge.BottomNearestX, snapX: stops[current].Center.X))
                { pendingAutoFocusOnEnter = false; ResetForBacklogSwitch(); DrawHints(); return; }
        }
        if (Repeat("down", Has(raw, GamepadButtons.DpadDown), now))
        {
            var nextDown = CursorMoves.Vertical(stops, current, 1);
            if (nextDown != current) { current = nextDown; moved = true; }
            else if (level == 0 && backlog.Open && backlog.StepLine(1, stops[current].Center.X)) { pendingAutoFocusOnEnter = false; OnBacklogLineChanged(); DrawHints(); return; }
        }

        if (!moved) { if (!UpdateVirtualPointer(now, ref stops, ref contexts, ref current, ref moved)) return; }
        else if (virtualPointer.X > -5000) virtualPointer = stops[Math.Clamp(current, 0, stops.Count - 1)].Center;
        if (moved) pendingAutoFocusOnEnter = false;

        var stop = stops[Math.Clamp(current, 0, stops.Count - 1)];
        var block = StopBlock(stop);
        if (!config.ControllerAutoScan && scanState.OnStopChanged(block, stop.Index)) popups.CloseFrom(level);

        if (level == 0 && !backlog.Open)
        {
            if (IsDialogueAddon(StopAddon(stop)) && backlog.LatestDialogueLineId is { } liveId) (trackedLiveLineId, trackedLiveCharIndex) = (liveId, stop.Index);
            else trackedLiveLineId = 0;
        }

        if (!config.ControllerAutoScan && HasBound(pressed, config.ControllerScanButton))
        {
            var act = scanState.HandleScanButton(block, stop.Index, popups.VisibleCount > level, ScanButtonSharedWithPopupAction());
            if (act is ControllerScanPress.Open or ControllerScanPress.Close) { if (act == ControllerScanPress.Close) popups.CloseFrom(level); pressed &= ~config.ControllerScanButton; }
        }

        if (HasBound(pressed, config.ControllerWordModeButton))
        {
            pendingAutoFocusOnEnter = false;
            wordMode = !wordMode;
            stops = Stops(level, out contexts);
            if (stops.Count == 0) { if (level > 0) popups.Sustain(level - 1); DrawHints(); return; }
            current = FindCurrent(stops);
            stop = stops[Math.Clamp(current, 0, stops.Count - 1)];
            block = StopBlock(stop);
            if (!config.ControllerAutoScan) scanState.AlignAfterModeToggle(block, stop.Index);
        }

        cursor[level] = (block, stop.Index);

        if (HasBound(pressed, config.ControllerDiveButton) && popups.VisibleCount > level && popups.HasScanTargets(level))
        {
            pendingAutoFocusOnEnter = false;
            level++;
            while (cursor.Count <= level) cursor.Add((null, -1));
            cursor[level] = (null, -1); scanState.Reset(); popups.Sustain(level - 1); DrawHints(); return;
        }

        if (HasBound(pressed, config.ControllerBackExitButton))
        {
            if (!config.ControllerAutoScan && popups.VisibleCount > level) { scanState.Reset(); popups.CloseFrom(level); }
            else if (level > 0) { PopLevel(true); DrawHints(); return; }
            else if (backlog.Open && !backlog.State.AutoOpened && HasLiveNonHudTarget()) { CloseBacklogToLive(); DrawHints(); return; }
            else { Exit(); return; }
        }
        else if (HasBound(pressed, config.ControllerWindowButton))
        {
            if (level > 0) { PopLevel(true); DrawHints(); return; }
            if (backlog.Open) { if (nativeHover.Targets().Count > 0) { CloseBacklogToLive(); DrawHints(); return; } }
            else if (NextAddonStop(stops, current) is var nextWin && nextWin != current)
            {
                pendingAutoFocusOnEnter = false;
                current = nextWin; stop = stops[current]; block = StopBlock(stop);
                cursor[level] = (block, stop.Index); virtualPointer = stop.Center;
                if (!config.ControllerAutoScan && scanState.OnStopChanged(block, stop.Index)) popups.CloseFrom(level);
            }
        }

        var (deepest, right) = (popups.VisibleCount - 1, Normalize(DalamudServices.Gamepad.RightStick));
        if (deepest >= 0)
        {
            if (HasBound(pressed, config.ControllerMineButton)) popups.MineSelected(deepest);
            if (HasBound(pressed, config.ControllerAudioButton)) popups.PlaySelected(deepest);
            if (HasBound(pressed, config.ControllerKnownButton)) popups.MarkKnownSelected(deepest);
            if (HasBound(pressed, config.ControllerIgnoreButton)) popups.IgnoreSelected(deepest);
            if (HasBound(pressed, config.ControllerNextEntryButton)) popups.SelectEntry(deepest, 1);
            if (HasBound(pressed, config.ControllerPrevEntryButton)) popups.SelectEntry(deepest, -1);
            if (Math.Abs(right.Y) > 0.45f && (now - lastScroll).TotalSeconds > RepeatRate) { popups.Scroll(deepest, -Math.Sign(right.Y) * 110 * ImGuiHelpers.GlobalScale); lastScroll = now; }
        }
        else if (backlog.Open && Math.Abs(right.Y) > 0.45f && (now - lastScroll).TotalSeconds > RepeatRate)
            { backlog.ScrollList(-Math.Sign(right.Y) * 90 * ImGuiHelpers.GlobalScale); lastScroll = now; }

        if (level > 0) popups.Sustain(level - 1);
        if (block is not null && (config.ControllerAutoScan || scanState.Active))
            { popups.Report(new TextHit(block, stop.Index, stop.Min, stop.Max), level, contexts[stop.Target], forced: true, bypassTokenize: !wordMode); popups.Sustain(level); }

        if (level > 0 && popups.LayerRect(level - 1) is { } rect)
        {
            var margin = ImGui.GetFontSize();
            if (stop.Max.Y > rect.Max.Y - margin) popups.Scroll(level - 1, stop.Max.Y - (rect.Max.Y - margin));
            else if (stop.Min.Y < rect.Min.Y + margin) popups.Scroll(level - 1, stop.Min.Y - (rect.Min.Y + margin));
        }

        DrawCursor(stop);
        if ((now - lastPointerMoved).TotalSeconds < 2.0 && virtualPointer.X > -5000) DrawPointer(virtualPointer);
        DrawHints();
    }

    private bool UpdateVirtualPointer(DateTime now, ref List<CursorStop> stops, ref List<Func<RichBlock, int, ScanContext>?> contexts, ref int current, ref bool moved)
    {
        var (vp, stick, padDelta) = (ImGui.GetMainViewport(), Normalize(DalamudServices.Gamepad.LeftStick), config.ControllerUseTouchpad ? touchpad.ConsumeDelta() : Vector2.Zero);
        var stickMag = stick.Length();
        Vector2? nextPtr = null;
        var checkPopup = false;

        var basePtr = virtualPointer.X < vp.Pos.X - 100 ? stops[Math.Clamp(current, 0, stops.Count - 1)].Center : virtualPointer;
        Vector2 Clamp(Vector2 p) => new(Math.Clamp(p.X, vp.Pos.X, vp.Pos.X + vp.Size.X), Math.Clamp(p.Y, vp.Pos.Y, vp.Pos.Y + vp.Size.Y));

        if (stickMag > 0.18f)
        {
            var norm = (stickMag - 0.18f) / 0.82f;
            var delta = (stick / stickMag) * (Math.Clamp(config.ControllerCursorSpeed, 200f, 2500f) * norm * norm * Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f));
            nextPtr = Clamp(basePtr + new Vector2(delta.X, -delta.Y));
        }
        else if (padDelta.LengthSquared() > 0.25f) nextPtr = Clamp(basePtr + padDelta * (vp.Size.X / 1200f));
        else if (ImGui.IsMousePosValid() && ImGui.GetMousePos() is var mouse && Vector2.DistanceSquared(mouse, lastPointer) > 2f) { (lastPointer, nextPtr, checkPopup) = (mouse, mouse, true); }

        if (nextPtr is not { } ptr) return true;
        (virtualPointer, lastPointerMoved) = (ptr, now);
        if (checkPopup && level == 0 && popups.ContainsMouse(ptr)) return true;
        if (level == 0 && backlog.Open && backlog.TrySelectLineAt(ptr))
        {
            stops = Stops(0, out contexts);
            if (stops.Count == 0) return false;
            (current, moved) = (FindStopAtPointer(stops, ptr) ?? 0, true);
        }
        else if (FindStopAtPointer(stops, ptr) is { } hit) (current, moved) = (hit, true);
        return true;
    }

    private void PopLevel(bool closeFromLevel)
    {
        if (closeFromLevel) popups.CloseFrom(level);
        level--;
        scanState.RestoreParent(cursor[level].Block, cursor[level].Index, popups.VisibleCount > level);
        popups.Sustain(level);
    }

    // ------------------------------------------------------------------ stops & helpers

    private RichBlock? StopBlock(CursorStop stop) => stop.Target < stopBlocks.Count ? stopBlocks[stop.Target] : null;
    private string StopAddon(CursorStop stop) => stop.Target < stopAddons.Count ? stopAddons[stop.Target] : string.Empty;
    private bool IsLiveDialogueVisible() => capture.TalkVisible || capture.BattleTalkVisible || nativeHover.SubtitleVisible;
    private bool IsCutsceneOrDialogueActive() => IsLiveDialogueVisible() || IsInCutscene();
    private static bool IsDialogueAddon(string addon) => addon is "Talk" or "TalkSubtitle" or "_BattleTalk";
    private bool HasLiveNonHudTarget() => IsLiveDialogueVisible() || nativeHover.Targets().Any(static t => !string.IsNullOrEmpty(t.Addon) && !GameUiHeuristics.IsHudAddon(t.Addon));

    private int? TryResolveAutoFocus(List<CursorStop> stops, DateTime now)
    {
        if (highlights is not { Active: true } || stops.Count == 0) { pendingAutoFocusOnEnter = false; return null; }

        autoFocusCandidates.Clear();
        var anyEligiblePending = false;
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            var addon = StopAddon(s);
            var isBody = s.Target < stopBodies.Count && stopBodies[s.Target];
            autoFocusCandidates.Add(new AutoFocusStopCandidate(i, addon, isBody, s.Target, s.Index, s.EffectiveEnd));
            if (!anyEligiblePending && GameUiHeuristics.TextFocusPriority(addon) >= 0 && s.Target < stopBlocks.Count)
                anyEligiblePending = highlights.IsPending(stopBlocks[s.Target].ScanText);
        }

        var chosen = HighlightAnalysis.FindAutoFocusStop(autoFocusCandidates, targetIdx =>
            targetIdx >= 0 && targetIdx < stopBlocks.Count ? highlights.GetHighlights(stopBlocks[targetIdx].ScanText) : []);
        if (chosen is { } idx)
        {
            pendingAutoFocusOnEnter = false;
            return idx;
        }

        // Re-check pending after GetHighlights may have queued an uncached eligible text block.
        if (!anyEligiblePending && now < autoFocusDeadlineUtc)
        {
            for (var i = 0; i < stopBlocks.Count; i++)
                if (i < stopAddons.Count && GameUiHeuristics.TextFocusPriority(stopAddons[i]) >= 0 && highlights.IsPending(stopBlocks[i].ScanText))
                    { anyEligiblePending = true; break; }
        }
        if (!anyEligiblePending || now >= autoFocusDeadlineUtc) pendingAutoFocusOnEnter = false;
        return null;
    }

    private static bool IsInCutscene()
    {
        try { var c = DalamudServices.Condition; return c is not null && (c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78] || c[ConditionFlag.OccupiedInQuestEvent]); }
        catch { return false; }
    }

    private void PollOutsideBinds(GamepadButtons raw, DateTime now)
    {
        var active = IsCutsceneOrDialogueActive();
        if (quickReplayTriggerState.Update(ControllerBacklogState.ShouldFireGamepadQuickReplay(config.ControllerQuickReplayButton != GamepadButtons.None, config.ControllerQuickReplayCutsceneOnly, active, backlog.Open) && HasBound(raw, config.ControllerQuickReplayButton), config.ControllerQuickReplayTriggerMode, config.ControllerHoldSeconds, now))
            ReplayCurrentOrLatestLine();
        if (blurToggleTriggerState.Update(ControllerBacklogState.ShouldFireGamepadBlurToggle(config.ControllerBlurToggleButton != GamepadButtons.None, config.ControllerBlurToggleCutsceneOnly, active) && HasBound(raw, config.ControllerBlurToggleButton), config.ControllerBlurToggleTriggerMode, config.ControllerHoldSeconds, now))
            toggleBlur?.Invoke();
    }

    private void ResetForBacklogSwitch() { level = 0; cursor.Clear(); cursor.Add((null, -1)); trackedLiveLineId = 0; scanState.Reset(); popups.CloseAll(); }
    private void OnBacklogLineChanged() { level = 0; cursor.Clear(); cursor.Add((null, -1)); if (!config.ControllerAutoScan) { scanState.Reset(); popups.CloseAll(); } }
    private void CloseBacklogToLive() { backlog.Close(); ResetForBacklogSwitch(); }

    private int NextAddonStop(List<CursorStop> stops, int current)
    {
        if (stops.Count == 0) return current;
        var curAddon = StopAddon(stops[Math.Clamp(current, 0, stops.Count - 1)]);
        var (order, seen) = (new List<(string Addon, int FirstIndex)>(), new HashSet<string>(StringComparer.Ordinal));
        for (var i = 0; i < stops.Count; i++) if (seen.Add(StopAddon(stops[i]))) order.Add((StopAddon(stops[i]), i));
        if (order.Count <= 1) return current;
        var next = order[(order.FindIndex(o => o.Addon == curAddon) + 1) % order.Count];
        return FirstStopIn(stops, next.Addon) ?? next.FirstIndex;
    }

    private List<CursorStop> Stops(int atLevel, out List<Func<RichBlock, int, ScanContext>?> contexts)
    {
        stopBlocks.Clear(); stopAddons.Clear(); stopBodies.Clear(); stopCells.Clear();
        contexts = new();
        var blocks = new List<(string Addon, RichBlock Block, IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)> Cells, Func<RichBlock, int, ScanContext>? Context, bool Body)>();
        if (atLevel == 0)
        {
            if (backlog.Open) { if (backlog.SelectedTarget() is { } sel) blocks.Add(("Backlog", sel.Line.Block, sel.ClippedCells, (_, idx) => backlog.ContextFor(sel.Line, idx), true)); }
            else foreach (var t in nativeHover.Targets().OrderBy(static t => t.Cells.Min(static c => c.Min.Y)).ThenBy(static t => t.Cells.Min(static c => c.Min.X))) blocks.Add((t.Addon, t.Block, t.Cells, t.Context, t.Body));
        }
        else foreach (var (b, cells) in popups.ScanTargets(atLevel - 1)) if (cells.Count > 0) blocks.Add((string.Empty, b, cells, null, false));

        var stops = new List<CursorStop>();
        foreach (var (addon, block, cells, context, body) in blocks)
        {
            var orderedCells = cells.OrderBy(static c => c.Index).ToList();
            var target = stopBlocks.Count;
            stopBlocks.Add(block); stopAddons.Add(addon); stopBodies.Add(body); stopCells.Add(orderedCells); contexts.Add(context);
            var text = block.ScanText;
            var spans = wordMode && config.TokenizedHover && service.SegmentAsync(text) is { IsCompletedSuccessfully: true } seg ? seg.Result : null;
            var starts = spans?.Select(static s => s.Start).ToHashSet();

            foreach (var (index, min, max) in orderedCells)
            {
                if (index >= text.Length || char.IsLowSurrogate(text[index])) continue;
                if (starts is not null ? !starts.Contains(index) : config.ScanOnlyJapanese && !Japanese.IsJapanese(Japanese.CodePointAt(text, index))) continue;
                var charEnd = index + (char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 2 : 1);
                var endIndex = spans is not null && WordSpan.At(spans, index) is { } span ? span.End : charEnd;
                var (stopMin, stopMax) = endIndex > charEnd && CursorMoves.SpanLineRects(orderedCells, index, endIndex) is { Count: > 0 } rects ? rects[0] : (min, max);
                stops.Add(new CursorStop(target, index, stopMin, stopMax, endIndex));
            }
        }
        return stops;
    }

    private int FindCurrent(List<CursorStop> stops)
    {
        var (block, index) = cursor[level];
        if (block is not null)
        {
            var best = -1;
            for (var i = 0; i < stops.Count; i++) if (stopBlocks[stops[i].Target] == block && (stops[i].Index <= index || best < 0)) best = i;
            if (best >= 0) return best;
        }
        if (level == 0)
        {
            var focused = nativeHover.FocusedAddonName;
            if (!string.IsNullOrEmpty(focused) && !GameUiHeuristics.IsHudAddon(focused) && FirstStopIn(stops, focused) is { } inFocused) return inFocused;
            for (var i = 0; i < stops.Count; i++) if (StopAddon(stops[i]) is { Length: > 0 } a && !GameUiHeuristics.IsHudAddon(a)) return FirstStopIn(stops, a) ?? i;
        }
        return 0;
    }

    private int? FirstStopIn(List<CursorStop> stops, string addon)
    {
        int? first = null;
        for (var i = 0; i < stops.Count; i++)
        {
            if (StopAddon(stops[i]) != addon) continue;
            if (stops[i].Target < stopBodies.Count && stopBodies[stops[i].Target]) return i;
            first ??= i;
        }
        return first;
    }

    private static int? FindStopAtPointer(List<CursorStop> stops, Vector2 pointer)
    {
        for (var i = 0; i < stops.Count; i++)
            if (pointer.X >= stops[i].Min.X && pointer.X <= stops[i].Max.X && pointer.Y >= stops[i].Min.Y && pointer.Y <= stops[i].Max.Y) return i;
        int bestLine = -1, nearest = -1;
        float bestDx = 240f, nearestDistSq = 40f * 40f;
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            var padY = MathF.Max(6f, s.Height * 0.4f);
            if (pointer.Y >= s.Min.Y - padY && pointer.Y <= s.Max.Y + padY)
            {
                var dx = pointer.X >= s.Min.X ? pointer.X - s.Min.X : (s.Min.X - pointer.X) + 64f;
                if (dx < bestDx) { bestDx = dx; bestLine = i; }
            }
            var (cx, cy) = (Math.Clamp(pointer.X, s.Min.X, s.Max.X), Math.Clamp(pointer.Y, s.Min.Y, s.Max.Y));
            var dSq = (pointer.X - cx) * (pointer.X - cx) + (pointer.Y - cy) * (pointer.Y - cy);
            if (dSq < nearestDistSq) { nearestDistSq = dSq; nearest = i; }
        }
        return bestLine >= 0 ? bestLine : nearest >= 0 ? nearest : null;
    }

    // ------------------------------------------------------------------ input

    private static bool Has(GamepadButtons mask, GamepadButtons b) => (mask & b) == b;
    private static bool HasBound(GamepadButtons mask, GamepadButtons b) => b != GamepadButtons.None && (mask & b) == b;
    internal static bool IsOsKeyDown(int vk) => NativeInput.IsOsKeyDown(vk);

    private bool ScanButtonSharedWithPopupAction() =>
        config.ControllerScanButton != GamepadButtons.None && config.ControllerScanButton is var scan
        && (scan == config.ControllerMineButton || scan == config.ControllerAudioButton || scan == config.ControllerPrevEntryButton
            || scan == config.ControllerNextEntryButton || scan == config.ControllerDiveButton || scan == config.ControllerWordModeButton
            || scan == config.ControllerWindowButton || scan == config.ControllerHistoryButton || scan == config.ControllerReplayVoiceButton
            || scan == config.ControllerKnownButton || scan == config.ControllerIgnoreButton
            || scan == config.ControllerBackExitButton);

    internal static string ButtonLabel(GamepadButtons button, bool ps) => button switch
    {
        GamepadButtons.None => "None",
        GamepadButtons.South => ps ? "X" : "A", GamepadButtons.East => ps ? "Circle" : "B",
        GamepadButtons.West => ps ? "Square" : "X", GamepadButtons.North => ps ? "Triangle" : "Y",
        GamepadButtons.L1 => ps ? "L1" : "LB", GamepadButtons.R1 => ps ? "R1" : "RB",
        GamepadButtons.L2 => ps ? "L2" : "LT", GamepadButtons.R2 => ps ? "R2" : "RT",
        GamepadButtons.L3 => ps ? "L3" : "LS", GamepadButtons.R3 => ps ? "R3" : "RS",
        GamepadButtons.Select => ps ? "Select" : "Back", GamepadButtons.Start => ps ? "Options" : "Start",
        GamepadButtons.DpadDown => "D-pad down", _ => button.ToString(),
    };

    internal static string ButtonComboLabel(GamepadButtons mask, bool ps) =>
        mask == GamepadButtons.None ? "None" : string.Join(" + ", AllButtons.Where(b => (mask & b) == b).Select(b => ButtonLabel(b, ps)));

    private bool PollKeybind(int vk, bool reqCtrl, bool reqShift, bool reqAlt, ref bool wasDown, bool allowed = true)
    {
        if (vk <= 0 || !NativeInput.IsGameForeground()) { wasDown = false; return false; }
        var down = NativeInput.IsOsKeyDown(vk);
        var pressed = down && !wasDown;
        wasDown = down;
        if (!pressed || !allowed || SuppressToggleKey) return false;
        bool ctrl = NativeInput.IsOsKeyDown(NativeInput.VkControl), shift = NativeInput.IsOsKeyDown(NativeInput.VkShift), alt = NativeInput.IsOsKeyDown(NativeInput.VkMenu);
        if (ctrl != reqCtrl || shift != reqShift || alt != reqAlt) return false;
        if (!Active && !KeybindFormat.IsNonTypingKey(vk, ctrl, alt) && (ImGui.GetIO().WantTextInput || NativeInput.IsGameTextInputActive())) return false;
        NativeInput.ConsumeGameKey((VirtualKey)vk);
        return true;
    }

    private bool Repeat(string key, bool down, DateTime now)
    {
        if (!down) { repeats.Remove(key); return false; }
        if (!repeats.TryGetValue(key, out var next)) { repeats[key] = now.AddSeconds(RepeatDelay); return true; }
        if (now < next) return false;
        repeats[key] = now.AddSeconds(RepeatRate);
        return true;
    }

    private static Vector2 Normalize(Vector2 stick) => stick / (Math.Max(Math.Abs(stick.X), Math.Abs(stick.Y)) > 1.5f ? 99f : 1f);

    // ---------------------------------------------------------------- drawing

    private void DrawCursor(CursorStop stop)
    {
        var accent = PopupTheme.Current.Accent with { W = 1 };
        IReadOnlyList<(Vector2 Min, Vector2 Max)> segs = stop.Target < stopCells.Count ? CursorMoves.SpanLineRects(stopCells[stop.Target], stop.Index, stop.EffectiveEnd) : [(stop.Min, stop.Max)];
        if (segs.Count == 0) segs = [(stop.Min, stop.Max)];
        if (level > 0 && popups.UsingWebView)
        {
            static byte B(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0, 255);
            popups.SetWebControllerCursor(segs, $"#{B(accent.X):X2}{B(accent.Y):X2}{B(accent.Z):X2}");
            return;
        }
        popups.SetWebControllerCursor(null);
        var (draw, color) = (ImGui.GetForegroundDrawList(), CssColor.ToAbgr(accent));
        foreach (var (min, max) in segs) draw.AddLine(new Vector2(min.X, max.Y + 2), new Vector2(max.X, max.Y + 2), color, Math.Max(2f, (max.Y - min.Y) / 12f));
    }

    private static void DrawPointer(Vector2 pos)
    {
        var draw = ImGui.GetForegroundDrawList();
        draw.AddCircleFilled(pos, 5f, 0xCC101010, 16);
        draw.AddCircle(pos, 5f, CssColor.ToAbgr(PopupTheme.Current.Accent with { W = 1 }), 16, 2f);
    }

    private void DrawHints()
    {
        if (!config.ControllerShowHints) { lastBottomHintsReserve = 0f; return; }
        bool ps = config.ControllerPlayStationLabels, compact = config.ControllerCompactHints, popupAtLevel = popups.VisibleCount > level, waitingForScan = !config.ControllerAutoScan && !popupAtLevel;
        string L(GamepadButtons b) => ButtonLabel(b, ps);

        hintItems.Clear();
        hintItems.Add(new("LS / D-Pad", backlog.Open && level == 0 ? (wordMode ? "word · ↑↓ line" : "char · ↑↓ line") : (wordMode ? "word" : "char")));
        if (waitingForScan && config.ControllerScanButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerScanButton), "look up"));

        if (popups.VisibleCount > 0)
        {
            if (!(waitingForScan && config.ControllerMineButton == config.ControllerScanButton) && config.ControllerMineButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerMineButton), "mine"));
            if (config.ControllerAudioButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerAudioButton), "audio"));
            if (config.ControllerKnownButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerKnownButton), "known"));
            if (config.ControllerIgnoreButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerIgnoreButton), "ignore"));
            if (config.ControllerPrevEntryButton != GamepadButtons.None || config.ControllerNextEntryButton != GamepadButtons.None) hintItems.Add(new($"{L(config.ControllerPrevEntryButton)}/{L(config.ControllerNextEntryButton)}", "entry"));
            if (!compact && popupAtLevel && popups.HasScanTargets(level) && config.ControllerDiveButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerDiveButton), "inside"));
        }

        if (level == 0 && config.ControllerHistoryButton != GamepadButtons.None && (backlog.Open || backlog.LineCount > 0)) hintItems.Add(new(L(config.ControllerHistoryButton), backlog.Open ? "live" : "backlog"));
        if (!compact && level == 0 && config.ControllerReplayVoiceButton != GamepadButtons.None && (backlog.Open || trackedLiveLineId > 0 || backlog.LatestDialogueLineId is not null)) hintItems.Add(new(L(config.ControllerReplayVoiceButton), "repeat"));
        if (!compact && level == 0 && !backlog.Open && config.ControllerWindowButton != GamepadButtons.None && stopAddons.Distinct(StringComparer.Ordinal).Skip(1).Any()) hintItems.Add(new(L(config.ControllerWindowButton), "window"));
        else if (!compact && level == 0 && backlog.Open && config.ControllerWindowButton != GamepadButtons.None && nativeHover.Targets().Count > 0) hintItems.Add(new(L(config.ControllerWindowButton), "game UI"));
        if (!compact && config.ControllerWordModeButton != GamepadButtons.None) hintItems.Add(new(L(config.ControllerWordModeButton), wordMode ? "chars" : "words"));

        var backSaysExit = false;
        if (config.ControllerBackExitButton != GamepadButtons.None)
        {
            var backLbl = !config.ControllerAutoScan && popupAtLevel ? "close" : level > 0 ? "back" : backlog.Open && !backlog.State.AutoOpened && HasLiveNonHudTarget() ? "live" : "exit";
            backSaysExit = backLbl == "exit";
            hintItems.Add(new(L(config.ControllerBackExitButton), backLbl));
        }
        if (!backSaysExit || !compact)
        {
            if (config.ControllerHoldButton is not (GamepadButtons.None or GamepadButtons.Select or GamepadButtons.Start))
                hintItems.Add(new($"{(config.ControllerTriggerMode == ControllerTriggerMode.Hold ? "Hold " : "")}{ButtonComboLabel(config.ControllerHoldButton, ps)}", "exit"));
            else if (!backSaysExit) hintItems.Add(new(ps ? "Select" : "Back", "exit"));
        }

        var (vp, draw, font, size, scale, textScale) = (ImGui.GetMainViewport(), ImGui.GetForegroundDrawList(), ImGui.GetFont(), ImGui.GetFontSize(), ImGuiHelpers.GlobalScale, UiLayout.TextScale);
        float keyPadX = MathF.Max(4.5f * scale, size * 0.28f), keyPadY = MathF.Max(1.5f * scale, size * 0.10f), keyGap = MathF.Max(4f * scale, size * 0.24f);
        float itemGap = MathF.Max(10f * scale, size * 0.65f), rowGap = MathF.Max(5f * scale, size * 0.32f), padX = MathF.Max(10f * scale, size * 0.58f), padY = MathF.Max(6f * scale, size * 0.36f), margin = MathF.Max(12f * scale, size * 0.65f), rowH = size + keyPadY * 2f;

        hintItemWidths.Clear();
        foreach (var it in hintItems) hintItemWidths.Add(ImGui.CalcTextSize(it.Key).X + keyPadX * 2f + keyGap + ImGui.CalcTextSize(it.Action).X);

        var (headerText, headerIsWarning) = BlockingRefused ? ("Dalamud is not blocking game input — enable plugin gamepad input in Dalamud settings.", true) : !string.IsNullOrWhiteSpace(Notice) ? (Notice, false) : (null, false);
        CollectHintObstacles(vp, scale, textScale, hintObstacles);
        var placement = ControllerHintsLayout.Solve(config.ControllerHintsPosition, new UiScreenRect(vp.Pos.X, vp.Pos.Y, vp.Pos.X + vp.Size.X, vp.Pos.Y + vp.Size.Y),
            hintItemWidths, rowH, itemGap, rowGap, padX, padY, margin, textScale, headerText is null ? null : maxW => ImGui.CalcTextSize(headerText, false, maxW).Y, hintObstacles, lastAutoHintsSlot);
        lastAutoHintsSlot = config.ControllerHintsPosition == ControllerHintsPosition.Auto ? placement.ResolvedSlot : null;
        lastBottomHintsReserve = placement.ResolvedSlot == ControllerHintsPosition.Bottom ? placement.PanelRect.Height + margin + 8f * scale : 0f;

        Vector2 panelMin = new(placement.PanelRect.MinX, placement.PanelRect.MinY), panelMax = new(placement.PanelRect.MaxX, placement.PanelRect.MaxY);
        var accentVec = PopupTheme.Current.Accent with { W = 1f };
        float panelRadius = MathF.Max(6f * scale, size * 0.38f), keyRadius = MathF.Max(3.5f * scale, size * 0.22f);

        draw.AddRectFilled(panelMin, panelMax, 0xDC11141E, panelRadius);
        draw.AddRect(panelMin, panelMax, CssColor.ToAbgr(accentVec with { W = 0.55f }), panelRadius, ImDrawFlags.None, 1.2f);
        draw.PushClipRect(panelMin + new Vector2(2f), panelMax - new Vector2(2f), true);

        float cursorY = panelMin.Y + padY, innerLeft = panelMin.X + padX, innerW = MathF.Max(20f, placement.PanelRect.Width - padX * 2f);
        if (headerText is not null) { draw.AddText(font, size, new Vector2(innerLeft, cursorY), headerIsWarning ? 0xFF7078FFu : 0xFF5CC8FFu, headerText, innerW); cursorY += ImGui.CalcTextSize(headerText, false, innerW).Y + rowGap; }

        uint keyBg = CssColor.ToAbgr(accentVec with { W = 0.24f }), keyBorder = CssColor.ToAbgr(accentVec with { W = 0.62f });
        var centerRows = placement.ResolvedSlot is ControllerHintsPosition.Top or ControllerHintsPosition.Bottom;
        foreach (var row in placement.Rows)
        {
            var rowX = centerRows ? innerLeft + MathF.Max(0f, (innerW - row.Width) * 0.5f) : innerLeft;
            for (var k = 0; k < row.Count; k++)
            {
                var item = hintItems[row.StartIndex + k];
                var keyBoxW = ImGui.CalcTextSize(item.Key).X + keyPadX * 2f;
                draw.AddRectFilled(new Vector2(rowX, cursorY), new Vector2(rowX + keyBoxW, cursorY + rowH), keyBg, keyRadius);
                draw.AddRect(new Vector2(rowX, cursorY), new Vector2(rowX + keyBoxW, cursorY + rowH), keyBorder, keyRadius, ImDrawFlags.None, 1f);
                draw.AddText(font, size, new Vector2(rowX + keyPadX, cursorY + keyPadY), 0xFFFFFFFFu, item.Key);
                draw.AddText(font, size, new Vector2(rowX + keyBoxW + keyGap, cursorY + keyPadY), 0xFFDCE2EEu, item.Action);
                rowX += hintItemWidths[row.StartIndex + k] + itemGap;
            }
            cursorY += rowH + rowGap;
        }
        draw.PopClipRect();
    }

    private void CollectHintObstacles(ImGuiViewportPtr vp, float scale, float textScale, List<HintsObstacle> obstacles)
    {
        obstacles.Clear();
        float padDlg = 10f * scale, padPop = 6f * scale;
        foreach (var (addon, weight) in new[] { ("Talk", 24f), ("TalkSubtitle", 24f), ("_BattleTalk", 22f) }) TryAddAddonObstacle(addon, vp.Pos, padDlg, weight, obstacles);

        for (var i = 0; i < stopCells.Count; i++)
        {
            var addon = i < stopAddons.Count ? stopAddons[i] : string.Empty;
            if ((!string.IsNullOrEmpty(addon) && GameUiHeuristics.IsHudAddon(addon)) || stopCells[i].Count == 0) continue;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var (_, cMin, cMax) in stopCells[i]) (minX, minY, maxX, maxY) = (MathF.Min(minX, cMin.X), MathF.Min(minY, cMin.Y), MathF.Max(maxX, cMax.X), MathF.Max(maxY, cMax.Y));
            if (maxX > minX && maxY > minY) obstacles.Add(new(new UiScreenRect(minX, minY, maxX, maxY).Inflate(padDlg), 20f));
        }

        if (backlog.Bounds is { } b) obstacles.Add(new(new UiScreenRect(b.Min.X, b.Min.Y, b.Max.X, b.Max.Y).Inflate(padPop), 14f));
        for (var i = 0; i < popups.VisibleCount; i++) if (popups.LayerRect(i) is { } p) obstacles.Add(new(new UiScreenRect(p.Min.X, p.Min.Y, p.Max.X, p.Max.Y).Inflate(padPop), 10f));

        var bannerW = MathF.Min(vp.Size.X * 0.56f, 520f * textScale);
        var bannerX = vp.Pos.X + (vp.Size.X - bannerW) * 0.5f;
        obstacles.Add(new(new UiScreenRect(bannerX, vp.Pos.Y, bannerX + bannerW, vp.Pos.Y + MathF.Min(vp.Size.Y * 0.22f, 155f * textScale)), 6f));
        TryAddAddonObstacle("ChatLog", vp.Pos, 4f * scale, 3f, obstacles);
    }

    private static void TryAddAddonObstacle(string addonName, Vector2 vpPos, float inflate, float weight, List<HintsObstacle> obstacles)
    {
        try
        {
            var addon = DalamudServices.GameGui.GetAddonByName(addonName);
            if (addon.IsNull || !addon.IsVisible || addon.ScaledSize.X <= 4f || addon.ScaledSize.Y <= 4f) return;
            var min = vpPos + addon.Position;
            obstacles.Add(new(new UiScreenRect(min.X, min.Y, min.X + addon.ScaledSize.X, min.Y + addon.ScaledSize.Y).Inflate(inflate), weight));
        }
        catch { }
    }

    public void Dispose() => Exit();
}
