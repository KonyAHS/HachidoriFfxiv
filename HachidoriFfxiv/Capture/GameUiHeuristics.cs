namespace HachidoriFfxiv.Capture;

internal readonly record struct TalkTextNodeCandidate(
    int Index, uint NodeId, float X, float Y, ushort Width, ushort Height,
    bool Visible, bool MultiLine, bool WordWrap, bool HasText);

internal readonly record struct AddonVisibilitySnapshot(
    bool IsShowState,
    bool IsHideState,
    ushort VisibilityFlags,
    byte Alpha,
    byte UiFlagsHideCount,
    int NodeListCount,
    bool RootVisible,
    bool IgnoreUiDisplayMode);

/// <summary>Pure, ClientStructs-free UI classification and node-selection heuristics.</summary>
internal static class GameUiHeuristics
{
    internal const uint TooltipDepthLayer = 9;

    /// <summary>
    /// Determines whether an FFXIV UI addon is actually visible on screen.
    /// <c>AtkUnitBase.IsVisible</c> only tests <c>VisibilityState.Show</c> and stays true when an element
    /// is hidden in HUD Layout (<c>VisibilityFlags</c> bit 0), hidden by the game (<c>VisibilityFlags</c> bit 2),
    /// hidden behind a modal (<c>VisibilityState.Hide</c>), faded out (<c>Alpha == 0</c>), hidden via
    /// <c>UiFlags</c>, stripped of draw nodes (<c>NodeListCount == 0</c>), or hidden by Toggle UI Display Mode.
    /// </summary>
    internal static bool IsAddonEffectivelyVisible(in AddonVisibilitySnapshot state, bool gameUiHidden) =>
        state.IsShowState
        && !state.IsHideState
        && state.VisibilityFlags == 0
        && state.Alpha != 0
        && state.UiFlagsHideCount == 0
        && state.NodeListCount > 0
        && state.RootVisible
        && (!gameUiHidden || state.IgnoreUiDisplayMode);

    internal static (int SpeakerIndex, int BodyIndex) SelectTalkNodeIndices(ReadOnlySpan<TalkTextNodeCandidate> candidates)
    {
        // Pass 1: visible multi-line/wrapped; Pass 2: any multi-line/wrapped (line transition); Pass 3: largest visible dialogue box.
        var bodyIdx = PickBody(candidates, requireVisible: true, requireMultiOrWrap: true, minHeight: 30, preferHasText: true);
        if (bodyIdx < 0) bodyIdx = PickBody(candidates, requireVisible: false, requireMultiOrWrap: true, minHeight: 30, preferHasText: false);
        if (bodyIdx < 0) bodyIdx = PickBody(candidates, requireVisible: true, requireMultiOrWrap: false, minHeight: 45, preferHasText: true);
        if (bodyIdx < 0) return (-1, -1);

        var body = candidates[bodyIdx];
        var speakerIdx = -1;
        var speakerScore = long.MinValue;
        for (var i = 0; i < candidates.Length; i++)
        {
            if (i == bodyIdx) continue;
            var c = candidates[i];
            if (!c.Visible || c.Width == 0 || c.Height == 0 || c.Y >= body.Y || c.Height >= body.Height) continue;
            var score = (c.HasText ? 1_000_000_000L : 0L) + (c.MultiLine ? 0L : 100_000_000L) + c.Width * 100L - (long)Math.Abs(body.Y - c.Y);
            if (score > speakerScore) { speakerScore = score; speakerIdx = i; }
        }
        return (speakerIdx, bodyIdx);
    }

    private static int PickBody(ReadOnlySpan<TalkTextNodeCandidate> candidates, bool requireVisible, bool requireMultiOrWrap, ushort minHeight, bool preferHasText)
    {
        var bestIdx = -1;
        var bestScore = -1L;
        for (var i = 0; i < candidates.Length; i++)
        {
            var c = candidates[i];
            if ((requireVisible && !c.Visible) || (requireMultiOrWrap && !c.MultiLine && !c.WordWrap) || c.Width < 100 || c.Height < minHeight) continue;
            var area = (long)c.Width * c.Height;
            var score = preferHasText ? area * 2 + (c.HasText ? 1 : 0) : area;
            if (score > bestScore) { bestScore = score; bestIdx = i; }
        }
        return bestIdx;
    }

    internal static bool TryParseChatPanelIndex(string? name, out int index)
    {
        const string Prefix = "ChatLogPanel_";
        index = -1;
        return !string.IsNullOrEmpty(name) && name.StartsWith(Prefix, StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(Prefix.Length), out index) && index >= 0;
    }

    internal static bool IsTooltipAddon(string name, uint? depthLayer = null) =>
        depthLayer is >= TooltipDepthLayer
        || name is "ItemDetail" or "ActionDetail" or "Tooltip"
        || name.EndsWith("Detail", StringComparison.Ordinal)
        || name.EndsWith("Tooltip", StringComparison.Ordinal);

    internal static bool IsSpeechBubbleAddon(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var s = name.AsSpan();
        if (s[0] == '_') s = s[1..];
        return s.SequenceEqual("MiniTalk") || s.SequenceEqual("Balloon")
            || s.StartsWith("MiniTalk_", StringComparison.Ordinal) || s.StartsWith("Balloon_", StringComparison.Ordinal);
    }

    internal static bool ShouldScanSpeechBubbleOverHovered(uint bubbleDepthLayer, uint? hoveredDepthLayer, string? hoveredName = null) =>
        hoveredDepthLayer is null || bubbleDepthLayer >= hoveredDepthLayer.Value || string.Equals(hoveredName, "NamePlate", StringComparison.Ordinal);

    private static readonly HashSet<string> HudAddonNames = new(StringComparer.Ordinal)
    {
        "ScenarioTree", "_ToDoList", "_NaviMap", "_Exp", "_ParameterWidget", "_MainCommand", "_Money", "_BagWidget",
        "_Status", "_StatusCustom0", "_StatusCustom1", "_StatusCustom2", "_StatusCustom3", "_DTR", "ServerInfo", "MiniMap",
        "_LocationTitle", "_ActionBar", "_ActionCross", "_ActionDoubleCrossL", "_ActionDoubleCrossR",
        "_ActionContents", "_ActionContents2", "_PetHotBar", "_CastBar", "_Notification", "Notification",
        "_HudLayout", "HudLayout", "_FlyText", "_PopUpText", "_ScreenText",
        "ChatLog", "ChatLogPanel_0", "ChatLogPanel_1", "ChatLogPanel_2", "ChatLogPanel_3", "NowLoading", "FadeBack", "FadeMiddle", "EventFade",
        "NamePlate", "_TargetInfo", "_TargetInfoMainTarget", "_TargetInfoBuffDebuff", "_TargetInfoCastBar", "_FocusTargetInfo",
        "_PartyList", "_AllianceList1", "_AllianceList2", "_LimitBreak", "_EnemyList", "JobHud*",
    };

    public static bool IsHudAddon(string? name) =>
        !string.IsNullOrEmpty(name) && (HudAddonNames.Contains(name) || name.StartsWith("JobHud", StringComparison.Ordinal) || name.StartsWith("_ActionBar", StringComparison.Ordinal));

    /// <summary>Priority tier for controller auto-focus (0 = backlog, 1 = dialogue box, 2 = speech bubble, -1 = menu/HUD not eligible for auto-focus).</summary>
    public static int TextFocusPriority(string? addon) => addon switch
    {
        "Backlog" => 0,
        "Talk" or "TalkSubtitle" or "_BattleTalk" => 1,
        _ when IsSpeechBubbleAddon(addon) => 2,
        _ => -1,
    };
}
