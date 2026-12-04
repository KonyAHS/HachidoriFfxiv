using Dalamud.Bindings.ImGui;

namespace HachidoriFfxiv.Ui;

/// <summary>A place the controller cursor can stop: a character or word of a text block, and its rectangle on screen.</summary>
public readonly record struct CursorStop(int Target, int Index, Vector2 Min, Vector2 Max, int EndIndex = -1)
{
    public Vector2 Center => (Min + Max) * 0.5f;
    public float Height => Max.Y - Min.Y;
    public int EffectiveEnd => EndIndex > Index ? EndIndex : Index + 1;
}

/// <summary>Pure controller cursor navigation and span-merging helpers.</summary>
public static class CursorMoves
{
    public static int Horizontal(IReadOnlyList<CursorStop> stops, int current, int direction) =>
        stops.Count == 0 ? -1 : current < 0 || current >= stops.Count ? 0 : Math.Clamp(current + Math.Sign(direction), 0, stops.Count - 1);

    public static int Vertical(IReadOnlyList<CursorStop> stops, int current, int direction)
    {
        if (stops.Count == 0) return -1;
        if (current < 0 || current >= stops.Count) return 0;
        var here = stops[current];
        var tol = Math.Max(2f, here.Height * 0.5f);

        float? lineY = null;
        foreach (var s in stops)
        {
            var dy = s.Center.Y - here.Center.Y;
            if (direction < 0 ? dy >= -tol : dy <= tol) continue;
            if (lineY is null || (direction < 0 ? s.Center.Y > lineY : s.Center.Y < lineY)) lineY = s.Center.Y;
        }
        if (lineY is not { } y) return current;

        int best = current;
        var bestDist = float.MaxValue;
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            if (Math.Abs(s.Center.Y - y) > Math.Max(2f, s.Height * 0.5f)) continue;
            var dist = Math.Abs(s.Center.X - here.Center.X);
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        return best;
    }

    public static List<(Vector2 Min, Vector2 Max)> SpanLineRects(IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)> cells, int startIndex, int endIndex)
    {
        var result = new List<(Vector2 Min, Vector2 Max)>();
        if (cells.Count == 0 || endIndex <= startIndex) return result;
        bool hasLine = false;
        Vector2 lineMin = Vector2.Zero, lineMax = Vector2.Zero;

        foreach (var (index, min, max) in cells)
        {
            if (index < startIndex || index >= endIndex) continue;
            if (!hasLine) { hasLine = true; (lineMin, lineMax) = (min, max); continue; }
            var tol = MathF.Max(4f, MathF.Max(lineMax.Y - lineMin.Y, max.Y - min.Y) * 0.5f);
            if (MathF.Abs((min.Y + max.Y) * 0.5f - (lineMin.Y + lineMax.Y) * 0.5f) <= tol)
                (lineMin, lineMax) = (Vector2.Min(lineMin, min), Vector2.Max(lineMax, max));
            else { result.Add((lineMin, lineMax)); (lineMin, lineMax) = (min, max); }
        }
        if (hasLine) result.Add((lineMin, lineMax));
        return result;
    }
}

public enum ControllerTriggerMode { Hold, Press }
public enum VoicedBlurToggleAction { ToggleSetting, RevealCurrentLine }
public enum ControllerScanPress { None, Open, Close, PassThrough }
public enum BacklogSnapEdge { None, FirstStop, TopNearestX, BottomNearestX }

/// <summary>Tracks controller-mode enter/exit trigger timing (hold or press) without bouncing.</summary>
public sealed class ControllerTriggerState
{
    private DateTime? holdStarted;
    private bool waitingForRelease, wasDown;
    public bool WaitingForRelease => waitingForRelease;

    public void Reset() { holdStarted = null; waitingForRelease = wasDown = false; }
    public void RequireReleaseIfDown(bool triggerDown) { holdStarted = null; if (triggerDown) waitingForRelease = true; }

    public bool Update(bool triggerDown, ControllerTriggerMode mode, double holdSeconds, DateTime now)
    {
        var justPressed = triggerDown && !wasDown;
        wasDown = triggerDown;
        if (!triggerDown) { holdStarted = null; waitingForRelease = false; return false; }
        if (waitingForRelease) return false;
        if (mode == ControllerTriggerMode.Press)
        {
            if (!justPressed) return false;
            waitingForRelease = true; holdStarted = null; return true;
        }
        holdStarted ??= now;
        if ((now - holdStarted.Value).TotalSeconds < Math.Max(0.05, holdSeconds)) return false;
        waitingForRelease = true; holdStarted = null; return true;
    }
}

/// <summary>Human-readable labels for Windows virtual-key chords used as optional toggle keybinds.</summary>
public static class KeybindFormat
{
    public static string Format(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk <= 0) return "None";
        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (shift) parts.Add("Shift");
        if (alt) parts.Add("Alt");
        parts.Add(KeyName(vk));
        return string.Join(" + ", parts);
    }

    public static string KeyName(int vk) => vk switch
    {
        0 => "None", 0x04 => "Middle Click", 0x05 => "Mouse 4", 0x06 => "Mouse 5",
        0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x13 => "Pause", 0x14 => "Caps Lock",
        0x20 => "Space", 0x21 => "Page Up", 0x22 => "Page Down", 0x23 => "End", 0x24 => "Home",
        0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
        0x2C => "Print Screen", 0x2D => "Insert", 0x2E => "Delete",
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => $"Num {vk - 0x60}",
        0x6A => "Num *", 0x6B => "Num +", 0x6C => "Num Sep", 0x6D => "Num -", 0x6E => "Num .", 0x6F => "Num /",
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        0x90 => "Num Lock", 0x91 => "Scroll Lock",
        0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`",
        0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
        _ => $"Key 0x{vk:X2}",
    };

    public static bool IsNonTypingKey(int vk, bool ctrl, bool alt) =>
        ctrl || alt || vk is 0x04 or 0x05 or 0x06 or 0x13 or 0x2C or 0x2D or 0x91 or (>= 0x70 and <= 0x87);
}

/// <summary>Tracks manual-scan state for controller mode when auto-scan is disabled.</summary>
public sealed class ControllerScanState
{
    private bool popupObserved;
    public bool Active { get; private set; }
    public object? ScannedBlock { get; private set; }
    public int ScannedIndex { get; private set; } = -1;

    public void Reset() => (Active, popupObserved, ScannedBlock, ScannedIndex) = (false, false, null, -1);

    public void SyncVisibility(bool popupVisibleAtLevel)
    {
        if (!Active) return;
        if (popupVisibleAtLevel) popupObserved = true;
        else if (popupObserved) Reset();
    }

    public bool OnStopChanged(object? block, int index)
    {
        if (!Active || (ReferenceEquals(ScannedBlock, block) && ScannedIndex == index)) return false;
        Reset();
        return true;
    }

    public void AlignAfterModeToggle(object? block, int index)
    {
        if (!Active) return;
        if (ReferenceEquals(ScannedBlock, block)) ScannedIndex = index; else Reset();
    }

    public void RestoreParent(object? block, int index, bool parentPopupVisible)
    {
        if (parentPopupVisible && block is not null) (Active, popupObserved, ScannedBlock, ScannedIndex) = (true, true, block, index);
        else Reset();
    }

    public ControllerScanPress HandleScanButton(object? block, int index, bool popupVisibleAtLevel, bool sharedWithPopupAction)
    {
        if (!Active || !popupVisibleAtLevel)
        {
            if (block is null) return ControllerScanPress.None;
            (Active, popupObserved, ScannedBlock, ScannedIndex) = (true, false, block, index);
            return ControllerScanPress.Open;
        }
        if (sharedWithPopupAction) return ControllerScanPress.PassThrough;
        Reset();
        return ControllerScanPress.Close;
    }
}

/// <summary>Pure selection, auto-fallback, and auto-advance pinning state for the controller dialogue backlog.</summary>
public sealed class ControllerBacklogState
{
    private long openedLatestId;
    public bool Open { get; private set; }
    public long SelectedLineId { get; private set; }
    public bool AutoOpened { get; private set; }
    public long? PinnedFromLiveLineId { get; private set; }
    public bool HasNewerSinceOpen { get; private set; }
    public BacklogSnapEdge PendingSnap { get; private set; }
    public float PendingSnapX { get; private set; }

    public static bool ShouldAutoOpenOnEnter(bool autoOpenEnabled, bool inCutscene, bool hasLiveDialogue, bool hasNonHudWindow, int backlogCount) =>
        autoOpenEnabled && inCutscene && !hasLiveDialogue && !hasNonHudWindow && backlogCount > 0;

    public static bool ShouldPinOnLiveAdvance(bool pinEnabled, long trackedLiveLineId, long? currentLiveDialogueId, bool liveDialogueVisible) =>
        pinEnabled && trackedLiveLineId > 0 && (!liveDialogueVisible || (currentLiveDialogueId is { } cur && cur != trackedLiveLineId));

    public static long ResolveReplayTargetLineId(bool backlogOpen, long? selectedBacklogLineId, long trackedLiveLineId, long? latestDialogueLineId) =>
        backlogOpen ? selectedBacklogLineId ?? 0 : trackedLiveLineId > 0 ? trackedLiveLineId : latestDialogueLineId ?? 0;

    public static bool ShouldFireGamepadQuickReplay(bool hasBinding, bool cutsceneOnly, bool inCutsceneOrDialogue, bool backlogOpen) =>
        hasBinding && (!cutsceneOnly || inCutsceneOrDialogue || backlogOpen);

    public static bool ShouldFireGamepadBlurToggle(bool hasBinding, bool cutsceneOnly, bool inCutsceneOrDialogue) =>
        hasBinding && (!cutsceneOnly || inCutsceneOrDialogue);

    public bool OpenAt(IReadOnlyList<long> lineIds, int offsetFromLatest = 0, long? explicitLineId = null,
        bool autoOpened = false, bool pinnedFromAdvance = false, BacklogSnapEdge snap = BacklogSnapEdge.FirstStop, float snapX = 0f)
    {
        if (lineIds.Count == 0) return false;
        var chosen = explicitLineId is { } target ? LastIndexOf(lineIds, target) : -1;
        if (chosen < 0) chosen = Math.Clamp(lineIds.Count - 1 - Math.Max(0, offsetFromLatest), 0, lineIds.Count - 1);

        Open = true;
        SelectedLineId = lineIds[chosen];
        openedLatestId = lineIds[^1];
        AutoOpened = autoOpened;
        PinnedFromLiveLineId = pinnedFromAdvance ? SelectedLineId : null;
        HasNewerSinceOpen = pinnedFromAdvance && SelectedLineId != openedLatestId;
        (PendingSnap, PendingSnapX) = (snap, snapX);
        return true;
    }

    public void Close() =>
        (Open, SelectedLineId, openedLatestId, AutoOpened, PinnedFromLiveLineId, HasNewerSinceOpen, PendingSnap, PendingSnapX) =
        (false, 0, 0, false, null, false, BacklogSnapEdge.None, 0f);

    public int Sync(IReadOnlyList<long> lineIds)
    {
        if (!Open) return -1;
        if (lineIds.Count == 0) { Close(); return -1; }
        if (lineIds[^1] > openedLatestId) HasNewerSinceOpen = true;
        if (LastIndexOf(lineIds, SelectedLineId) is >= 0 and var idx) return idx;
        (SelectedLineId, PendingSnap) = (lineIds[0], BacklogSnapEdge.FirstStop);
        return 0;
    }

    public bool Step(IReadOnlyList<long> lineIds, int delta, float cursorX)
    {
        if (!Open || lineIds.Count == 0 || delta == 0) return false;
        var idx = Sync(lineIds);
        var next = idx >= 0 ? Math.Clamp(idx + Math.Sign(delta), 0, lineIds.Count - 1) : -1;
        if (idx < 0 || next == idx) return false;
        (SelectedLineId, PendingSnap, PendingSnapX) = (lineIds[next], delta < 0 ? BacklogSnapEdge.BottomNearestX : BacklogSnapEdge.TopNearestX, cursorX);
        if (next == lineIds.Count - 1) MarkAtLatest(lineIds[^1]);
        return true;
    }

    public bool SelectLine(IReadOnlyList<long> lineIds, long lineId)
    {
        if (!Open || lineIds.Count == 0 || lineId == SelectedLineId) return false;
        var idx = LastIndexOf(lineIds, lineId);
        if (idx < 0) return false;
        (SelectedLineId, PendingSnap) = (lineId, BacklogSnapEdge.None);
        if (idx == lineIds.Count - 1) MarkAtLatest(lineIds[^1]);
        return true;
    }

    public int? ConsumePendingSnap(IReadOnlyList<CursorStop> stops)
    {
        var edge = PendingSnap;
        if (edge == BacklogSnapEdge.None || stops.Count == 0) return null;
        PendingSnap = BacklogSnapEdge.None;
        if (edge == BacklogSnapEdge.FirstStop) return 0;

        var targetY = edge == BacklogSnapEdge.TopNearestX ? float.MaxValue : float.MinValue;
        foreach (var s in stops) if (edge == BacklogSnapEdge.TopNearestX ? s.Center.Y < targetY : s.Center.Y > targetY) targetY = s.Center.Y;

        int best = 0;
        var bestDx = float.MaxValue;
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            if (MathF.Abs(s.Center.Y - targetY) > MathF.Max(2f, s.Height * 0.5f)) continue;
            var dx = MathF.Abs(s.Center.X - PendingSnapX);
            if (dx < bestDx) { bestDx = dx; best = i; }
        }
        return best;
    }

    private void MarkAtLatest(long latest) => (openedLatestId, HasNewerSinceOpen, PinnedFromLiveLineId) = (latest, false, null);

    private static int LastIndexOf(IReadOnlyList<long> ids, long target)
    {
        for (var i = ids.Count - 1; i >= 0; i--) if (ids[i] == target) return i;
        return -1;
    }
}

/// <summary>Neutralizes Dalamud's full-viewport translucent dark tint drawn while EnableGamepadNav is active.</summary>
public static unsafe class ControllerScreenTint
{
    public static int ClearBackgroundTint()
    {
        var vp = ImGui.GetMainViewport();
        return vp.Size.X <= 1f || vp.Size.Y <= 1f ? 0 : ClearViewportTintQuads(ImGui.GetBackgroundDrawList(), vp.Pos, vp.Pos + vp.Size);
    }

    public static int ClearViewportTintQuads(ImDrawListPtr drawList, Vector2 vpMin, Vector2 vpMax)
    {
        var vtxBuf = drawList.VtxBuffer;
        var count = vtxBuf.Size;
        if (count < 4 || vtxBuf.Data == null) return 0;
        var cleared = 0;
        const float eps = 2f;
        for (var i = 0; i <= count - 4; i++)
        {
            var v0 = vtxBuf.Data[i];
            if (!IsTintColor(v0.Col)) continue;
            ImDrawVert v1 = vtxBuf.Data[i + 1], v2 = vtxBuf.Data[i + 2], v3 = vtxBuf.Data[i + 3];
            if (v1.Col != v0.Col || v2.Col != v0.Col || v3.Col != v0.Col) continue;
            float minX = MathF.Min(MathF.Min(v0.Pos.X, v1.Pos.X), MathF.Min(v2.Pos.X, v3.Pos.X));
            float minY = MathF.Min(MathF.Min(v0.Pos.Y, v1.Pos.Y), MathF.Min(v2.Pos.Y, v3.Pos.Y));
            float maxX = MathF.Max(MathF.Max(v0.Pos.X, v1.Pos.X), MathF.Max(v2.Pos.X, v3.Pos.X));
            float maxY = MathF.Max(MathF.Max(v0.Pos.Y, v1.Pos.Y), MathF.Max(v2.Pos.Y, v3.Pos.Y));
            if (MathF.Abs(minX - vpMin.X) <= eps && MathF.Abs(minY - vpMin.Y) <= eps && MathF.Abs(maxX - vpMax.X) <= eps && MathF.Abs(maxY - vpMax.Y) <= eps)
            {
                vtxBuf.Data[i].Col = vtxBuf.Data[i + 1].Col = vtxBuf.Data[i + 2].Col = vtxBuf.Data[i + 3].Col = 0;
                cleared++;
                i += 3;
            }
        }
        return cleared;
    }

    private static bool IsTintColor(uint abgr) =>
        ((abgr >> 24) & 0xFF) is >= 0x10 and <= 0xB0 && ((abgr >> 16) & 0xFF) <= 0x40 && ((abgr >> 8) & 0xFF) <= 0x40 && (abgr & 0xFF) <= 0x40;
}
