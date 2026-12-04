using System.Numerics;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Ui;

/// <summary>Controller cursor movement over on-screen characters.</summary>
static class CursorChecks
{
    public static void Run(Action<bool, string> check)
    {
        // Dialogue block 0: two lines of 5 characters (20 px wide, 24 px tall), then battle talk
        // block 1 lower down, offset to the right.
        var stops = new List<CursorStop>();
        for (var line = 0; line < 2; line++)
            for (var c = 0; c < 5; c++)
                stops.Add(new CursorStop(0, line * 5 + c, new Vector2(100 + c * 20, 100 + line * 30), new Vector2(120 + c * 20, 124 + line * 30)));
        for (var c = 0; c < 3; c++)
            stops.Add(new CursorStop(1, c, new Vector2(170 + c * 20, 300), new Vector2(190 + c * 20, 324)));

        check(CursorMoves.Horizontal(stops, 4, 1) == 5 && CursorMoves.Horizontal(stops, 9, 1) == 10,
            "right moves in reading order, across lines and into the next block");
        check(CursorMoves.Horizontal(stops, 0, -1) == 0 && CursorMoves.Horizontal(stops, 12, 1) == 12,
            "the cursor stays put at either end");
        check(CursorMoves.Vertical(stops, 2, 1) == 7 && CursorMoves.Vertical(stops, 7, -1) == 2,
            "down and up keep the column on the adjacent line");
        check(CursorMoves.Vertical(stops, 6, 1) == 10 && CursorMoves.Vertical(stops, 12, 1) == 12,
            "down reaches the nearest character of a lower block, and stops at the last line");
        check(CursorMoves.Vertical(stops, 10, -1) == 8,
            "up from a lower block lands on the horizontally nearest character");
        check(CursorMoves.Horizontal([], 0, 1) == -1 && CursorMoves.Vertical(stops, -1, 1) == 0,
            "no stops gives no cursor, and a lost cursor restarts at the first stop");

        // Manual-scan state machine (when ControllerAutoScan is false).
        var blockA = new object();
        var blockB = new object();
        var scan = new ControllerScanState();
        check(!scan.OnStopChanged(blockA, 0) && !scan.Active, "moving cursor before scanning keeps scan inactive");

        // Press shared Scan/Mine button (e.g. A/Cross) when no popup is open -> opens popup and consumes press.
        check(scan.HandleScanButton(blockA, 2, popupVisibleAtLevel: false, sharedWithPopupAction: true) == ControllerScanPress.Open
              && scan.Active,
            "pressing Scan when no popup is open activates manual scan");
        // While lookup is still in flight (popup not yet visible), SyncVisibility does not cancel it.
        scan.SyncVisibility(false);
        check(scan.Active, "in-flight manual scan stays active before popup becomes visible");
        // Popup appears.
        scan.SyncVisibility(true);
        // Pressing shared Scan/Mine button while popup is open passes through so Mine can run.
        check(scan.HandleScanButton(blockA, 2, popupVisibleAtLevel: true, sharedWithPopupAction: true) == ControllerScanPress.PassThrough
              && scan.Active,
            "shared Scan/Mine button passes through when popup is already open");
        // Staying on the same stop (e.g. stick jitter or boundary D-pad press) keeps popup open.
        check(!scan.OnStopChanged(blockA, 2) && scan.Active, "no-op cursor movement keeps manual popup open");
        // Toggling word/char mode on the same block aligns index without closing.
        scan.AlignAfterModeToggle(blockA, 3);
        check(scan.Active && !scan.OnStopChanged(blockA, 3), "word/char mode toggle on same block preserves active manual scan");
        // Moving to a different stop clears scan and signals popup close.
        check(scan.OnStopChanged(blockA, 4) && !scan.Active, "moving to a new stop closes the previous manual popup");

        // Dedicated (non-shared) Scan button toggles open and closed.
        check(scan.HandleScanButton(blockA, 4, popupVisibleAtLevel: false, sharedWithPopupAction: false) == ControllerScanPress.Open
              && scan.Active,
            "dedicated Scan button opens manual popup");
        scan.SyncVisibility(true);
        check(scan.HandleScanButton(blockA, 4, popupVisibleAtLevel: true, sharedWithPopupAction: false) == ControllerScanPress.Close
              && !scan.Active,
            "dedicated Scan button closes an already-open manual popup");

        // External dismissal (e.g. clicking outside with mouse) clears active scan instead of reopening.
        scan.HandleScanButton(blockA, 1, popupVisibleAtLevel: false, sharedWithPopupAction: true);
        scan.SyncVisibility(true);
        scan.SyncVisibility(false);
        check(!scan.Active, "externally closed popup clears manual scan state");

        // Dialogue text changing to a new block closes old popup without auto-scanning the new line.
        scan.HandleScanButton(blockA, 0, popupVisibleAtLevel: false, sharedWithPopupAction: true);
        check(scan.OnStopChanged(blockB, 0) && !scan.Active, "dialogue block change closes old manual popup");

        // Backing out of a nested popup restores parent popup scan state.
        scan.RestoreParent(blockA, 2, parentPopupVisible: true);
        check(!scan.OnStopChanged(blockA, 2) && scan.Active,
            "backing out of nested popup keeps parent popup active");
        scan.SyncVisibility(false);
        check(!scan.Active, "dismissing the restored parent popup clears manual scan state");

        // Parsed-word underline rectangles (single-line and line-wrapped).
        var wordCells = new List<(int Index, Vector2 Min, Vector2 Max)>
        {
            (0, new Vector2(100, 100), new Vector2(120, 124)),
            (1, new Vector2(120, 100), new Vector2(140, 124)),
            (2, new Vector2(140, 100), new Vector2(160, 124)),
            (4, new Vector2(100, 132), new Vector2(120, 156)),
            (5, new Vector2(120, 132), new Vector2(140, 156)),
        };
        var singleLine = CursorMoves.SpanLineRects(wordCells, 0, 3);
        check(singleLine.Count == 1 && singleLine[0].Min == new Vector2(100, 100) && singleLine[0].Max == new Vector2(160, 124),
            "parsed word underline spans every character on the same visual line");
        var wrappedWord = CursorMoves.SpanLineRects(wordCells, 2, 6);
        check(wrappedWord.Count == 2
              && wrappedWord[0].Min == new Vector2(140, 100) && wrappedWord[0].Max == new Vector2(160, 124)
              && wrappedWord[1].Min == new Vector2(100, 132) && wrappedWord[1].Max == new Vector2(140, 156),
            "line-wrapped parsed word splits into one underline segment per visual line");

        // Hold trigger: hold to enter, release guard, hold same trigger to exit, no bounce while releasing.
        var trigger = new ControllerTriggerState();
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        check(!trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0), "hold trigger does not fire immediately");
        check(!trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(0.5)), "hold trigger waits for full hold duration");
        check(trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(0.6)), "hold trigger fires on reaching hold duration");
        check(!trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(1.5)),
            "continuing to hold after entering does not immediately exit");
        check(!trigger.Update(false, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(1.6)),
            "releasing the hold trigger does not toggle controller mode");
        check(!trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(2.0)), "holding to exit waits for hold duration");
        check(trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(2.6)), "holding the same trigger exits gamepad mode");
        check(!trigger.Update(true, ControllerTriggerMode.Hold, 0.6, t0.AddSeconds(3.5)),
            "continuing to hold after exiting does not bounce back into gamepad mode");

        // Press trigger: instant enter on press, instant exit on next press, no bounce while held.
        trigger.Reset();
        check(trigger.Update(true, ControllerTriggerMode.Press, 0.6, t0), "press trigger enters immediately on press");
        check(!trigger.Update(true, ControllerTriggerMode.Press, 0.6, t0.AddSeconds(0.1)), "holding press trigger does not double-toggle");
        check(!trigger.Update(false, ControllerTriggerMode.Press, 0.6, t0.AddSeconds(0.2)), "releasing press trigger arms next toggle");
        check(trigger.Update(true, ControllerTriggerMode.Press, 0.6, t0.AddSeconds(0.3)), "pressing trigger again exits immediately");

        // Keybind formatting for extra controller paddle keys & chords.
        check(KeybindFormat.Format(0, false, false, false) == "None"
              && KeybindFormat.Format(0x7C, false, false, false) == "F13"
              && KeybindFormat.Format(0x05, false, false, false) == "Mouse 4"
              && KeybindFormat.Format(0x47, true, true, false) == "Ctrl + Shift + G",
            "keybind formatter labels F13, Mouse 4, and modifier chords cleanly");

        // Hybrid dialogue backlog state machine (auto-fallback, auto-advance pinning, stepping, edge snapping).
        check(ControllerBacklogState.ShouldAutoOpenOnEnter(true, inCutscene: true, hasLiveDialogue: false, hasNonHudWindow: false, backlogCount: 3),
            "backlog auto-opens when entering controller mode during a cutscene with no dialogue box showing");
        check(!ControllerBacklogState.ShouldAutoOpenOnEnter(true, inCutscene: false, hasLiveDialogue: false, hasNonHudWindow: false, backlogCount: 3),
            "backlog does not auto-open during freeroam when not in a cutscene");
        check(!ControllerBacklogState.ShouldAutoOpenOnEnter(true, inCutscene: true, hasLiveDialogue: true, hasNonHudWindow: false, backlogCount: 3)
              && !ControllerBacklogState.ShouldAutoOpenOnEnter(true, inCutscene: true, hasLiveDialogue: false, hasNonHudWindow: true, backlogCount: 3)
              && !ControllerBacklogState.ShouldAutoOpenOnEnter(true, inCutscene: true, hasLiveDialogue: false, hasNonHudWindow: false, backlogCount: 0)
              && !ControllerBacklogState.ShouldAutoOpenOnEnter(false, inCutscene: true, hasLiveDialogue: false, hasNonHudWindow: false, backlogCount: 3),
            "backlog does not auto-open over live dialogue, non-HUD UI, empty history, or when disabled");

        check(ControllerBacklogState.ShouldPinOnLiveAdvance(true, trackedLiveLineId: 10, currentLiveDialogueId: 11, liveDialogueVisible: true)
              && ControllerBacklogState.ShouldPinOnLiveAdvance(true, trackedLiveLineId: 10, currentLiveDialogueId: 10, liveDialogueVisible: false),
            "live dialogue advancing or closing pins the tracked line in the backlog");
        check(!ControllerBacklogState.ShouldPinOnLiveAdvance(true, trackedLiveLineId: 10, currentLiveDialogueId: 10, liveDialogueVisible: true)
              && !ControllerBacklogState.ShouldPinOnLiveAdvance(false, trackedLiveLineId: 10, currentLiveDialogueId: 11, liveDialogueVisible: true)
              && !ControllerBacklogState.ShouldPinOnLiveAdvance(true, trackedLiveLineId: 0, currentLiveDialogueId: 11, liveDialogueVisible: false),
            "unchanged live dialogue or disabled pinning does not pin into backlog");

        var backlog = new ControllerBacklogState();
        long[] ids = [101, 102, 103];
        check(!backlog.OpenAt([]), "opening backlog with empty history stays closed");
        check(backlog.OpenAt(ids, offsetFromLatest: 1) && backlog.Open && backlog.SelectedLineId == 102 && !backlog.HasNewerSinceOpen,
            "opening backlog at offset 1 selects the previous line");
        check(backlog.ConsumePendingSnap(stops) == 0 && backlog.PendingSnap == BacklogSnapEdge.None,
            "initial backlog open snaps to the first stop");

        // Stepping older schedules BottomNearestX snap; stepping newer schedules TopNearestX snap.
        check(backlog.Step(ids, -1, cursorX: 155f) && backlog.SelectedLineId == 101 && backlog.PendingSnap == BacklogSnapEdge.BottomNearestX,
            "stepping older selects line -2 and snaps to its bottom row");
        // In `stops`, block 0 has two rows (y=100..124, y=130..154) and block 1 has bottom row (y=300..324, x=170..230).
        var twoRowStops = stops.Take(10).ToList();
        check(backlog.ConsumePendingSnap(twoRowStops) == 7,
            "BottomNearestX snap lands on the horizontally closest word on the last visual row");
        check(!backlog.Step(ids, -1, cursorX: 155f) && backlog.SelectedLineId == 101,
            "stepping older at the oldest line stays put");

        // New line arrives while browsing older line -> HasNewerSinceOpen flips true.
        long[] grown = [101, 102, 103, 104];
        check(backlog.Sync(grown) == 0 && backlog.HasNewerSinceOpen,
            "new captured lines flag HasNewerSinceOpen while keeping current line selected");

        // Stepping down toward newer lines uses TopNearestX; reaching latest clears HasNewerSinceOpen.
        check(backlog.Step(grown, 1, cursorX: 155f) && backlog.SelectedLineId == 102 && backlog.PendingSnap == BacklogSnapEdge.TopNearestX,
            "stepping newer selects the next line and snaps to its top row");
        check(backlog.ConsumePendingSnap(twoRowStops) == 2,
            "TopNearestX snap lands on the horizontally closest word on the first visual row");
        check(backlog.SelectLine(grown, 104) && backlog.SelectedLineId == 104 && !backlog.HasNewerSinceOpen && backlog.PendingSnap == BacklogSnapEdge.None,
            "selecting the newest line via pointer clears HasNewerSinceOpen without forcing an edge snap");

        // Pinned from advance and history trimming fallback.
        check(backlog.OpenAt(grown, explicitLineId: 102, pinnedFromAdvance: true) && backlog.PinnedFromLiveLineId == 102 && backlog.HasNewerSinceOpen,
            "opening pinned on an advanced line marks it pinned and notes newer dialogue");
        long[] trimmed = [103, 104];
        check(backlog.Sync(trimmed) == 0 && backlog.SelectedLineId == 103,
            "trimming the selected line falls back cleanly to the oldest surviving line");

        // Replay target resolution & outside-controller-mode quick-replay policy.
        check(ControllerBacklogState.ResolveReplayTargetLineId(backlogOpen: true, selectedBacklogLineId: 102, trackedLiveLineId: 104, latestDialogueLineId: 105) == 102
              && ControllerBacklogState.ResolveReplayTargetLineId(backlogOpen: false, selectedBacklogLineId: 102, trackedLiveLineId: 104, latestDialogueLineId: 105) == 104
              && ControllerBacklogState.ResolveReplayTargetLineId(backlogOpen: false, selectedBacklogLineId: null, trackedLiveLineId: 0, latestDialogueLineId: 105) == 105
              && ControllerBacklogState.ResolveReplayTargetLineId(backlogOpen: false, selectedBacklogLineId: null, trackedLiveLineId: 0, latestDialogueLineId: null) == 0,
            "replay target prefers selected backlog line, then scanned live line, then latest cutscene dialogue line");

        check(!ControllerBacklogState.ShouldFireGamepadQuickReplay(hasBinding: false, cutsceneOnly: false, inCutsceneOrDialogue: true, backlogOpen: true)
              && !ControllerBacklogState.ShouldFireGamepadQuickReplay(hasBinding: true, cutsceneOnly: true, inCutsceneOrDialogue: false, backlogOpen: false)
              && ControllerBacklogState.ShouldFireGamepadQuickReplay(hasBinding: true, cutsceneOnly: true, inCutsceneOrDialogue: true, backlogOpen: false)
              && ControllerBacklogState.ShouldFireGamepadQuickReplay(hasBinding: true, cutsceneOnly: true, inCutsceneOrDialogue: false, backlogOpen: true)
              && ControllerBacklogState.ShouldFireGamepadQuickReplay(hasBinding: true, cutsceneOnly: false, inCutsceneOrDialogue: false, backlogOpen: false),
            "gamepad quick replay enforces cutscene/dialogue guard when enabled and allows anytime replay when disabled");

        check(!ControllerBacklogState.ShouldFireGamepadBlurToggle(hasBinding: false, cutsceneOnly: false, inCutsceneOrDialogue: true)
              && !ControllerBacklogState.ShouldFireGamepadBlurToggle(hasBinding: true, cutsceneOnly: true, inCutsceneOrDialogue: false)
              && ControllerBacklogState.ShouldFireGamepadBlurToggle(hasBinding: true, cutsceneOnly: true, inCutsceneOrDialogue: true)
              && ControllerBacklogState.ShouldFireGamepadBlurToggle(hasBinding: true, cutsceneOnly: false, inCutsceneOrDialogue: false),
            "outside-controller-mode gamepad blur toggle respects binding and optional cutscene/dialogue guard");

        // Controller hints panel wrapping & dialogue-avoiding auto placement.
        var wrappedRows = ControllerHintsLayout.WrapItems([120f, 110f, 130f, 100f], maxRowWidth: 260f, gap: 12f);
        check(wrappedRows.Count == 2
              && wrappedRows[0].StartIndex == 0 && wrappedRows[0].Count == 2
              && wrappedRows[1].StartIndex == 2 && wrappedRows[1].Count == 2,
            "controller hints wrap cleanly across rows when text size expands chip widths");

        var vp = new UiScreenRect(0f, 0f, 1920f, 1080f);
        float[] largeChips = [180f, 130f, 140f, 150f, 145f, 155f, 140f, 160f];

        // When no dialogue occupies the bottom-center, Auto uses the clean bottom bar.
        var clearPlacement = ControllerHintsLayout.Solve(
            ControllerHintsPosition.Auto, vp, largeChips,
            rowHeight: 30f, itemGap: 14f, rowGap: 8f, padX: 14f, padY: 10f, margin: 16f, textScale: 1.5f,
            measureHeaderHeight: null,
            obstacles: [new HintsObstacle(new UiScreenRect(660f, 0f, 1260f, 180f), 6f)]);
        check(clearPlacement.ResolvedSlot == ControllerHintsPosition.Bottom
              && clearPlacement.OverlapScore <= 0.01f
              && clearPlacement.PanelRect.MinX >= vp.MinX && clearPlacement.PanelRect.MaxX <= vp.MaxX
              && clearPlacement.PanelRect.MinY >= vp.MinY && clearPlacement.PanelRect.MaxY <= vp.MaxY,
            "auto controller hints stay inside viewport and use bottom bar when bottom-center is clear");

        // When FFXIV's Talk box occupies bottom-center and a popup sits above it, Auto moves clear into a corner.
        var talkRect = new UiScreenRect(560f, 890f, 1360f, 1070f);
        var popupRect = new UiScreenRect(700f, 520f, 1220f, 890f);
        var bannerRect = new UiScreenRect(660f, 0f, 1260f, 180f);
        var dialogueObstacles = new List<HintsObstacle>
        {
            new(talkRect, 24f),
            new(popupRect, 10f),
            new(bannerRect, 6f),
        };
        var avoidTalk = ControllerHintsLayout.Solve(
            ControllerHintsPosition.Auto, vp, largeChips,
            rowHeight: 30f, itemGap: 14f, rowGap: 8f, padX: 14f, padY: 10f, margin: 16f, textScale: 1.5f,
            measureHeaderHeight: null,
            obstacles: dialogueObstacles);
        check(avoidTalk.ResolvedSlot == ControllerHintsPosition.BottomRight
              && avoidTalk.PanelRect.IntersectionArea(talkRect) <= 0.01f
              && avoidTalk.PanelRect.IntersectionArea(popupRect) <= 0.01f
              && avoidTalk.PanelRect.MaxX <= vp.MaxX && avoidTalk.PanelRect.MaxY <= vp.MaxY,
            "auto controller hints move out of FFXIV's Talk box into a clear bottom-right corner");

        // If bottom-right is also obstructed (e.g. narrow screen or wide dialogue), Auto climbs to TopRight.
        var narrowVp = new UiScreenRect(0f, 0f, 1280f, 800f);
        var wideBottomTalk = new UiScreenRect(180f, 640f, 1180f, 795f);
        var topRightFallback = ControllerHintsLayout.Solve(
            ControllerHintsPosition.Auto, narrowVp, largeChips,
            rowHeight: 34f, itemGap: 14f, rowGap: 8f, padX: 14f, padY: 10f, margin: 14f, textScale: 1.6f,
            measureHeaderHeight: null,
            obstacles: [new HintsObstacle(wideBottomTalk, 24f), new HintsObstacle(new UiScreenRect(360f, 0f, 920f, 170f), 6f)]);
        check(topRightFallback.ResolvedSlot == ControllerHintsPosition.TopRight
              && topRightFallback.PanelRect.IntersectionArea(wideBottomTalk) <= 0.01f
              && topRightFallback.PanelRect.MaxX <= narrowVp.MaxX && topRightFallback.PanelRect.MinX >= narrowVp.MinX,
            "auto controller hints fall back to top-right when bottom-right overlaps dialogue");

        // Explicit user preference is honored and still clamped cleanly inside viewport even with huge text.
        var explicitTop = ControllerHintsLayout.Solve(
            ControllerHintsPosition.Top, narrowVp, [500f, 500f, 500f],
            rowHeight: 42f, itemGap: 16f, rowGap: 10f, padX: 16f, padY: 12f, margin: 16f, textScale: 2.2f,
            measureHeaderHeight: _ => 48f,
            obstacles: dialogueObstacles);
        check(explicitTop.ResolvedSlot == ControllerHintsPosition.Top
              && explicitTop.Rows.Count >= 2
              && explicitTop.PanelRect.MinX >= narrowVp.MinX && explicitTop.PanelRect.MaxX <= narrowVp.MaxX
              && explicitTop.PanelRect.MinY >= narrowVp.MinY && explicitTop.PanelRect.MaxY <= narrowVp.MaxY,
            "explicit controller hints placement wraps and clamps inside viewport at very large font sizes");

        // Keybinds controller SVG & dynamic orthogonal wire layout checks.
        foreach (var style in new[] { ControllerStyle.PlayStation, ControllerStyle.Xbox })
        {
            var svg = ControllerDiagramLayout.GetSvg(style);
            var prims = svg.Layout(new Vector2(20, 20), new Vector2(360, 245));
            var filledShapes = prims.OfType<SvgShape>().Where(static s => s.Fill is not null && s.Triangles.Count >= 3).ToList();
            check(filledShapes.Count >= 12 && prims.OfType<SvgShape>().All(static s => s.Points.Count >= 2),
                $"{style} controller SVG parses and triangulates cleanly for ImGui draw lists");
        }

        // Dynamic callout routing: rebinding an action from South (right) to L2 (left) moves its card & leader wire across the controller.
        var defaultActions = new List<DiagramActionSpec>
        {
            new("mine", "Mine to Anki", "Save word", "Mining", ControllerDiagramLayout.WireAccent, DiagramButton.South, true),
            new("window", "Cycle UI window", "Jump window", "Nav", ControllerDiagramLayout.WireViolet, DiagramButton.L1, true),
            new("combo", "Controller Mode", "Hold", "Activation", ControllerDiagramLayout.WireAccent, DiagramButton.L1 | DiagramButton.R1, true, AllowCombos: true),
            new("none", "Voice Repeat", "Unbound", "Voice", ControllerDiagramLayout.WireTeal, DiagramButton.None, true, AllowCombos: true),
            new("dpad", "Move cursor", "Word/char", "Fixed", ControllerDiagramLayout.WireTeal, DiagramButton.None, false, IsDpad: true, FixedBadge: "D-Pad"),
        };
        var layoutBefore = ControllerDiagramLayout.ComputeLayout(ControllerStyle.PlayStation, defaultActions, 760f, 1f, 42f);
        var mineBefore = layoutBefore.Callouts.Single(static c => c.Action.Id == "mine");
        var comboPlacement = layoutBefore.Callouts.Single(static c => c.Action.Id == "combo");
        check(mineBefore.Side == CalloutSide.Right && mineBefore.Wires.Count == 1 && mineBefore.Wires[0].Count >= 2,
            "South-bound action routes to the right side with an orthogonal leader wire");
        check(comboPlacement.Side == CalloutSide.Top && comboPlacement.Wires.Count == 2,
            "dual-shoulder combo (L1+R1) routes to the top band with dual leader wires from both shoulders");
        check(layoutBefore.Unbound.Count == 1 && layoutBefore.Unbound[0].Id == "none",
            "unbound actions move to the unbound tray without cluttering the SVG wires");

        var reboundActions = defaultActions.Select(a => a.Id == "mine" ? a with { Binding = DiagramButton.L2 } : a).ToList();
        var layoutAfter = ControllerDiagramLayout.ComputeLayout(ControllerStyle.PlayStation, reboundActions, 760f, 1f, 42f);
        var mineAfter = layoutAfter.Callouts.Single(static c => c.Action.Id == "mine");
        check(mineAfter.Side == CalloutSide.Left && mineAfter.AnchorPoints[0] != mineBefore.AnchorPoints[0],
            "rebinding an action from South to L2 dynamically relocates its callout card and leader wire to the left side");

        // Conflict analysis: Scan + Mine sharing South when auto-scan is off is intentional; Mine + Audio sharing South is flagged.
        var scanMineShare = ControllerDiagramLayout.AnalyzeConflicts(
            [("scan", "Look up", DiagramButton.South, true), ("mine", "Mine", DiagramButton.South, true), ("audio", "Audio", DiagramButton.West, true)],
            controllerAutoScan: false);
        check(scanMineShare.TryGetValue("mine", out var smInfo) && !smInfo.HasConflict && smInfo.SharedNote is not null,
            "Scan + Mine sharing South with auto-scan off is noted as an intentional shared bind rather than an error");
        var realConflict = ControllerDiagramLayout.AnalyzeConflicts(
            [("mine", "Mine", DiagramButton.South, true), ("audio", "Audio", DiagramButton.South, true)],
            controllerAutoScan: true);
        check(realConflict["mine"].HasConflict && realConflict["audio"].HasConflict,
            "two distinct actions bound to the same button are flagged with a conflict warning");

        // Swap calculation exchanges buttons cleanly between conflicting actions.
        var swap = ControllerDiagramLayout.ComputeSwap(DiagramButton.South, DiagramButton.West, [("audio", DiagramButton.West)]);
        check(swap.NewTarget == DiagramButton.West && swap.SwappedWithId == "audio" && swap.SwappedOldValue == DiagramButton.South,
            "binding swap cleanly exchanges buttons between conflicting actions");
    }
}
