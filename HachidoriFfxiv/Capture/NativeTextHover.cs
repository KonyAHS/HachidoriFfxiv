using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using Vector2 = System.Numerics.Vector2;

namespace HachidoriFfxiv.Capture;

/// <summary>Narrow sink implemented by the popup UI so native hover never depends on UI types.</summary>
public interface INativeHoverSink
{
    bool ContainsMouse(Vector2 mouse);
    (int Start, int End)? HighlightFor(RichBlock block, int depth);
    void Report(TextHit? hit, int depth, Func<RichBlock, int, ScanContext>? context = null, bool keepPrevious = true);
}

/// <summary>Invisible, click-through hover targets over native FFXIV text. Native reads happen on Framework.Update; Draw only consumes managed snapshots.</summary>
public sealed unsafe class NativeTextHover : IDisposable
{
    private sealed record Part(RichBlock Block, NativeTextLayout Layout);
    private readonly record struct TextStyle(ushort Width, ushort Height, byte FontSize, byte AlignmentFontType, byte LineSpacing, byte CharSpacing, TextFlags Flags, bool ChatBottomAligned, int ChatClipTop, int ChatClipHeight);
    private sealed class Cached(TextStyle style, byte[] raw, Part[] parts, long lastSeenTicks)
    {
        public TextStyle Style { get; } = style;
        public byte[] Raw { get; } = raw;
        public Part[] Parts { get; } = parts;
        public long LastSeenTicks = lastSeenTicks;
    }
    private sealed record Region(string Addon, Part Text, Vector2 Min, Vector2 Max, Vector2 ClipMin, Vector2 ClipMax, Vector2 Scale, bool Body = false);
    private sealed class ChatScrollState { public bool WasBottom = true; public uint LastTotalLines, LastFirstVisible; public DateTime NewMessageGraceUntilUtc; }

    public sealed record TextTarget(string Addon, RichBlock Block, IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)> Cells, Func<RichBlock, int, ScanContext> Context, bool Body = false);
    public sealed record FrozenRegion(string Addon, bool IsTooltip, int DrawOrder, RichBlock Block, NativeTextLayout Layout, Vector2 Min, Vector2 Max, Vector2 ClipMin, Vector2 ClipMax, Vector2 Scale);

    private static readonly string[] DialogueAddons = ["Talk", "_BattleTalk"];
    private static readonly long CacheTtlTicks = Stopwatch.Frequency * 10;
    private const int MaxCacheEntries = 192;

    private readonly Configuration config;
    private readonly Dictionary<nint, Cached> cache = new();
    private readonly Dictionary<nint, ChatScrollState> chatScroll = new();
    private readonly Dictionary<string, Func<RichBlock, int, ScanContext>> contextFactories = new(StringComparer.Ordinal);
    private readonly List<Region> frameRegions = new();
    private readonly HashSet<nint> frameVisited = new(), frameSeen = new();
    private readonly List<nint> staleKeys = new();
    private readonly List<(int PanelIndex, string Name, nint Address)> frameChatPanels = new(4);
    private readonly List<(string Name, nint Address, uint DepthLayer)> frameBubbles = new(4);
    private Region[] regions = [];
    private Vector2 lastMouse = new(-10000);
    private Vector2 lastViewportSize;
    private Vector2 frameScreenSize;
    private bool frameUiHidden;
    private DateTime lastError, lastChatProbe;
    private Action<FrozenRegion[]>? pendingFreezeCallback;
    private AtkTextNode* bodyNode;
    private nint cachedHoveredPtr, cachedFocusedPtr;
    private string cachedHoveredName = string.Empty, cachedFocusedName = string.Empty;
    private long frameTicks;
    private bool controllerScan;

    public event Action<IReadOnlyList<string>>? ChatLinesChanged;
    public Func<string, bool>? SuppressAddonHover { get; set; }
    public Func<string, IReadOnlyList<TextHighlightSpan>>? MiningHighlights { get; set; }
    public Func<bool>? MiningHighlightsActive { get; set; }
    public bool HasControllerScanSnapshot { get; private set; }
    public string? LastError { get; private set; }
    public int RegionCount => regions.Length;
    public int LayoutCacheCount => cache.Count;
    public int ChatScrollStateCount => chatScroll.Count;
    public bool SubtitleVisible { get; private set; }
    public string LastHoveredAddon { get; private set; } = string.Empty;
    public string FocusedAddonName { get; private set; } = string.Empty;
    public bool ControllerScan { get => controllerScan; set { if (controllerScan != value) { controllerScan = value; HasControllerScanSnapshot = false; } } }

    public NativeTextHover(Configuration config) { this.config = config; DalamudServices.Framework.Update += Update; }
    public void RequestFreezeSnapshot(Action<FrozenRegion[]> onCaptured) => pendingFreezeCallback = onCaptured;

    public FrozenRegion[] CaptureFreezeSnapshotNow()
    {
        try { return CaptureAllVisibleSnapshot(); }
        catch (Exception ex) { DiagnosticLog.Write("freeze-frame", $"Snapshot capture failed: {ex.Message}"); return []; }
    }

    private void Update(IFramework framework)
    {
        var started = DiagnosticLog.Now();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        try
        {
            if (pendingFreezeCallback is { } freezeCb)
            {
                pendingFreezeCallback = null;
                try { var fStart = DiagnosticLog.Now(); var snap = CaptureAllVisibleSnapshot(); PerfTelemetry.RecordOp("freeze.snapshot", PerfTelemetry.ElapsedMs(fStart), ok: true); freezeCb(snap); }
                catch (Exception ex) { DiagnosticLog.Write("freeze-frame", $"Snapshot capture failed: {ex.Message}"); freezeCb([]); }
            }

            var highlightActive = config.MiningHighlightEnabled && MiningHighlights is not null && (MiningHighlightsActive?.Invoke() ?? true);
            if (!config.NativeTextHover && !ControllerScan && !highlightActive)
            {
                (SubtitleVisible, HasControllerScanSnapshot, LastHoveredAddon, FocusedAddonName, regions) = (false, false, string.Empty, string.Empty, []);
                cache.Clear();
                return;
            }

            frameRegions.Clear(); frameVisited.Clear(); frameSeen.Clear();
            frameTicks = started;
            try
            {
                var stage = AtkStage.Instance();
                frameUiHidden = GameUiInterop.IsGameUiHidden();
                frameScreenSize = ResolveScreenSize(stage);
                var subtitle = DalamudServices.GameGui.GetAddonByName("TalkSubtitle");
                var subtitleVisible = config.CaptureTalk && !subtitle.IsNull && GameUiInterop.IsAddonVisible((AtkUnitBase*)subtitle.Address, frameUiHidden);
                if (subtitleVisible != SubtitleVisible) DiagnosticLog.Write("capture", $"Floating subtitle visible={subtitleVisible}");
                SubtitleVisible = subtitleVisible;
                if (subtitleVisible) ReadAddon((AtkUnitBase*)subtitle.Address, "TalkSubtitle", frameRegions, frameVisited, frameSeen, ControllerScan || highlightActive);

                var hovered = stage == null || stage->AtkCollisionManager == null ? null : stage->AtkCollisionManager->IntersectingAddon;
                if (ControllerScan)
                {
                    var focused = stage != null && stage->RaptureAtkUnitManager != null ? stage->RaptureAtkUnitManager->FocusedAddon : null;
                    FocusedAddonName = GameUiInterop.IsAddonVisible(focused, frameUiHidden) ? GameUiInterop.ReadUnitNameCached(focused, ref cachedFocusedPtr, ref cachedFocusedName) : string.Empty;
                    ScanDialogueAddons(frameRegions, frameVisited, frameSeen, ignoreMouse: true);
                    if (frameRegions.Count == 0 && stage != null && stage->RaptureAtkUnitManager != null)
                    {
                        ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
                        for (var i = (int)all.Count - 1; i >= 0; i--)
                        {
                            var unit = all.Entries[i].Value;
                            if (!GameUiInterop.IsAddonVisible(unit, frameUiHidden)) continue;
                            var name = unit->NameString;
                            if (!string.IsNullOrEmpty(name) && !IsChat(name) && name != "TalkSubtitle" && Allowed(name)) ReadAddon(unit, name, frameRegions, frameVisited, frameSeen, ignoreMouse: true);
                        }
                        ReadChat(null, frameRegions, frameVisited, frameSeen, ignoreMouse: true);
                    }
                }
                else if (highlightActive)
                {
                    ScanDialogueAddons(frameRegions, frameVisited, frameSeen, ignoreMouse: true);
                    string? hoveredName = null;
                    uint? hoveredDepth = null;
                    if (GameUiInterop.IsAddonVisible(hovered, frameUiHidden))
                    {
                        hoveredName = LastHoveredAddon = GameUiInterop.ReadUnitNameCached(hovered, ref cachedHoveredPtr, ref cachedHoveredName);
                        hoveredDepth = hovered->DepthLayer;
                        if (IsChat(hoveredName)) ReadChat(hovered, frameRegions, frameVisited, frameSeen, ignoreMouse: config.MiningHighlightChat, forceAllow: config.MiningHighlightChat);
                        else if (hoveredName != "TalkSubtitle" && (Allowed(hoveredName) || (config.MiningHighlightMenus && !GameUiHeuristics.IsHudAddon(hoveredName))))
                            ReadAddon(hovered, hoveredName, frameRegions, frameVisited, frameSeen, ignoreMouse: config.MiningHighlightMenus);
                    }
                    else LastHoveredAddon = string.Empty;

                    ReadSpeechBubbles(hoveredDepth, hoveredName, frameRegions, frameVisited, frameSeen, ignoreMouse: true);
                    if (config.MiningHighlightMenus && stage != null && stage->RaptureAtkUnitManager != null)
                    {
                        ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
                        for (var i = (int)all.Count - 1; i >= 0; i--)
                        {
                            var unit = all.Entries[i].Value;
                            if (!GameUiInterop.IsAddonVisible(unit, frameUiHidden)) continue;
                            var name = unit->NameString;
                            if (string.IsNullOrEmpty(name) || IsChat(name) || name is "Talk" or "TalkSubtitle" or "_BattleTalk"
                                || GameUiHeuristics.IsHudAddon(name) || GameUiHeuristics.IsSpeechBubbleAddon(name)) continue;
                            ReadAddon(unit, name, frameRegions, frameVisited, frameSeen, ignoreMouse: true);
                        }
                    }
                    if (config.MiningHighlightChat && config.CaptureChat) ReadChat(null, frameRegions, frameVisited, frameSeen, ignoreMouse: true, forceAllow: true);
                    else if (hovered == null) ReadChat(null, frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                }
                else if (GameUiInterop.IsAddonVisible(hovered, frameUiHidden))
                {
                    var name = LastHoveredAddon = GameUiInterop.ReadUnitNameCached(hovered, ref cachedHoveredPtr, ref cachedHoveredName);
                    if (IsChat(name)) ReadChat(hovered, frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                    else if (Allowed(name) && name != "TalkSubtitle") ReadAddon(hovered, name, frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                    ReadSpeechBubbles(hovered->DepthLayer, name, frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                }
                else
                {
                    LastHoveredAddon = string.Empty;
                    ScanDialogueAddons(frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                    ReadSpeechBubbles(null, null, frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                    ReadChat(null, frameRegions, frameVisited, frameSeen, ignoreMouse: false);
                }

                if (frameRegions.Count > 1) frameRegions.Sort(static (a, b) => Area(a.Min, a.Max).CompareTo(Area(b.Min, b.Max)));
                if (!RegionsUnchanged(regions, frameRegions))
                    regions = frameRegions.Count == 0 ? [] : frameRegions.ToArray();
                HasControllerScanSnapshot = ControllerScan;
                PruneLayoutCache(started);
                LastError = null;
            }
            catch (Exception ex)
            {
                regions = []; cache.Clear(); LastError = ex.Message;
                if ((DateTime.UtcNow - lastError).TotalSeconds > 10) { lastError = DateTime.UtcNow; DiagnosticLog.Fault("native-hover", ex, "Native text hover skipped a frame"); }
            }
        }
        finally { PerfTelemetry.RecordUpdate("nativeHover.update", PerfTelemetry.ElapsedMs(started), GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2); }
    }

    private Vector2 ResolveScreenSize(AtkStage* stage)
    {
        if (stage != null && stage->RaptureAtkUnitManager != null)
        {
            var size = stage->RaptureAtkUnitManager->AtkUnitManager.LastScreenSize;
            if (size.Width > 0 && size.Height > 0) return new Vector2(size.Width, size.Height);
        }
        return lastViewportSize;
    }

    private void ScanDialogueAddons(List<Region> next, HashSet<nint> visited, HashSet<nint> seen, bool ignoreMouse)
    {
        foreach (var name in DialogueAddons)
            if (Allowed(name) && DalamudServices.GameGui.GetAddonByName(name) is { IsNull: false } addon && GameUiInterop.IsAddonVisible((AtkUnitBase*)addon.Address, frameUiHidden))
                ReadAddon((AtkUnitBase*)addon.Address, name, next, visited, seen, ignoreMouse);
    }

    private FrozenRegion[] CaptureAllVisibleSnapshot()
    {
        var (snapshot, visited, seen, temp) = (new List<FrozenRegion>(), new HashSet<nint>(), new HashSet<nint>(), new List<Region>());
        var stage = AtkStage.Instance();
        frameUiHidden = GameUiInterop.IsGameUiHidden();
        frameScreenSize = ResolveScreenSize(stage);
        void Flush(int start, bool isTooltip, int drawOrder) { for (var i = start; i < temp.Count; i++) { var r = temp[i]; snapshot.Add(new(r.Addon, isTooltip, drawOrder, r.Text.Block, r.Text.Layout, r.Min, r.Max, r.ClipMin, r.ClipMax, r.Scale)); } }
        void CollectUnit(AtkUnitBase* unit, string name, int drawOrder) { var s = temp.Count; ReadAddon(unit, name, temp, visited, seen, ignoreMouse: true); Flush(s, GameUiInterop.IsTooltipAddon(unit, name), drawOrder); }

        var subtitle = DalamudServices.GameGui.GetAddonByName("TalkSubtitle");
        if (!subtitle.IsNull && GameUiInterop.IsAddonVisible((AtkUnitBase*)subtitle.Address, frameUiHidden)) CollectUnit((AtkUnitBase*)subtitle.Address, "TalkSubtitle", 1000);
        if (stage != null && stage->RaptureAtkUnitManager != null)
        {
            ref var all = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
            for (var i = (int)all.Count - 1; i >= 0; i--)
            {
                var unit = all.Entries[i].Value;
                if (GameUiInterop.IsAddonVisible(unit, frameUiHidden) && unit->NameString is { Length: > 0 } name && !IsChat(name) && name != "TalkSubtitle") CollectUnit(unit, name, unit->DrawOrderIndex);
            }
        }
        var chatStart = temp.Count;
        ReadChat(null, temp, visited, seen, ignoreMouse: true, forceAllow: true);
        Flush(chatStart, false, 0);

        snapshot.Sort(static (a, b) => b.IsTooltip.CompareTo(a.IsTooltip) is not 0 and var c1 ? c1 : b.DrawOrder.CompareTo(a.DrawOrder) is not 0 and var c2 ? c2 : Area(a.Min, a.Max).CompareTo(Area(b.Min, b.Max)));
        return snapshot.ToArray();
    }

    private bool ResolveChatBottomAligned(AddonChatLogPanel* panel)
    {
        var key = (nint)panel;
        if (!chatScroll.TryGetValue(key, out var state)) chatScroll[key] = state = new ChatScrollState();
        var (lv, now) = (panel->LogViewer, DateTime.UtcNow);
        if (lv.IsScrolledBottom || (lv.DisplayableLineCount > 0 && lv.TotalLineCount <= lv.DisplayableLineCount))
        {
            (state.WasBottom, state.LastTotalLines, state.LastFirstVisible) = (true, lv.TotalLineCount, lv.FirstLineVisible);
            if (lv.IsScrolledBottom) state.NewMessageGraceUntilUtc = DateTime.MinValue;
            return true;
        }
        if (state.WasBottom && lv.FirstLineVisible >= state.LastFirstVisible)
        {
            if (lv.TotalLineCount > state.LastTotalLines) { (state.LastTotalLines, state.LastFirstVisible, state.NewMessageGraceUntilUtc) = (lv.TotalLineCount, lv.FirstLineVisible, now.AddMilliseconds(500)); return true; }
            if (now < state.NewMessageGraceUntilUtc) { state.LastFirstVisible = lv.FirstLineVisible; return true; }
        }
        (state.WasBottom, state.LastTotalLines, state.LastFirstVisible, state.NewMessageGraceUntilUtc) = (false, lv.TotalLineCount, lv.FirstLineVisible, DateTime.MinValue);
        return false;
    }

    private void ReadSpeechBubbles(uint? hoveredDepthLayer, string? hoveredName, List<Region> next, HashSet<nint> visited, HashSet<nint> seen, bool ignoreMouse)
    {
        if (!config.NativeSpeechBubbleHover) return;
        GameUiInterop.CollectVisibleSpeechBubbleAddons(frameBubbles);
        foreach (var (name, addr, depthLayer) in frameBubbles)
            if (GameUiHeuristics.ShouldScanSpeechBubbleOverHovered(depthLayer, hoveredDepthLayer, hoveredName)) ReadAddon((AtkUnitBase*)addr, name, next, visited, seen, ignoreMouse);
    }

    private void ReadAddon(AtkUnitBase* addon, string name, List<Region> next, HashSet<nint> visited, HashSet<nint> seen, bool ignoreMouse)
    {
        if (!GameUiInterop.IsAddonVisible(addon, frameUiHidden)) return;
        bodyNode = name == "Talk" && GameUiInterop.TryGetTalkNodes(addon, out _, out var talkBody) ? talkBody : null;
        try { if (addon->RootNode != null) VisitNode(addon->RootNode, name, 0, 0, next, visited, seen, ignoreMouse, null); ReadNodes(&addon->UldManager, name, 0, next, visited, seen, ignoreMouse, null); }
        finally { bodyNode = null; }
    }

    private void ReadChat(AtkUnitBase* hovered, List<Region> next, HashSet<nint> visited, HashSet<nint> seen, bool ignoreMouse, bool forceAllow = false)
    {
        if (!forceAllow && !Allowed("ChatLog")) return;
        var addon = DalamudServices.GameGui.GetAddonByName("ChatLog");
        var chatLog = (AddonChatLog*)addon.Address;
        var chatLogVisible = !addon.IsNull && GameUiInterop.IsAddonVisible((AtkUnitBase*)chatLog, frameUiHidden);
        var selectedTab = !chatLogVisible ? -1 : chatLog->TabIndex;
        var hoverInMain = chatLogVisible && (hovered == &chatLog->AtkUnitBase || (hovered != null && hovered->HostId == chatLog->Id));
        AddonChatLogPanel* target = null;
        var targetName = string.Empty;
        GameUiInterop.CollectVisibleChatPanels(frameChatPanels);
        foreach (var (panelIndex, panelName, panelAddr) in frameChatPanels)
        {
            var panel = (AddonChatLogPanel*)panelAddr;
            if (panel == null) continue;
            var attached = chatLog != null && panel->HostId == chatLog->Id;
            if (attached ? (panelIndex != selectedTab || (hovered != null && !hoverInMain)) : (hovered != null && hovered != &panel->AtkUnitBase)) continue;
            if (hovered == null)
            {
                var tn = panel->ChatText;
                if (tn == null || !Visible((AtkResNode*)tn) || !GameUiInterop.TryGetNodeBounds((AtkResNode*)tn, out var bMin, out var bMax)) continue;
                if ((!ignoreMouse && !NativeTextLayout.Contains(bMin, bMax, lastMouse)) || (target != null && target->DrawOrderIndex >= panel->DrawOrderIndex)) continue;
            }
            target = panel; targetName = panelName;
        }
        var before = next.Count;
        var text = target == null ? null : target->ChatText;
        if (text != null && visited.Add((nint)text) && Visible((AtkResNode*)text)) ReadText(text, targetName, next, seen, ignoreMouse, null, ResolveChatBottomAligned(target));
        if (!ignoreMouse && hovered != null && next.Count == before && (DateTime.UtcNow - lastChatProbe).TotalSeconds > 5)
            { lastChatProbe = DateTime.UtcNow; DiagnosticLog.Write("chat-hover", $"No chat text under mouse: hovered='{LastHoveredAddon}', tab={selectedTab}, panel='{targetName}'"); }
    }

    private void ReadNodes(AtkUldManager* manager, string name, int componentDepth, List<Region> next, HashSet<nint> visited, HashSet<nint> seen, bool ignoreMouse, (Vector2 Min, Vector2 Max)? inheritedClip)
    {
        if (componentDepth > 8 || visited.Count >= 4096 || manager->NodeList == null || manager->NodeListCount == 0 || manager->NodeListCount > 4096) return;
        if (manager->RootNode != null) VisitNode(manager->RootNode, name, componentDepth, 0, next, visited, seen, ignoreMouse, inheritedClip);
        for (var i = 0; i < manager->NodeListCount && visited.Count < 4096; i++) VisitNode(manager->NodeList[i], name, componentDepth, 0, next, visited, seen, ignoreMouse, inheritedClip);
    }

    private void VisitNode(AtkResNode* node, string name, int componentDepth, int treeDepth, List<Region> next, HashSet<nint> visited, HashSet<nint> seen, bool ignoreMouse, (Vector2 Min, Vector2 Max)? inheritedClip, bool checkAncestors = true)
    {
        if (node == null || treeDepth > 32 || visited.Count >= 4096 || !visited.Add((nint)node)) return;
        if (checkAncestors ? !Visible(node) : !VisibleSelf(node)) return;
        if (node->Type == NodeType.Text) ReadText((AtkTextNode*)node, name, next, seen, ignoreMouse, inheritedClip);
        else if ((int)node->Type >= 1000 && ((AtkComponentNode*)node)->Component is var comp && comp != null)
        {
            var compClip = IntersectAncestorClips(node, inheritedClip);
            if (!compClip.HasValue || (compClip.Value.Max.X > compClip.Value.Min.X && compClip.Value.Max.Y > compClip.Value.Min.Y))
                ReadNodes(&comp->UldManager, name, componentDepth + 1, next, visited, seen, ignoreMouse, compClip);
        }

        var firstChild = node->ChildNode;
        if (firstChild == null) return;
        var steps = 0;
        for (var c = firstChild; c != null && visited.Count < 4096 && ++steps <= 1024; c = c->NextSiblingNode) VisitNode(c, name, componentDepth, treeDepth + 1, next, visited, seen, ignoreMouse, inheritedClip, false);
        steps = 0;
        for (var c = firstChild->PrevSiblingNode; c != null && visited.Count < 4096 && ++steps <= 1024; c = c->PrevSiblingNode) VisitNode(c, name, componentDepth, treeDepth + 1, next, visited, seen, ignoreMouse, inheritedClip, false);
    }

    private static (Vector2 Min, Vector2 Max)? IntersectAncestorClips(AtkResNode* node, (Vector2 Min, Vector2 Max)? clip)
    {
        var depth = 0;
        for (var p = node; p != null && ++depth <= 64; p = p->ParentNode)
            if ((p->NodeFlags & NodeFlags.Clip) != 0 && GameUiInterop.TryGetNodeBounds(p, out var cMin, out var cMax))
                clip = clip.HasValue ? (Vector2.Max(clip.Value.Min, cMin), Vector2.Min(clip.Value.Max, cMax)) : (cMin, cMax);
        return clip;
    }

    private void ReadText(AtkTextNode* node, string name, List<Region> next, HashSet<nint> seen, bool ignoreMouse, (Vector2 Min, Vector2 Max)? inheritedClip, bool chatBottomAligned = false)
    {
        if (node->Width == 0 || node->Height == 0 || node->FontSize == 0) return;
        if (!GameUiInterop.TryGetNodeBounds((AtkResNode*)node, out var min, out var max) || (!ignoreMouse && !NativeTextLayout.Contains(min, max, lastMouse))) return;
        var (clipMin, clipMax) = inheritedClip.HasValue ? (Vector2.Max(min, inheritedClip.Value.Min), Vector2.Min(max, inheritedClip.Value.Max)) : (min, max);
        for (var p = node->ParentNode; p != null; p = p->ParentNode)
            if ((p->NodeFlags & NodeFlags.Clip) != 0 && GameUiInterop.TryGetNodeBounds(p, out var cMin, out var cMax)) (clipMin, clipMax) = (Vector2.Max(clipMin, cMin), Vector2.Min(clipMax, cMax));
        if (frameScreenSize.X > 0f && frameScreenSize.Y > 0f && (clipMax.X <= 0f || clipMax.Y <= 0f || clipMin.X >= frameScreenSize.X || clipMin.Y >= frameScreenSize.Y)) return;
        if (clipMax.X <= clipMin.X || clipMax.Y <= clipMin.Y || (!ignoreMouse && !NativeTextLayout.Contains(clipMin, clipMax, lastMouse))) return;

        var raw = node->NodeText.AsSpan(); var chat = IsChat(name);
        if (raw.Length == 0 || raw.Length > (chat ? 65536 : 16384)) return;
        var scale = new Vector2((max.X - min.X) / node->Width, (max.Y - min.Y) / node->Height);
        float visTop = chat && scale.Y > 0.001f ? Math.Max(0f, (clipMin.Y - min.Y) / scale.Y) : 0f, visHeight = chat && scale.Y > 0.001f ? Math.Max(0f, (clipMax.Y - clipMin.Y) / scale.Y) : node->Height;
        var style = new TextStyle(node->Width, node->Height, node->FontSize, node->AlignmentFontType, node->LineSpacing, node->CharSpacing, node->TextFlags, chatBottomAligned, chat ? (int)MathF.Round(visTop) : 0, chat ? (int)MathF.Round(visHeight) : 0);
        var key = (nint)node;
        seen.Add(key);
        if (!cache.TryGetValue(key, out var cached) || cached.Style != style || !raw.SequenceEqual(cached.Raw))
        {
            var glyphHeight = GameUiInterop.MeasureTextUtf8(node, "国"u8).Y;
            if (glyphHeight <= 0) return;
            var advance = GameUiInterop.MeasureTextUtf8(node, chat ? "国\r国"u8 : "国\n国"u8).Y - glyphHeight;
            if (advance <= 0) advance = Math.Max(node->FontSize, node->LineSpacing);
            Part[] parts = chat
                ? NativeChatLayout.Build(raw, style.Width, style.Height, (int)node->AlignmentType, glyphHeight, advance, style.ChatBottomAligned, prefix => GameUiInterop.MeasureTextUtf8(node, prefix).X, visTop, visHeight)
                    .Select(static p => new Part(new RichBlock().Add(p.Text), p.Layout)).ToArray()
                : SeString.Parse(raw).TextValue is { Length: > 0 and <= 2048 } text && text.EnumerateRunes().Any(static r => Japanese.IsJapanese(r.Value))
                    ? [new Part(new RichBlock().Add(text), NativeTextLayout.Build(text, style.Width, style.Height, (int)node->AlignmentType, glyphHeight, advance, (style.Flags & TextFlags.WordWrap) != 0, (ReadOnlySpan<char> prefix) => GameUiInterop.MeasureTextUtf16(node, prefix)))]
                    : [];
            cache[key] = cached = new Cached(style, raw.ToArray(), parts, frameTicks);
            if (chat && !ignoreMouse && parts.Length > 0 && ChatLinesChanged is not null)
            {
                var take = Math.Min(3, parts.Length);
                var recent = new string[take];
                for (var i = 0; i < take; i++) recent[i] = parts[parts.Length - take + i].Block.ScanText;
                ChatLinesChanged.Invoke(recent);
            }
        }
        else cached.LastSeenTicks = frameTicks;
        var body = bodyNode != null && node == bodyNode;
        for (var i = 0; i < cached.Parts.Length; i++) next.Add(new Region(name, cached.Parts[i], min, max, clipMin, clipMax, scale, body));
    }

    private static bool RegionsUnchanged(Region[] current, List<Region> next)
    {
        if (current.Length != next.Count) return false;
        for (var i = 0; i < current.Length; i++)
            if (current[i] != next[i]) return false;
        return true;
    }

    private void PruneLayoutCache(long nowTicks)
    {
        if (cache.Count == 0) return;
        staleKeys.Clear();
        foreach (var kv in cache)
            if (!frameSeen.Contains(kv.Key) && nowTicks - kv.Value.LastSeenTicks > CacheTtlTicks) staleKeys.Add(kv.Key);
        for (var i = 0; i < staleKeys.Count; i++) cache.Remove(staleKeys[i]);
        while (cache.Count > MaxCacheEntries)
        {
            nint oldestKey = 0;
            var oldestTicks = long.MaxValue;
            foreach (var kv in cache)
                if (!frameSeen.Contains(kv.Key) && kv.Value.LastSeenTicks < oldestTicks) { oldestTicks = kv.Value.LastSeenTicks; oldestKey = kv.Key; }
            if (oldestKey == 0) break;
            cache.Remove(oldestKey);
        }
    }

    private Func<RichBlock, int, ScanContext> MakeContext(string addon)
    {
        if (contextFactories.TryGetValue(addon, out var fn)) return fn;
        fn = (block, index) => new ScanContext(NameKana.Apply(block.ScanText, PlayerName.Replacements(config), ref index), index, $"{config.DocumentTitle} — {addon}");
        if (contextFactories.Count < MaxCacheEntries) contextFactories[addon] = fn;
        return fn;
    }
    private static float Area(Vector2 min, Vector2 max) => (max.X - min.X) * (max.Y - min.Y);
    private static bool IsChat(string name) => name.StartsWith("ChatLog", StringComparison.Ordinal);

    private bool Allowed(string name) => name switch
    {
        "Talk" or "TalkSubtitle" => config.CaptureTalk, "_BattleTalk" => config.CaptureBattleTalk,
        _ when GameUiHeuristics.IsSpeechBubbleAddon(name) => config.NativeSpeechBubbleHover,
        _ when IsChat(name) => config.NativeChatHover && config.CaptureChat, _ => config.NativeOtherTextHover,
    };

    private static bool VisibleSelf(AtkResNode* node) => node->IsVisible() && !node->IsDrawDisabled && node->Color.A != 0 && Math.Abs(node->Rotation) <= 0.001f;
    private static bool Visible(AtkResNode* node) { var depth = 0; for (var cur = node; cur != null; cur = cur->ParentNode) if (++depth > 64 || !VisibleSelf(cur)) return false; return true; }

    public List<TextTarget> Targets()
    {
        var (vpPos, list) = (ImGui.GetMainViewport().Pos, new List<TextTarget>());
        for (var i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            Vector2 origin = r.Min + vpPos, clipMin = r.ClipMin + vpPos, clipMax = r.ClipMax + vpPos;
            var layoutCells = r.Text.Layout.Cells;
            var cells = new List<(int, Vector2, Vector2)>(layoutCells.Count);
            for (var cIdx = 0; cIdx < layoutCells.Count; cIdx++)
            {
                var c = layoutCells[cIdx];
                var (min, max) = (Vector2.Max(origin + c.Min * r.Scale, clipMin), Vector2.Min(origin + c.Max * r.Scale, clipMax));
                if (max.X > min.X && max.Y > min.Y) cells.Add((c.Index, min, max));
            }
            if (cells.Count > 0) list.Add(new TextTarget(r.Addon, r.Text.Block, cells, MakeContext(r.Addon), r.Body));
        }
        return list;
    }

    private bool ShouldHighlightAddon(string name) => name switch
    {
        "Talk" or "TalkSubtitle" => config.CaptureTalk,
        "_BattleTalk" => config.CaptureBattleTalk,
        _ when GameUiHeuristics.IsSpeechBubbleAddon(name) => config.NativeSpeechBubbleHover,
        _ when IsChat(name) => config.MiningHighlightChat && config.CaptureChat,
        _ => config.MiningHighlightMenus && !GameUiHeuristics.IsHudAddon(name),
    };

    public void Draw(INativeHoverSink popups)
    {
        var vp = ImGui.GetMainViewport();
        var (vpPos, mouse) = (vp.Pos, ImGui.GetMousePos());
        lastViewportSize = vp.Size;
        lastMouse = mouse - vpPos;
        var highlightActive = config.MiningHighlightEnabled && MiningHighlights is not null && (MiningHighlightsActive?.Invoke() ?? true);
        var hoverActive = config.NativeTextHover && ImGui.IsMousePosValid() && !ImGui.GetIO().AppFocusLost;
        if (!hoverActive && !highlightActive) return;

        var blocked = !hoverActive || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || popups.ContainsMouse(mouse);
        var snapshot = regions;
        var draw = ImGui.GetBackgroundDrawList();
        var reported = false;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var r = snapshot[i];
            if (SuppressAddonHover?.Invoke(r.Addon) == true) continue;
            Vector2 origin = r.Min + vpPos, clipMin = r.ClipMin + vpPos, clipMax = r.ClipMax + vpPos;
            if (highlightActive && ShouldHighlightAddon(r.Addon))
            {
                var wordSpans = MiningHighlights!(r.Text.Block.ScanText);
                if (wordSpans.Count > 0)
                    RichText.DrawNativeHighlights(draw, r.Text.Layout.Cells, wordSpans, origin, r.Scale, clipMin, clipMax);
            }
            if (popups.HighlightFor(r.Text.Block, 0) is { } hl)
            {
                var theme = Rendering.Css.PopupTheme.Current;
                var hlColor = theme.IsPlugin ? ImGui.GetColorU32(ImGuiCol.TextSelectedBg) : Rendering.Css.CssColor.ToAbgr(theme.Highlight);
                var layoutCells = r.Text.Layout.Cells;
                for (var gIdx = 0; gIdx < layoutCells.Count; gIdx++)
                {
                    var g = layoutCells[gIdx];
                    if (g.Index < hl.Start || g.Index >= hl.End) continue;
                    var (gMin, gMax) = (Vector2.Max(origin + g.Min * r.Scale, clipMin), Vector2.Min(origin + g.Max * r.Scale, clipMax));
                    if (gMax.X > gMin.X && gMax.Y > gMin.Y) draw.AddRectFilled(gMin, gMax, hlColor);
                }
            }
            if (config.NativeHoverDebug) draw.AddRect(origin, r.Max + vpPos, 0xFF00FFFF);
            if (reported || !hoverActive || !Allowed(r.Addon)) continue;
            if (r.Text.Layout.HitScreen(mouse, origin, r.Scale, clipMin, clipMax) is not { } cell) continue;
            if (config.NativeHoverDebug) draw.AddRectFilled(cell.Min, cell.Max, 0x6000FFFF);
            if (blocked) continue;
            popups.Report(new TextHit(r.Text.Block, cell.Index, cell.Min, cell.Max), 0, MakeContext(r.Addon), keepPrevious: !IsChat(r.Addon));
            reported = true;
        }
    }

    public void Dispose() { DalamudServices.Framework.Update -= Update; regions = []; cache.Clear(); chatScroll.Clear(); }
}
