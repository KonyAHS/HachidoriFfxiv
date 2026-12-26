using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Math;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Vector2 = System.Numerics.Vector2;

namespace HachidoriFfxiv.Capture;

internal readonly record struct DialogueBoxTarget(string Addon, LineSource Source, Vector2 Min, Vector2 Max, bool HasBgSample = false, Vector2 BgSampleMin = default, Vector2 BgSampleMax = default);
internal readonly record struct UiInteropHealth(bool TalkVisible, bool TalkBodyResolved, bool TalkSpeakerResolved, bool ChatLogVisible, int ChatPanelCount, int SelectedChatTab, int SpeechBubbleAddonCount, string SpeechBubbleAddons);

/// <summary>Centralizes addon-specific FFXIVClientStructs reads and structural fallbacks.</summary>
internal static unsafe class GameUiInterop
{
    private readonly record struct SubtitleMeasureKey(nint Node, ushort Width, ushort Height, byte FontSize, byte AlignmentType, int RawLength, ulong RawHash);
    private static readonly string[] SpeechBubbleFallbackNames = ["_MiniTalk", "MiniTalk", "_Balloon", "Balloon"];
    private static readonly string[] ChatPanelNames = ["ChatLogPanel_0", "ChatLogPanel_1", "ChatLogPanel_2", "ChatLogPanel_3"];
    private static SubtitleMeasureKey lastSubtitleKey;
    private static Vector2 lastSubtitleDrawSize;
    private static bool hasLastSubtitleMeasure;

    internal static bool IsGameUiHidden()
    {
        if (DalamudServices.GameGui.GameUiHidden) return true;
        var stage = AtkStage.Instance();
        return stage != null && stage->RaptureAtkUnitManager != null
            && (stage->RaptureAtkUnitManager->AtkUnitManager.Flags & AtkUnitManagerFlags.UiHidden) != 0;
    }

    internal static bool IsAddonVisible(AtkUnitBase* unit) => IsAddonVisible(unit, IsGameUiHidden());

    internal static bool IsAddonVisible(AtkUnitBase* unit, bool gameUiHidden)
    {
        if (unit == null) return false;
        var root = unit->RootNode;
        var rootVisible = root == null || (root->IsVisible() && !root->IsDrawDisabled && root->Color.A != 0);
        return GameUiHeuristics.IsAddonEffectivelyVisible(
            new AddonVisibilitySnapshot(
                IsShowState: unit->IsVisible,
                IsHideState: (unit->VisibilityState & AtkUnitBaseVisibilityState.Hide) != 0,
                VisibilityFlags: unit->VisibilityFlags,
                Alpha: unit->Alpha,
                UiFlagsHideCount: unit->UiFlagsHideCount,
                NodeListCount: unit->UldManager.NodeList != null ? unit->UldManager.NodeListCount : 0,
                RootVisible: rootVisible,
                IgnoreUiDisplayMode: unit->IgnoreUIDisplayMode),
            gameUiHidden);
    }

    internal static bool TryGetNodeBounds(AtkResNode* node, out Vector2 min, out Vector2 max, float minSize = 0f)
    {
        Bounds b; node->GetBounds(&b);
        (min, max) = (new Vector2(b.Pos1.X, b.Pos1.Y), new Vector2(b.Pos2.X, b.Pos2.Y));
        return max.X > min.X + minSize && max.Y > min.Y + minSize;
    }

    internal static Vector2 MeasureTextUtf8(AtkTextNode* node, ReadOnlySpan<byte> text)
    {
        Span<byte> bytes = text.Length < 1024 ? stackalloc byte[text.Length + 1] : new byte[text.Length + 1];
        text.CopyTo(bytes); bytes[^1] = 0;
        ushort w = 0, h = 0;
        fixed (byte* ptr = bytes) node->GetTextDrawSize(&w, &h, ptr);
        return new Vector2(w, h);
    }

    internal static Vector2 MeasureTextUtf16(AtkTextNode* node, ReadOnlySpan<char> text)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        Span<byte> bytes = maxBytes < 1024 ? stackalloc byte[maxBytes + 1] : new byte[maxBytes + 1];
        bytes[Encoding.UTF8.GetBytes(text, bytes)] = 0;
        ushort w = 0, h = 0;
        fixed (byte* ptr = bytes) node->GetTextDrawSize(&w, &h, ptr);
        return new Vector2(w, h);
    }

    internal static bool TryGetTalkNodes(AtkUnitBase* unit, out AtkTextNode* speaker, out AtkTextNode* body)
    {
        speaker = body = null;
        if (unit == null) return false;
        var manager = unit->UldManager;
        if (manager.NodeList == null || manager.NodeListCount == 0 || manager.NodeListCount > 512) return false;

        Span<TalkTextNodeCandidate> candidates = stackalloc TalkTextNodeCandidate[32];
        var nodes = stackalloc AtkTextNode*[32];
        var count = 0;
        for (var i = 0; i < manager.NodeListCount && count < 32; i++)
        {
            var node = manager.NodeList[i];
            if (node == null || node->Type != NodeType.Text) continue;
            var tn = (AtkTextNode*)node;
            candidates[count] = new TalkTextNodeCandidate(count, node->NodeId, node->X, node->Y, node->Width, node->Height, node->IsVisible(), (tn->TextFlags & TextFlags.MultiLine) != 0, (tn->TextFlags & TextFlags.WordWrap) != 0, !tn->NodeText.AsSpan().IsEmpty);
            nodes[count++] = tn;
        }
        if (count == 0) return false;
        var (speakerIdx, bodyIdx) = GameUiHeuristics.SelectTalkNodeIndices(candidates[..count]);
        if (bodyIdx < 0) return false;
        body = nodes[bodyIdx]; speaker = speakerIdx >= 0 ? nodes[speakerIdx] : null;
        return true;
    }

    internal static ReadOnlySpan<byte> ReadTalkSubtitleRaw(AtkUnitBase* unit)
    {
        if (unit == null) return ReadOnlySpan<byte>.Empty;
        var sub = ((AddonTalkSubtitle*)unit)->SubtitleText.AsSpan();
        if (!sub.IsEmpty) return sub;
        var m = unit->UldManager;
        if (m.NodeList == null || m.NodeListCount > 512) return ReadOnlySpan<byte>.Empty;
        for (var i = 0; i < m.NodeListCount; i++)
            if (m.NodeList[i] is var n && n != null && n->Type == NodeType.Text && n->IsVisible() && !((AtkTextNode*)n)->NodeText.AsSpan().IsEmpty) return ((AtkTextNode*)n)->NodeText.AsSpan();
        return ReadOnlySpan<byte>.Empty;
    }

    internal static ReadOnlySpan<byte> UnitNameUtf8(AtkUnitBase* unit) { var raw = (ReadOnlySpan<byte>)unit->Name; var nul = raw.IndexOf((byte)0); return nul >= 0 ? raw[..nul] : raw; }

    internal static string ReadUnitNameCached(AtkUnitBase* unit, ref nint cachedPtr, ref string cachedName)
    {
        var utf8 = UnitNameUtf8(unit);
        if (utf8.IsEmpty) { cachedPtr = 0; cachedName = string.Empty; return string.Empty; }
        if ((nint)unit == cachedPtr && cachedName.Length == utf8.Length)
        {
            var match = true;
            for (var i = 0; i < utf8.Length; i++)
                if (utf8[i] >= 0x80 || cachedName[i] != (char)utf8[i]) { match = false; break; }
            if (match) return cachedName;
        }
        cachedPtr = (nint)unit;
        return cachedName = unit->NameString;
    }

    private static bool TryParseChatPanelIndexUtf8(ReadOnlySpan<byte> name, out int index)
    {
        index = -1;
        ReadOnlySpan<byte> prefix = "ChatLogPanel_"u8;
        if (!name.StartsWith(prefix) || name.Length == prefix.Length) return false;
        var value = 0;
        foreach (var b in name[prefix.Length..]) { var d = b - (byte)'0'; if ((uint)d > 9) return false; value = value * 10 + d; }
        index = value;
        return true;
    }

    private static bool IsSpeechBubbleAddonUtf8(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty) return false;
        if (name[0] == (byte)'_') name = name[1..];
        return name.SequenceEqual("MiniTalk"u8) || name.SequenceEqual("Balloon"u8) || name.StartsWith("MiniTalk_"u8) || name.StartsWith("Balloon_"u8);
    }

    internal static List<(int PanelIndex, string Name, nint Address)> GetVisibleChatPanels() { var p = new List<(int, string, nint)>(4); CollectVisibleChatPanels(p); return p; }

    internal static void CollectVisibleChatPanels(List<(int PanelIndex, string Name, nint Address)> panels)
    {
        panels.Clear();
        var uiHidden = IsGameUiHidden();
        var stage = AtkStage.Instance();
        if (stage != null && stage->RaptureAtkUnitManager != null)
        {
            ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
            for (var i = 0; i < all.Count; i++)
                if (all.Entries[i].Value is var u && IsAddonVisible(u, uiHidden) && TryParseChatPanelIndexUtf8(UnitNameUtf8(u), out var idx))
                    panels.Add((idx, (uint)idx < (uint)ChatPanelNames.Length ? ChatPanelNames[idx] : u->NameString, (nint)u));
            if (panels.Count > 0) { if (panels.Count > 1) panels.Sort(static (a, b) => a.PanelIndex.CompareTo(b.PanelIndex)); return; }
        }
        for (var i = 0; i < ChatPanelNames.Length; i++)
            if (DalamudServices.GameGui.GetAddonByName(ChatPanelNames[i]) is { IsNull: false } addon && IsAddonVisible((AtkUnitBase*)addon.Address, uiHidden))
                panels.Add((i, ChatPanelNames[i], addon.Address));
    }

    internal static List<(string Name, nint Address, uint DepthLayer)> GetVisibleSpeechBubbleAddons() { var a = new List<(string, nint, uint)>(4); CollectVisibleSpeechBubbleAddons(a); return a; }

    internal static void CollectVisibleSpeechBubbleAddons(List<(string Name, nint Address, uint DepthLayer)> addons)
    {
        addons.Clear();
        var uiHidden = IsGameUiHidden();
        uint activeScreenLogAddonId = 0;
        try
        {
            var sl = AgentScreenLog.Instance();
            if (sl != null && sl->AddonId != 0)
                for (var i = 0; i < sl->BalloonSlots.Length; i++) if (sl->BalloonSlots[i].Id != 0 && sl->BalloonSlots[i].Available == 0) { activeScreenLogAddonId = sl->AddonId; break; }
        }
        catch { }

        var stage = AtkStage.Instance();
        if (stage != null && stage->RaptureAtkUnitManager != null)
        {
            ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
            for (var i = 0; i < all.Count; i++)
            {
                var u = all.Entries[i].Value;
                if (IsAddonVisible(u, uiHidden) && (IsSpeechBubbleAddonUtf8(UnitNameUtf8(u)) || (activeScreenLogAddonId != 0 && u->Id == activeScreenLogAddonId)) && u->NameString is { Length: > 0 } n)
                    addons.Add((n, (nint)u, u->DepthLayer));
            }
            return;
        }
        foreach (var c in SpeechBubbleFallbackNames)
            if (DalamudServices.GameGui.GetAddonByName(c) is { IsNull: false } a && IsAddonVisible((AtkUnitBase*)a.Address, uiHidden))
                addons.Add((c, a.Address, ((AtkUnitBase*)a.Address)->DepthLayer));
    }

    internal static bool IsTooltipAddon(AtkUnitBase* unit, string name) => GameUiHeuristics.IsTooltipAddon(name, unit != null ? unit->DepthLayer : null);

    internal static void CollectVisibleDialogueBoxes(bool includeTalk, bool includeBattleTalk, List<DialogueBoxTarget> output)
    {
        output.Clear();
        var uiHidden = IsGameUiHidden();
        if (includeTalk)
        {
            if (DalamudServices.GameGui.GetAddonByName("Talk") is { IsNull: false } talk && IsAddonVisible((AtkUnitBase*)talk.Address, uiHidden) && TryGetTalkBodyBounds((AtkUnitBase*)talk.Address, out var tMin, out var tMax, out var hasBg, out var bgMin, out var bgMax))
                output.Add(new("Talk", LineSource.Talk, tMin, tMax, hasBg, bgMin, bgMax));
            if (DalamudServices.GameGui.GetAddonByName("TalkSubtitle") is { IsNull: false } sub && IsAddonVisible((AtkUnitBase*)sub.Address, uiHidden) && TryGetTalkSubtitleBounds((AtkUnitBase*)sub.Address, out var sMin, out var sMax))
                output.Add(new("TalkSubtitle", LineSource.Talk, sMin, sMax));
        }
        if (includeBattleTalk && DalamudServices.GameGui.GetAddonByName("_BattleTalk") is { IsNull: false } battle && IsAddonVisible((AtkUnitBase*)battle.Address, uiHidden) && TryGetBattleTalkBodyBounds((AtkUnitBase*)battle.Address, out var bMin, out var bMax))
            output.Add(new("_BattleTalk", LineSource.BattleTalk, bMin, bMax));
    }

    private static bool TryGetTalkBodyBounds(AtkUnitBase* unit, out Vector2 min, out Vector2 max, out bool hasBgSample, out Vector2 bgSampleMin, out Vector2 bgSampleMax)
    {
        (min, max, hasBgSample, bgSampleMin, bgSampleMax) = (Vector2.Zero, Vector2.Zero, false, Vector2.Zero, Vector2.Zero);
        if (!TryGetTalkNodes(unit, out _, out var body) || body == null || !body->IsVisible() || body->NodeText.AsSpan().IsEmpty || !TryGetNodeBounds((AtkResNode*)body, out min, out max, 4f)) return false;
        if (unit->RootNode != null && TryGetNodeBounds(unit->RootNode, out var rootMin, out _))
        {
            float leftMargin = min.X - rootMin.X, boxHeight = max.Y - min.Y;
            if (leftMargin >= 24f && boxHeight >= 20f)
            {
                float sampleRight = min.X - 4f, sampleLeft = MathF.Max(rootMin.X + leftMargin * 0.45f, sampleRight - 8f);
                if (sampleRight - sampleLeft >= 2f)
                {
                    var yPad = MathF.Min(8f, boxHeight * 0.2f);
                    (bgSampleMin, bgSampleMax) = (new Vector2(sampleLeft, min.Y + yPad), new Vector2(sampleRight, max.Y - yPad));
                    hasBgSample = bgSampleMax.Y > bgSampleMin.Y + 2f;
                }
            }
        }
        return true;
    }

    private static bool TryGetTalkSubtitleBounds(AtkUnitBase* unit, out Vector2 min, out Vector2 max)
    {
        (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        var m = unit->UldManager;
        if (m.NodeList == null || m.NodeListCount > 512) return false;
        var found = false;
        for (var i = 0; i < m.NodeListCount; i++)
        {
            var n = m.NodeList[i];
            if (n == null || n->Type != NodeType.Text || !n->IsVisible()) continue;
            var tn = (AtkTextNode*)n;
            var raw = tn->NodeText.AsSpan();
            if (raw.IsEmpty || !TryGetNodeBounds(n, out var nMin, out var nMax, 4f)) continue;
            if (tn->Width > 0 && tn->Height > 0 && TryMeasureTightSubtitle(tn, raw, nMin, nMax, out var tMin, out var tMax)) (nMin, nMax) = (tMin, tMax);
            (min, max, found) = (Vector2.Min(min, nMin), Vector2.Max(max, nMax), true);
        }
        return found && max.X > min.X + 4f && max.Y > min.Y + 4f;
    }

    private static bool TryMeasureTightSubtitle(AtkTextNode* node, ReadOnlySpan<byte> raw, Vector2 nodeMin, Vector2 nodeMax, out Vector2 min, out Vector2 max)
    {
        (min, max) = (nodeMin, nodeMax);
        if (raw.Length > 4096) return false;
        ulong h = 14695981039346656037UL;
        for (var i = 0; i < raw.Length; i++) h = (h ^ raw[i]) * 1099511628211UL;
        var key = new SubtitleMeasureKey((nint)node, node->Width, node->Height, node->FontSize, node->AlignmentFontType, raw.Length, h);
        Vector2 drawSize;
        if (hasLastSubtitleMeasure && key == lastSubtitleKey) drawSize = lastSubtitleDrawSize;
        else
        {
            drawSize = MeasureTextUtf8(node, raw);
            (lastSubtitleKey, lastSubtitleDrawSize, hasLastSubtitleMeasure) = (key, drawSize, true);
        }
        if (drawSize.X <= 0 || drawSize.Y <= 0) return false;
        float scaledW = Math.Min(nodeMax.X - nodeMin.X, drawSize.X * (nodeMax.X - nodeMin.X) / node->Width), scaledH = Math.Min(nodeMax.Y - nodeMin.Y, drawSize.Y * (nodeMax.Y - nodeMin.Y) / node->Height);
        if (scaledW <= 4f || scaledH <= 4f) return false;
        var align = (int)node->AlignmentType;
        float x0 = (align % 3) switch { 1 => (nodeMin.X + nodeMax.X - scaledW) * 0.5f, 2 => nodeMax.X - scaledW, _ => nodeMin.X }, y0 = (align / 3) switch { 1 => (nodeMin.Y + nodeMax.Y - scaledH) * 0.5f, 2 => nodeMax.Y - scaledH, _ => nodeMin.Y };
        (min, max) = (new Vector2(Math.Max(nodeMin.X, x0), Math.Max(nodeMin.Y, y0)), new Vector2(Math.Min(nodeMax.X, x0 + scaledW), Math.Min(nodeMax.Y, y0 + scaledH)));
        return max.X > min.X + 4f && max.Y > min.Y + 4f;
    }

    private static bool TryGetBattleTalkBodyBounds(AtkUnitBase* unit, out Vector2 min, out Vector2 max)
    {
        (min, max) = (Vector2.Zero, Vector2.Zero);
        var m = unit->UldManager;
        if (m.NodeList == null || m.NodeListCount > 512) return false;
        AtkTextNode* best = null;
        float bestScore = -1f; int textCount = 0;
        for (var i = 0; i < m.NodeListCount; i++)
        {
            var n = m.NodeList[i];
            if (n == null || n->Type != NodeType.Text || !n->IsVisible()) continue;
            var tn = (AtkTextNode*)n;
            var raw = tn->NodeText.AsSpan();
            if (raw.IsEmpty) continue;
            textCount++;
            var score = ((tn->TextFlags & TextFlags.MultiLine) != 0 ? 100_000f : 0f) + (float)tn->Width * tn->Height + raw.Length * 100f;
            if (score > bestScore) { bestScore = score; best = tn; }
        }
        return textCount >= 2 && best != null && TryGetNodeBounds((AtkResNode*)best, out min, out max, 4f);
    }

    internal static UiInteropHealth InspectHealth()
    {
        var uiHidden = IsGameUiHidden();
        var talk = DalamudServices.GameGui.GetAddonByName("Talk");
        bool talkVisible = !talk.IsNull && IsAddonVisible((AtkUnitBase*)talk.Address, uiHidden), talkBody = false, talkSpeaker = false;
        if (talkVisible && TryGetTalkNodes((AtkUnitBase*)talk.Address, out var speaker, out var body)) (talkBody, talkSpeaker) = (body != null, speaker != null);
        var chatLog = DalamudServices.GameGui.GetAddonByName("ChatLog");
        var chatLogVisible = !chatLog.IsNull && IsAddonVisible((AtkUnitBase*)chatLog.Address, uiHidden);
        var bubbles = GetVisibleSpeechBubbleAddons();
        return new(talkVisible, talkBody, talkSpeaker, chatLogVisible, GetVisibleChatPanels().Count, chatLogVisible ? ((AddonChatLog*)chatLog.Address)->TabIndex : -1, bubbles.Count, bubbles.Count == 0 ? string.Empty : string.Join(", ", bubbles.ConvertAll(b => b.Name)));
    }
}
