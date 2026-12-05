namespace HachidoriFfxiv.Capture;

internal readonly record struct TalkTextNodeCandidate(
    int Index, uint NodeId, float X, float Y, ushort Width, ushort Height,
    bool Visible, bool MultiLine, bool WordWrap, bool HasText);

/// <summary>Pure, ClientStructs-free UI classification and node-selection heuristics.</summary>
internal static class GameUiHeuristics
{
    internal const uint TooltipDepthLayer = 9;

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
}
