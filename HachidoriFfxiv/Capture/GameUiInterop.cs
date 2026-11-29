using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Math;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Vector2 = System.Numerics.Vector2;

namespace HachidoriFfxiv.Capture;

/// <summary>Viewport-relative screen bounds of a visible dialogue body box (Talk, TalkSubtitle, or _BattleTalk).</summary>
internal readonly record struct DialogueBoxTarget(
    string Addon,
    LineSource Source,
    Vector2 Min,
    Vector2 Max,
    bool HasBgSample = false,
    Vector2 BgSampleMin = default,
    Vector2 BgSampleMax = default);

/// <summary>Snapshot of patch-sensitive FFXIV UI addon hooks for diagnostics.</summary>
internal readonly record struct UiInteropHealth(
    bool TalkVisible,
    bool TalkBodyResolved,
    bool TalkSpeakerResolved,
    bool ChatLogVisible,
    int ChatPanelCount,
    int SelectedChatTab,
    int SpeechBubbleAddonCount,
    string SpeechBubbleAddons);

/// <summary>
/// Centralizes all addon-specific <c>FFXIVClientStructs</c> reads and structural fallbacks
/// so patch-day UI layout changes are isolated to a single file.
/// </summary>
internal static unsafe class GameUiInterop
{
    /// <summary>
    /// Resolves <c>Talk</c>'s speaker and dialogue <see cref="AtkTextNode"/> pointers from its
    /// <see cref="AtkUldManager"/> without touching offset-named <c>AddonTalk</c> fields.
    /// </summary>
    internal static bool TryGetTalkNodes(AtkUnitBase* unit, out AtkTextNode* speaker, out AtkTextNode* body)
    {
        speaker = null;
        body = null;
        if (unit == null)
            return false;

        var manager = unit->UldManager;
        if (manager.NodeList == null || manager.NodeListCount == 0 || manager.NodeListCount > 512)
            return false;

        Span<TalkTextNodeCandidate> candidates = stackalloc TalkTextNodeCandidate[32];
        var nodes = stackalloc AtkTextNode*[32];
        var count = 0;

        for (var i = 0; i < manager.NodeListCount && count < 32; i++)
        {
            var node = manager.NodeList[i];
            if (node == null || node->Type != NodeType.Text)
                continue;
            var textNode = (AtkTextNode*)node;
            var flags = textNode->TextFlags;
            var hasText = !textNode->NodeText.AsSpan().IsEmpty;
            candidates[count] = new TalkTextNodeCandidate(
                Index: count,
                NodeId: node->NodeId,
                X: node->X,
                Y: node->Y,
                Width: node->Width,
                Height: node->Height,
                Visible: node->IsVisible(),
                MultiLine: (flags & TextFlags.MultiLine) != 0,
                WordWrap: (flags & TextFlags.WordWrap) != 0,
                HasText: hasText);
            nodes[count] = textNode;
            count++;
        }

        if (count == 0)
            return false;

        var (speakerIdx, bodyIdx) = GameUiHeuristics.SelectTalkNodeIndices(candidates[..count]);
        if (bodyIdx < 0)
            return false;

        body = nodes[bodyIdx];
        speaker = speakerIdx >= 0 ? nodes[speakerIdx] : null;
        return true;
    }

    /// <summary>
    /// Reads <c>TalkSubtitle</c>'s raw SeString bytes, preferring <c>AddonTalkSubtitle.SubtitleText</c>
    /// and falling back to visible <see cref="AtkTextNode"/>s if the struct field is empty.
    /// </summary>
    internal static ReadOnlySpan<byte> ReadTalkSubtitleRaw(AtkUnitBase* unit)
    {
        if (unit == null)
            return ReadOnlySpan<byte>.Empty;

        var subtitleSpan = ((AddonTalkSubtitle*)unit)->SubtitleText.AsSpan();
        if (!subtitleSpan.IsEmpty)
            return subtitleSpan;

        var manager = unit->UldManager;
        if (manager.NodeList == null || manager.NodeListCount > 512)
            return ReadOnlySpan<byte>.Empty;

        for (var i = 0; i < manager.NodeListCount; i++)
        {
            var node = manager.NodeList[i];
            if (node == null || node->Type != NodeType.Text || !node->IsVisible())
                continue;
            var span = ((AtkTextNode*)node)->NodeText.AsSpan();
            if (!span.IsEmpty)
                return span;
        }

        return ReadOnlySpan<byte>.Empty;
    }

    /// <summary>Zero-allocation null-terminated UTF-8 name slice for an <see cref="AtkUnitBase"/>.</summary>
    private static ReadOnlySpan<byte> UnitNameUtf8(AtkUnitBase* unit)
    {
        var raw = (ReadOnlySpan<byte>)unit->Name;
        var nul = raw.IndexOf((byte)0);
        return nul >= 0 ? raw[..nul] : raw;
    }

    private static bool TryParseChatPanelIndexUtf8(ReadOnlySpan<byte> name, out int index)
    {
        index = -1;
        ReadOnlySpan<byte> prefix = "ChatLogPanel_"u8;
        if (!name.StartsWith(prefix))
            return false;
        var digits = name[prefix.Length..];
        if (digits.IsEmpty)
            return false;
        var value = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[i] - (byte)'0';
            if ((uint)d > 9) return false;
            value = value * 10 + d;
        }
        index = value;
        return true;
    }

    private static bool IsSpeechBubbleAddonUtf8(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty)
            return false;
        return name.SequenceEqual("_MiniTalk"u8)
               || name.SequenceEqual("MiniTalk"u8)
               || name.SequenceEqual("_Balloon"u8)
               || name.SequenceEqual("Balloon"u8)
               || name.StartsWith("_MiniTalk_"u8)
               || name.StartsWith("MiniTalk_"u8)
               || name.StartsWith("_Balloon_"u8)
               || name.StartsWith("Balloon_"u8);
    }

    /// <summary>
    /// Discovers all loaded, visible <c>ChatLogPanel_*</c> addons dynamically from
    /// <see cref="RaptureAtkUnitManager.AllLoadedUnitsList"/> instead of assuming exactly 0..3.
    /// </summary>
    internal static List<(int PanelIndex, string Name, nint Address)> GetVisibleChatPanels()
    {
        var panels = new List<(int PanelIndex, string Name, nint Address)>(4);
        CollectVisibleChatPanels(panels);
        return panels;
    }

    internal static void CollectVisibleChatPanels(List<(int PanelIndex, string Name, nint Address)> panels)
    {
        panels.Clear();
        var stage = AtkStage.Instance();
        if (stage != null && stage->RaptureAtkUnitManager != null)
        {
            ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
            for (var i = 0; i < all.Count; i++)
            {
                var unit = all.Entries[i].Value;
                if (unit == null || !unit->IsVisible)
                    continue;
                // Check UTF-8 prefix before allocating a managed string (skips 95%+ of addons with 0 allocs).
                if (TryParseChatPanelIndexUtf8(UnitNameUtf8(unit), out var idx))
                    panels.Add((idx, unit->NameString, (nint)unit));
            }

            if (panels.Count > 0)
            {
                if (panels.Count > 1)
                    panels.Sort(static (a, b) => a.PanelIndex.CompareTo(b.PanelIndex));
                return;
            }
        }

        // Fallback if RaptureAtkUnitManager is unavailable.
        for (var i = 0; i < 4; i++)
        {
            var name = $"ChatLogPanel_{i}";
            var addon = DalamudServices.GameGui.GetAddonByName(name);
            if (!addon.IsNull && addon.IsVisible)
                panels.Add((i, name, addon.Address));
        }
    }

    /// <summary>
    /// Discovers visible overhead speech-bubble addons (such as <c>_MiniTalk</c> / <c>Balloon</c>)
    /// from <see cref="RaptureAtkUnitManager.AllLoadedUnitsList"/>. Also checks <see cref="AgentScreenLog"/>
    /// when a balloon slot is active so patch-renamed balloon addons remain discoverable.
    /// </summary>
    internal static List<(string Name, nint Address, uint DepthLayer)> GetVisibleSpeechBubbleAddons()
    {
        var addons = new List<(string Name, nint Address, uint DepthLayer)>(4);
        CollectVisibleSpeechBubbleAddons(addons);
        return addons;
    }

    internal static void CollectVisibleSpeechBubbleAddons(List<(string Name, nint Address, uint DepthLayer)> addons)
    {
        addons.Clear();
        uint activeScreenLogAddonId = 0;
        try
        {
            var screenLog = AgentScreenLog.Instance();
            if (screenLog != null && screenLog->AddonId != 0 && HasActiveBalloonSlot(screenLog))
                activeScreenLogAddonId = screenLog->AddonId;
        }
        catch
        {
            // Ignore if AgentScreenLog is unavailable during loading/transitions.
        }

        var stage = AtkStage.Instance();
        if (stage != null && stage->RaptureAtkUnitManager != null)
        {
            ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
            for (var i = 0; i < all.Count; i++)
            {
                var unit = all.Entries[i].Value;
                if (unit == null || !unit->IsVisible || unit->Alpha == 0)
                    continue;
                // Match UTF-8 name in-place before allocating managed strings (0 allocs when no bubbles visible!).
                if (IsSpeechBubbleAddonUtf8(UnitNameUtf8(unit))
                    || (activeScreenLogAddonId != 0 && unit->Id == activeScreenLogAddonId))
                {
                    var name = unit->NameString;
                    if (!string.IsNullOrEmpty(name))
                        addons.Add((name, (nint)unit, unit->DepthLayer));
                }
            }

            return;
        }

        // Fallback if RaptureAtkUnitManager is unavailable.
        foreach (var candidate in SpeechBubbleFallbackNames)
        {
            var addon = DalamudServices.GameGui.GetAddonByName(candidate);
            if (!addon.IsNull && addon.IsVisible)
            {
                var unit = (AtkUnitBase*)addon.Address;
                if (unit->Alpha > 0)
                    addons.Add((candidate, addon.Address, unit->DepthLayer));
            }
        }
    }

    private static readonly string[] SpeechBubbleFallbackNames = ["_MiniTalk", "MiniTalk", "_Balloon", "Balloon"];

    private static bool HasActiveBalloonSlot(AgentScreenLog* screenLog)
    {
        var slots = screenLog->BalloonSlots;
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].Id != 0 && slots[i].Available == 0)
                return true;
        }

        return false;
    }

    internal static bool IsTooltipAddon(AtkUnitBase* unit, string name) =>
        GameUiHeuristics.IsTooltipAddon(name, unit != null ? unit->DepthLayer : null);

    /// <summary>
    /// Collects viewport-relative screen bounds of visible dialogue text boxes (excluding speaker nameplates
    /// where separated) on <c>Framework.Update</c> so overlays never dereference game pointers on Draw.
    /// </summary>
    internal static void CollectVisibleDialogueBoxes(bool includeTalk, bool includeBattleTalk, List<DialogueBoxTarget> output)
    {
        output.Clear();
        if (includeTalk)
        {
            var talk = DalamudServices.GameGui.GetAddonByName("Talk");
            if (!talk.IsNull && talk.IsVisible
                && TryGetTalkBodyBounds((AtkUnitBase*)talk.Address, out var tMin, out var tMax, out var hasBg, out var bgMin, out var bgMax))
            {
                output.Add(new DialogueBoxTarget("Talk", LineSource.Talk, tMin, tMax, hasBg, bgMin, bgMax));
            }

            var subtitle = DalamudServices.GameGui.GetAddonByName("TalkSubtitle");
            if (!subtitle.IsNull && subtitle.IsVisible
                && TryGetTalkSubtitleBounds((AtkUnitBase*)subtitle.Address, out var sMin, out var sMax))
            {
                output.Add(new DialogueBoxTarget("TalkSubtitle", LineSource.Talk, sMin, sMax));
            }
        }

        if (includeBattleTalk)
        {
            var battle = DalamudServices.GameGui.GetAddonByName("_BattleTalk");
            if (!battle.IsNull && battle.IsVisible
                && TryGetBattleTalkBodyBounds((AtkUnitBase*)battle.Address, out var bMin, out var bMax))
            {
                output.Add(new DialogueBoxTarget("_BattleTalk", LineSource.BattleTalk, bMin, bMax));
            }
        }
    }

    private static bool TryGetTalkBodyBounds(
        AtkUnitBase* unit,
        out Vector2 min,
        out Vector2 max,
        out bool hasBgSample,
        out Vector2 bgSampleMin,
        out Vector2 bgSampleMax)
    {
        min = Vector2.Zero;
        max = Vector2.Zero;
        hasBgSample = false;
        bgSampleMin = Vector2.Zero;
        bgSampleMax = Vector2.Zero;
        if (!TryGetTalkNodes(unit, out _, out var body) || body == null || !body->IsVisible())
            return false;
        if (body->NodeText.AsSpan().IsEmpty)
            return false;

        Bounds bounds;
        body->GetBounds(&bounds);
        min = new Vector2(bounds.Pos1.X, bounds.Pos1.Y);
        max = new Vector2(bounds.Pos2.X, bounds.Pos2.Y);
        if (max.X <= min.X + 4f || max.Y <= min.Y + 4f)
            return false;

        // Sample a clean vertical strip of interior Talk background just to the left of the body
        // text (inside the box frame, below the speaker nameplate, away from the advance arrow),
        // so the frosted blur naturally matches the active UI theme (Parchment, Dark, Classic Blue, etc.).
        if (unit->RootNode != null)
        {
            Bounds rootBounds;
            unit->RootNode->GetBounds(&rootBounds);
            var leftMargin = min.X - rootBounds.Pos1.X;
            var boxHeight = max.Y - min.Y;
            if (leftMargin >= 24f && boxHeight >= 20f)
            {
                var sampleRight = min.X - 4f;
                var sampleLeft = MathF.Max(rootBounds.Pos1.X + leftMargin * 0.45f, sampleRight - 8f);
                if (sampleRight - sampleLeft >= 2f)
                {
                    var yPad = MathF.Min(8f, boxHeight * 0.2f);
                    bgSampleMin = new Vector2(sampleLeft, min.Y + yPad);
                    bgSampleMax = new Vector2(sampleRight, max.Y - yPad);
                    hasBgSample = bgSampleMax.Y > bgSampleMin.Y + 2f;
                }
            }
        }

        return true;
    }

    private static bool TryGetTalkSubtitleBounds(AtkUnitBase* unit, out Vector2 min, out Vector2 max)
    {
        min = new Vector2(float.MaxValue);
        max = new Vector2(float.MinValue);
        var manager = unit->UldManager;
        if (manager.NodeList == null || manager.NodeListCount > 512)
            return false;

        var found = false;
        for (var i = 0; i < manager.NodeListCount; i++)
        {
            var node = manager.NodeList[i];
            if (node == null || node->Type != NodeType.Text || !node->IsVisible())
                continue;
            var textNode = (AtkTextNode*)node;
            var raw = textNode->NodeText.AsSpan();
            if (raw.IsEmpty)
                continue;

            Bounds bounds;
            textNode->GetBounds(&bounds);
            var nMin = new Vector2(bounds.Pos1.X, bounds.Pos1.Y);
            var nMax = new Vector2(bounds.Pos2.X, bounds.Pos2.Y);
            if (nMax.X <= nMin.X + 4f || nMax.Y <= nMin.Y + 4f)
                continue;

            // Tighten floating subtitle bounds around actual drawn text when wider than needed,
            // so we blur only the subtitle rather than a wide transparent strip of the cutscene.
            if (textNode->Width > 0 && textNode->Height > 0 && TryMeasureTightSubtitle(textNode, raw, nMin, nMax, out var tightMin, out var tightMax))
            {
                nMin = tightMin;
                nMax = tightMax;
            }

            min = Vector2.Min(min, nMin);
            max = Vector2.Max(max, nMax);
            found = true;
        }

        return found && max.X > min.X + 4f && max.Y > min.Y + 4f;
    }

    private static bool TryMeasureTightSubtitle(AtkTextNode* node, ReadOnlySpan<byte> raw, Vector2 nodeMin, Vector2 nodeMax, out Vector2 min, out Vector2 max)
    {
        min = nodeMin;
        max = nodeMax;
        if (raw.Length > 4096)
            return false;

        Span<byte> nulTerm = raw.Length < 1024 ? stackalloc byte[raw.Length + 1] : new byte[raw.Length + 1];
        raw.CopyTo(nulTerm);
        nulTerm[^1] = 0;
        ushort drawW = 0, drawH = 0;
        fixed (byte* ptr = nulTerm)
            node->GetTextDrawSize(&drawW, &drawH, ptr);
        if (drawW == 0 || drawH == 0)
            return false;

        var scaleX = (nodeMax.X - nodeMin.X) / node->Width;
        var scaleY = (nodeMax.Y - nodeMin.Y) / node->Height;
        var scaledW = Math.Min(nodeMax.X - nodeMin.X, drawW * scaleX);
        var scaledH = Math.Min(nodeMax.Y - nodeMin.Y, drawH * scaleY);
        if (scaledW <= 4f || scaledH <= 4f)
            return false;

        var align = (int)node->AlignmentType;
        var hAlign = align % 3; // 0 = left, 1 = center, 2 = right
        var vAlign = align / 3; // 0 = top, 1 = middle, 2 = bottom

        var x0 = hAlign switch
        {
            1 => (nodeMin.X + nodeMax.X - scaledW) * 0.5f,
            2 => nodeMax.X - scaledW,
            _ => nodeMin.X,
        };
        var y0 = vAlign switch
        {
            1 => (nodeMin.Y + nodeMax.Y - scaledH) * 0.5f,
            2 => nodeMax.Y - scaledH,
            _ => nodeMin.Y,
        };

        min = new Vector2(Math.Max(nodeMin.X, x0), Math.Max(nodeMin.Y, y0));
        max = new Vector2(Math.Min(nodeMax.X, x0 + scaledW), Math.Min(nodeMax.Y, y0 + scaledH));
        return max.X > min.X + 4f && max.Y > min.Y + 4f;
    }

    private static bool TryGetBattleTalkBodyBounds(AtkUnitBase* unit, out Vector2 min, out Vector2 max)
    {
        min = Vector2.Zero;
        max = Vector2.Zero;
        var manager = unit->UldManager;
        if (manager.NodeList == null || manager.NodeListCount > 512)
            return false;

        AtkTextNode* best = null;
        var bestScore = -1f;
        var textCount = 0;

        for (var i = 0; i < manager.NodeListCount; i++)
        {
            var node = manager.NodeList[i];
            if (node == null || node->Type != NodeType.Text || !node->IsVisible())
                continue;
            var textNode = (AtkTextNode*)node;
            var raw = textNode->NodeText.AsSpan();
            if (raw.IsEmpty)
                continue;
            textCount++;

            // Prefer multi-line / wider / larger-area body node over the compact speaker nameplate.
            var area = (float)textNode->Width * textNode->Height;
            var multiBonus = (textNode->TextFlags & TextFlags.MultiLine) != 0 ? 100_000f : 0f;
            var score = multiBonus + area + raw.Length * 100f;
            if (score > bestScore)
            {
                bestScore = score;
                best = textNode;
            }
        }

        // Mirrors TextCapture.ReadTexts: a lone visible node is a speaker nameplate before body text populates.
        if (textCount < 2 || best == null)
            return false;

        Bounds bounds;
        best->GetBounds(&bounds);
        min = new Vector2(bounds.Pos1.X, bounds.Pos1.Y);
        max = new Vector2(bounds.Pos2.X, bounds.Pos2.Y);
        return max.X > min.X + 4f && max.Y > min.Y + 4f;
    }

    /// <summary>Captures a one-shot health summary of live game UI hooks for <c>/hachidori diag</c>.</summary>
    internal static UiInteropHealth InspectHealth()
    {
        var talkVisible = false;
        var talkBodyResolved = false;
        var talkSpeakerResolved = false;
        var talk = DalamudServices.GameGui.GetAddonByName("Talk");
        if (!talk.IsNull && talk.IsVisible)
        {
            talkVisible = true;
            if (TryGetTalkNodes((AtkUnitBase*)talk.Address, out var speaker, out var body))
            {
                talkBodyResolved = body != null;
                talkSpeakerResolved = speaker != null;
            }
        }

        var chatLog = DalamudServices.GameGui.GetAddonByName("ChatLog");
        var chatLogVisible = !chatLog.IsNull && chatLog.IsVisible;
        var selectedTab = chatLogVisible ? ((AddonChatLog*)chatLog.Address)->TabIndex : -1;
        var panelCount = GetVisibleChatPanels().Count;
        var bubbles = GetVisibleSpeechBubbleAddons();
        var bubbleNames = bubbles.Count == 0
            ? string.Empty
            : string.Join(", ", bubbles.ConvertAll(b => b.Name));

        return new UiInteropHealth(
            TalkVisible: talkVisible,
            TalkBodyResolved: talkBodyResolved,
            TalkSpeakerResolved: talkSpeakerResolved,
            ChatLogVisible: chatLogVisible,
            ChatPanelCount: panelCount,
            SelectedChatTab: selectedTab,
            SpeechBubbleAddonCount: bubbles.Count,
            SpeechBubbleAddons: bubbleNames);
    }
}
