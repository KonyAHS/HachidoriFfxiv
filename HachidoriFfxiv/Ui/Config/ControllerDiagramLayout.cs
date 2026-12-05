using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Ui;

public enum KeybindsViewMode { ControllerMode, NormalDialogue, KeyboardMouse }
public enum ControllerStyle { Xbox, PlayStation }
public enum CalloutSide { Top, Left, Right, Bottom, Unbound }

/// <summary>Dalamud-independent gamepad button bitmask for pure layout, conflict detection, and testing.</summary>
[Flags]
public enum DiagramButton
{
    None = 0,
    South = 1 << 0,
    East = 1 << 1,
    West = 1 << 2,
    North = 1 << 3,
    L1 = 1 << 4,
    R1 = 1 << 5,
    L2 = 1 << 6,
    R2 = 1 << 7,
    L3 = 1 << 8,
    R3 = 1 << 9,
    Select = 1 << 10,
    Start = 1 << 11,
    DpadDown = 1 << 12,
    DpadUp = 1 << 13,
    DpadLeft = 1 << 14,
    DpadRight = 1 << 15,
}

/// <summary>Physical anchor & clickable hotspot on the normalized 440×300 controller SVG.</summary>
public readonly record struct ControllerAnchor(
    DiagramButton Button,
    Vector2 Point,
    float Radius,
    CalloutSide PreferredSide,
    Vector2 ExitDir,
    bool IsStickOrPad = false);

/// <summary>Action displayed on the controller diagram (remappable or read-only fixed control).</summary>
public sealed record DiagramActionSpec(
    string Id,
    string Label,
    string Detail,
    string Category,
    uint AccentAbgr,
    DiagramButton Binding,
    bool Remappable,
    bool AllowCombos = false,
    bool IsTouchpad = false,
    bool IsLeftStick = false,
    bool IsRightStick = false,
    bool IsDpad = false,
    string? FixedBadge = null,
    string? SharedNote = null,
    bool HasConflict = false);

/// <summary>Placed callout card and orthogonal Rubi-style leader wires routed from physical controller anchor(s).</summary>
public sealed record DiagramCalloutPlacement(
    DiagramActionSpec Action,
    CalloutSide Side,
    Vector2 CardMin,
    Vector2 CardMax,
    IReadOnlyList<IReadOnlyList<Vector2>> Wires,
    IReadOnlyList<Vector2> AnchorPoints);

public sealed record DiagramLayoutResult(
    Vector2 CanvasSize,
    Vector2 SvgOrigin,
    Vector2 SvgSize,
    IReadOnlyList<DiagramCalloutPlacement> Callouts,
    IReadOnlyList<DiagramActionSpec> Unbound);

/// <summary>Pure SVG artwork, hotspot coordinates, conflict detection, and dynamic orthogonal leader-line routing for the Keybinds tab.</summary>
public static class ControllerDiagramLayout
{
    public const float SvgWidth = 440f;
    public const float SvgHeight = 300f;

    // Color palette (ABGR for ImDrawList) inspired by Rubi's clean color-coded wires + Hachidori's dark slate UI.
    public const uint WirePrimary = 0xFFEBAA78;    // soft sky blue (#78AAEB)
    public const uint WireAccent = 0xFF886CE0;     // coral rose (#E06C88) - primary actions (mine, lookup, trigger)
    public const uint WireTeal = 0xFF9EB556;       // seafoam teal (#56B59E) - navigation & audio
    public const uint WireViolet = 0xFFF09EB3;     // lavender (#B39EF0) - popup / dive / window
    public const uint WireAmber = 0xFF60BDEC;      // warm gold (#ECBD60) - backlog / replay / blur
    public const uint WireMuted = 0xFF9E928A;      // slate grey (#8A929E) - read-only / exit

    private static readonly Lazy<SvgImage> DualSenseSvg = new(() => SvgImage.Parse(Encoding.UTF8.GetBytes(DualSenseSvgSource)));
    private static readonly Lazy<SvgImage> XboxSvg = new(() => SvgImage.Parse(Encoding.UTF8.GetBytes(XboxSvgSource)));

    public static SvgImage GetSvg(ControllerStyle style) => style == ControllerStyle.PlayStation ? DualSenseSvg.Value : XboxSvg.Value;

    /// <summary>Returns every physical button/stick/pad anchor in normalized SVG coordinates (0..440, 0..300).</summary>
    public static IReadOnlyList<ControllerAnchor> GetAnchors(ControllerStyle style) =>
        style == ControllerStyle.PlayStation ? DualSenseAnchors : XboxAnchors;

    public static ControllerAnchor? FindAnchor(ControllerStyle style, DiagramButton singleButton)
    {
        foreach (var a in GetAnchors(style)) if (a.Button == singleButton) return a;
        return null;
    }

    /// <summary>Returns the individual anchor points for a single button, combo, or fixed non-button control (D-pad / sticks / touchpad).</summary>
    public static List<ControllerAnchor> ResolveAnchors(ControllerStyle style, DiagramActionSpec action)
    {
        var result = new List<ControllerAnchor>(2);
        if (action.IsTouchpad)
        {
            result.Add(new ControllerAnchor(DiagramButton.None, style == ControllerStyle.PlayStation ? new(220f, 108f) : new(220f, 114f), 26f, CalloutSide.Top, new(0f, -1f), true));
            return result;
        }
        if (action.IsDpad)
        {
            result.Add(style == ControllerStyle.PlayStation
                ? new ControllerAnchor(DiagramButton.DpadDown, new(120f, 146f), 24f, CalloutSide.Left, new(-1f, 0f), true)
                : new ControllerAnchor(DiagramButton.DpadDown, new(166f, 196f), 21f, CalloutSide.Left, new(-1f, 0f), true));
            return result;
        }
        if (action.IsLeftStick)
        {
            if (FindAnchor(style, DiagramButton.L3) is { } l3)
                result.Add(l3 with { Point = l3.Point + new Vector2(-10f, -10f), IsStickOrPad = true });
            return result;
        }
        if (action.IsRightStick)
        {
            if (FindAnchor(style, DiagramButton.R3) is { } r3)
                result.Add(r3 with { Point = r3.Point + new Vector2(10f, 10f), IsStickOrPad = true });
            return result;
        }
        if (action.Binding == DiagramButton.None) return result;

        foreach (var a in GetAnchors(style))
            if (a.Button != DiagramButton.None && (action.Binding & a.Button) == a.Button)
                result.Add(a);
        return result;
    }

    /// <summary>Detects conflicting bindings in a mode while treating the intentional Scan+Mine share (when auto-scan is off) as a valid shared bind.</summary>
    public static Dictionary<string, (bool HasConflict, string? SharedNote)> AnalyzeConflicts(
        IReadOnlyList<(string Id, string Label, DiagramButton Binding, bool Remappable)> items,
        bool controllerAutoScan)
    {
        var result = new Dictionary<string, (bool, string?)>(StringComparer.Ordinal);
        var byBind = new Dictionary<DiagramButton, List<(string Id, string Label)>>();
        foreach (var item in items)
        {
            if (!item.Remappable || item.Binding == DiagramButton.None) continue;
            if (!byBind.TryGetValue(item.Binding, out var list)) byBind[item.Binding] = list = [];
            list.Add((item.Id, item.Label));
        }

        foreach (var (bind, owners) in byBind)
        {
            if (owners.Count <= 1) continue;
            var onlyScanAndMine = !controllerAutoScan && owners.Count == 2
                && owners.Any(static o => o.Id == "scan") && owners.Any(static o => o.Id == "mine");
            foreach (var o in owners)
            {
                var others = string.Join(", ", owners.Where(x => x.Id != o.Id).Select(static x => x.Label));
                if (onlyScanAndMine) result[o.Id] = (false, $"Shared with {others} (opens popup, then mines)");
                else result[o.Id] = (true, $"Also bound to {others}");
            }
        }
        return result;
    }

    /// <summary>Swaps the target button onto an action; if another remappable action in the list uses that exact button, gives it the old button.</summary>
    public static (DiagramButton NewTarget, string? SwappedWithId, DiagramButton SwappedOldValue) ComputeSwap(
        DiagramButton currentBinding,
        DiagramButton desiredBinding,
        IReadOnlyList<(string Id, DiagramButton Binding)> peers)
    {
        if (desiredBinding == DiagramButton.None || desiredBinding == currentBinding)
            return (desiredBinding, null, DiagramButton.None);
        foreach (var (id, b) in peers)
            if (b == desiredBinding)
                return (desiredBinding, id, currentBinding);
        return (desiredBinding, null, DiagramButton.None);
    }

    /// <summary>Computes dynamic callout card boxes and crisp orthogonal Rubi-style leader wires around the controller SVG.</summary>
    public static DiagramLayoutResult ComputeLayout(
        ControllerStyle style,
        IReadOnlyList<DiagramActionSpec> actions,
        float availWidth,
        float scale,
        float cardHeight)
    {
        var width = MathF.Max(480f * scale, availWidth);
        var padX = 14f * scale;
        var padTop = 28f * scale;
        var padBottom = 14f * scale;
        var rowGap = 7f * scale;
        var sideColW = Math.Clamp((width - padX * 2f) * 0.275f, 136f * scale, 224f * scale);
        var wireMargin = Math.Clamp((width - padX * 2f - sideColW * 2f) * 0.14f, 22f * scale, 54f * scale);
        var maxSvgW = MathF.Max(180f * scale, width - padX * 2f - sideColW * 2f - wireMargin * 2f);
        var svgW = Math.Clamp(maxSvgW, 180f * scale, 390f * scale);
        var svgH = svgW * (SvgHeight / SvgWidth);

        List<(DiagramActionSpec Action, List<ControllerAnchor> Anchors)> top = [], left = [], right = [], bottom = [];
        List<DiagramActionSpec> unbound = [];

        foreach (var action in actions)
        {
            var anchors = ResolveAnchors(style, action);
            if (anchors.Count == 0) { unbound.Add(action); continue; }
            var side = PickSide(action, anchors);
            switch (side)
            {
                case CalloutSide.Top: top.Add((action, anchors)); break;
                case CalloutSide.Bottom: bottom.Add((action, anchors)); break;
                case CalloutSide.Left: left.Add((action, anchors)); break;
                default: right.Add((action, anchors)); break;
            }
        }

        // Order items along each edge by their primary anchor coordinate so leader lines never cross.
        left.Sort((a, b) => AvgY(a.Anchors).CompareTo(AvgY(b.Anchors)));
        right.Sort((a, b) => AvgY(a.Anchors).CompareTo(AvgY(b.Anchors)));
        top.Sort((a, b) => AvgX(a.Anchors).CompareTo(AvgX(b.Anchors)));
        bottom.Sort((a, b) => AvgX(a.Anchors).CompareTo(AvgX(b.Anchors)));

        var topBandH = top.Count > 0 ? cardHeight + 28f * scale : 0f;
        var bottomBandH = bottom.Count > 0 ? cardHeight + 28f * scale : 0f;
        var leftStackH = left.Count > 0 ? left.Count * cardHeight + (left.Count - 1) * rowGap : 0f;
        var rightStackH = right.Count > 0 ? right.Count * cardHeight + (right.Count - 1) * rowGap : 0f;
        var middleH = MathF.Max(svgH, MathF.Max(leftStackH, rightStackH));

        var totalH = padTop + padBottom + topBandH + middleH + bottomBandH;
        var midTopY = padTop + topBandH;
        var svgOrigin = new Vector2((width - svgW) * 0.5f, midTopY + (middleH - svgH) * 0.5f);
        var svgSize = new Vector2(svgW, svgH);

        Vector2 Map(Vector2 svgPt) => svgOrigin + new Vector2(svgPt.X / SvgWidth * svgW, svgPt.Y / SvgHeight * svgH);

        var placements = new List<DiagramCalloutPlacement>(actions.Count);

        // Place Top band cards horizontally centered across the diagram.
        if (top.Count > 0)
        {
            var gap = 10f * scale;
            var cardW = MathF.Min(210f * scale, (width - padX * 2f - gap * (top.Count - 1)) / top.Count);
            var totalRowW = top.Count * cardW + (top.Count - 1) * gap;
            var startX = (width - totalRowW) * 0.5f;
            var cardY = padTop;
            for (var i = 0; i < top.Count; i++)
            {
                var (action, anchors) = top[i];
                var min = new Vector2(startX + i * (cardW + gap), cardY);
                var max = new Vector2(min.X + cardW, min.Y + cardHeight);
                var mapped = anchors.Select(a => Map(a.Point)).ToList();
                var wires = RouteVerticalBandWires(mapped, min, max, isTop: true, laneOffset: (i - (top.Count - 1) * 0.5f) * 5f * scale, scale);
                placements.Add(new(action, CalloutSide.Top, min, max, wires, mapped));
            }
        }

        // Place Left column cards vertically centered in the middle band.
        if (left.Count > 0)
        {
            var startY = midTopY + (middleH - leftStackH) * 0.5f;
            var leftCardRight = padX + sideColW;
            var mappedAll = left.Select(item => item.Anchors.Select(a => Map(a.Point)).ToList()).ToList();
            var portYs = Enumerable.Range(0, left.Count).Select(i => startY + i * (cardHeight + rowGap) + cardHeight * 0.5f).ToArray();
            var knees = ComputeSideChannelKnees(mappedAll, portYs, leftCardRight + 8f * scale, svgOrigin.X - 6f * scale, isLeft: true);
            for (var i = 0; i < left.Count; i++)
            {
                var (action, _) = left[i];
                var min = new Vector2(padX, startY + i * (cardHeight + rowGap));
                var max = new Vector2(leftCardRight, min.Y + cardHeight);
                var wires = RouteSideWires(mappedAll[i], new Vector2(max.X, portYs[i]), knees[i]);
                placements.Add(new(action, CalloutSide.Left, min, max, wires, mappedAll[i]));
            }
        }

        // Place Right column cards vertically centered in the middle band.
        if (right.Count > 0)
        {
            var startY = midTopY + (middleH - rightStackH) * 0.5f;
            var colX = width - padX - sideColW;
            var mappedAll = right.Select(item => item.Anchors.Select(a => Map(a.Point)).ToList()).ToList();
            var portYs = Enumerable.Range(0, right.Count).Select(i => startY + i * (cardHeight + rowGap) + cardHeight * 0.5f).ToArray();
            var knees = ComputeSideChannelKnees(mappedAll, portYs, svgOrigin.X + svgW + 6f * scale, colX - 8f * scale, isLeft: false);
            for (var i = 0; i < right.Count; i++)
            {
                var (action, _) = right[i];
                var min = new Vector2(colX, startY + i * (cardHeight + rowGap));
                var max = new Vector2(colX + sideColW, min.Y + cardHeight);
                var wires = RouteSideWires(mappedAll[i], new Vector2(min.X, portYs[i]), knees[i]);
                placements.Add(new(action, CalloutSide.Right, min, max, wires, mappedAll[i]));
            }
        }

        // Place Bottom band cards horizontally centered below the controller.
        if (bottom.Count > 0)
        {
            var gap = 10f * scale;
            var cardW = MathF.Min(210f * scale, (width - padX * 2f - gap * (bottom.Count - 1)) / bottom.Count);
            var totalRowW = bottom.Count * cardW + (bottom.Count - 1) * gap;
            var startX = (width - totalRowW) * 0.5f;
            var cardY = midTopY + middleH + 28f * scale;
            for (var i = 0; i < bottom.Count; i++)
            {
                var (action, anchors) = bottom[i];
                var min = new Vector2(startX + i * (cardW + gap), cardY);
                var max = new Vector2(min.X + cardW, min.Y + cardHeight);
                var mapped = anchors.Select(a => Map(a.Point)).ToList();
                var wires = RouteVerticalBandWires(mapped, min, max, isTop: false, laneOffset: (i - (bottom.Count - 1) * 0.5f) * 5f * scale, scale);
                placements.Add(new(action, CalloutSide.Bottom, min, max, wires, mapped));
            }
        }

        return new DiagramLayoutResult(new Vector2(width, totalH), svgOrigin, svgSize, placements, unbound);
    }

    private static CalloutSide PickSide(DiagramActionSpec action, List<ControllerAnchor> anchors)
    {
        if (action.IsTouchpad) return CalloutSide.Top;
        if (anchors.Count >= 2)
        {
            bool hasLeft = anchors.Any(static a => a.Point.X < SvgWidth * 0.45f);
            bool hasRight = anchors.Any(static a => a.Point.X > SvgWidth * 0.55f);
            if (hasLeft && hasRight) return AvgY(anchors) > SvgHeight * 0.52f ? CalloutSide.Bottom : CalloutSide.Top;
            if (anchors.All(static a => a.Point.X <= SvgWidth * 0.5f)) return CalloutSide.Left;
            if (anchors.All(static a => a.Point.X >= SvgWidth * 0.5f)) return CalloutSide.Right;
            return AvgY(anchors) <= SvgHeight * 0.45f ? CalloutSide.Top : CalloutSide.Bottom;
        }
        return anchors[0].PreferredSide;
    }

    /// <summary>Assigns staggered vertical-bend X coordinates inside [minX, maxX] so monotonic orthogonal side wires never cross.</summary>
    private static float[] ComputeSideChannelKnees(IReadOnlyList<List<Vector2>> mappedAnchors, float[] portYs, float minX, float maxX, bool isLeft)
    {
        var n = mappedAnchors.Count;
        var knees = new float[n];
        var nearCard = isLeft ? minX : maxX;
        var nearSvg = isLeft ? maxX : minX;
        var mid = (minX + maxX) * 0.5f;

        List<int> goingUp = [], goingDown = [];
        for (var i = 0; i < n; i++)
        {
            var ay = mappedAnchors[i].Average(static p => p.Y);
            if (portYs[i] < ay - 1.5f) goingUp.Add(i);
            else if (portYs[i] > ay + 1.5f) goingDown.Add(i);
            else knees[i] = mid;
        }

        // Going-up group: topmost item turns nearest SVG (nearSvg), lowest item turns nearest cards (nearCard).
        for (var k = 0; k < goingUp.Count; k++)
        {
            var t = goingUp.Count == 1 ? 0.5f : k / (float)(goingUp.Count - 1);
            knees[goingUp[k]] = nearSvg + (nearCard - nearSvg) * t;
        }
        // Going-down group: topmost item turns nearest cards (nearCard), bottommost item turns nearest SVG (nearSvg).
        for (var k = 0; k < goingDown.Count; k++)
        {
            var t = goingDown.Count == 1 ? 0.5f : k / (float)(goingDown.Count - 1);
            knees[goingDown[k]] = nearCard + (nearSvg - nearCard) * t;
        }
        return knees;
    }

    private static List<IReadOnlyList<Vector2>> RouteSideWires(List<Vector2> anchors, Vector2 cardPort, float kneeX)
    {
        var wires = new List<IReadOnlyList<Vector2>>(anchors.Count);
        foreach (var a in anchors)
        {
            if (MathF.Abs(a.Y - cardPort.Y) <= 1.5f) wires.Add([a, cardPort]);
            else wires.Add([a, new Vector2(kneeX, a.Y), new Vector2(kneeX, cardPort.Y), cardPort]);
        }
        return wires;
    }

    private static List<IReadOnlyList<Vector2>> RouteVerticalBandWires(List<Vector2> anchors, Vector2 cardMin, Vector2 cardMax, bool isTop, float laneOffset, float scale)
    {
        var wires = new List<IReadOnlyList<Vector2>>(anchors.Count);
        var cardPortY = isTop ? cardMax.Y : cardMin.Y;
        var cardMidX = (cardMin.X + cardMax.X) * 0.5f;
        var spread = anchors.Count > 1 ? MathF.Min(26f * scale, (cardMax.X - cardMin.X) * 0.24f) : 0f;
        var sorted = anchors.OrderBy(static p => p.X).ToList();

        for (var i = 0; i < sorted.Count; i++)
        {
            var a = sorted[i];
            var portX = sorted.Count == 1 ? cardMidX : cardMidX + (i == 0 ? -spread : spread);
            var port = new Vector2(portX, cardPortY);
            var kneeY = isTop
                ? MathF.Min(a.Y - 12f * scale, cardPortY + 12f * scale + MathF.Abs(laneOffset))
                : MathF.Max(a.Y + 12f * scale, cardPortY - 12f * scale - MathF.Abs(laneOffset));
            if (MathF.Abs(a.X - port.X) <= 1.5f) wires.Add([a, port]);
            else wires.Add([a, new Vector2(a.X, kneeY), new Vector2(port.X, kneeY), port]);
        }
        return wires;
    }

    private static float AvgX(List<ControllerAnchor> anchors) => anchors.Average(static a => a.Point.X);
    private static float AvgY(List<ControllerAnchor> anchors) => anchors.Average(static a => a.Point.Y);

    // ------------------------------------------------------------------ Anchors (440×300 viewBox)

    private static readonly ControllerAnchor[] DualSenseAnchors =
    [
        new(DiagramButton.L2, new(122f, 34f), 20f, CalloutSide.Left, new(-1f, -0.4f)),
        new(DiagramButton.L1, new(120f, 64f), 19f, CalloutSide.Left, new(-1f, -0.2f)),
        new(DiagramButton.R2, new(318f, 34f), 20f, CalloutSide.Right, new(1f, -0.4f)),
        new(DiagramButton.R1, new(320f, 64f), 19f, CalloutSide.Right, new(1f, -0.2f)),
        new(DiagramButton.Select, new(158f, 94f), 13f, CalloutSide.Top, new(0f, -1f)),
        new(DiagramButton.Start, new(282f, 94f), 13f, CalloutSide.Top, new(0f, -1f)),
        new(DiagramButton.DpadDown, new(120f, 162f), 14f, CalloutSide.Left, new(-1f, 0.2f)),
        new(DiagramButton.L3, new(166f, 198f), 22f, CalloutSide.Left, new(-1f, 0.4f)),
        new(DiagramButton.R3, new(274f, 198f), 22f, CalloutSide.Right, new(1f, 0.4f)),
        new(DiagramButton.North, new(320f, 118f), 13f, CalloutSide.Right, new(1f, -0.2f)),
        new(DiagramButton.West, new(296f, 142f), 13f, CalloutSide.Right, new(1f, 0f)),
        new(DiagramButton.East, new(344f, 142f), 13f, CalloutSide.Right, new(1f, 0f)),
        new(DiagramButton.South, new(320f, 166f), 13f, CalloutSide.Right, new(1f, 0.2f)),
    ];

    private static readonly ControllerAnchor[] XboxAnchors =
    [
        new(DiagramButton.L2, new(122f, 34f), 20f, CalloutSide.Left, new(-1f, -0.4f)),
        new(DiagramButton.L1, new(120f, 64f), 19f, CalloutSide.Left, new(-1f, -0.2f)),
        new(DiagramButton.R2, new(318f, 34f), 20f, CalloutSide.Right, new(1f, -0.4f)),
        new(DiagramButton.R1, new(320f, 64f), 19f, CalloutSide.Right, new(1f, -0.2f)),
        new(DiagramButton.Select, new(192f, 128f), 13f, CalloutSide.Top, new(0f, -1f)),
        new(DiagramButton.Start, new(248f, 128f), 13f, CalloutSide.Top, new(0f, -1f)),
        new(DiagramButton.L3, new(124f, 138f), 22f, CalloutSide.Left, new(-1f, 0f)),
        new(DiagramButton.DpadDown, new(166f, 210f), 14f, CalloutSide.Left, new(-1f, 0.3f)),
        new(DiagramButton.R3, new(274f, 196f), 22f, CalloutSide.Right, new(1f, 0.4f)),
        new(DiagramButton.North, new(318f, 114f), 13f, CalloutSide.Right, new(1f, -0.2f)),
        new(DiagramButton.West, new(294f, 138f), 13f, CalloutSide.Right, new(1f, 0f)),
        new(DiagramButton.East, new(342f, 138f), 13f, CalloutSide.Right, new(1f, 0f)),
        new(DiagramButton.South, new(318f, 162f), 13f, CalloutSide.Right, new(1f, 0.2f)),
    ];

    // ------------------------------------------------------------------ Embedded SVG Artwork (440×300)
    // Simple non-self-intersecting paths & primitives so HachidoriFfxiv.Rendering.SvgImage triangulates them cleanly.

    private const string DualSenseSvgSource = """
        <svg xmlns="http://www.w3.org/2000/svg" width="440" height="300" viewBox="0 0 440 300">
          <!-- Back triggers L2 / R2 -->
          <rect x="92" y="20" width="60" height="26" rx="10" fill="#232836" stroke="#4d576e" stroke-width="2" />
          <rect x="288" y="20" width="60" height="26" rx="10" fill="#232836" stroke="#4d576e" stroke-width="2" />
          <!-- Shoulder bumpers L1 / R1 -->
          <rect x="86" y="52" width="68" height="24" rx="11" fill="#2d3446" stroke="#5b6680" stroke-width="2" />
          <rect x="286" y="52" width="68" height="24" rx="11" fill="#2d3446" stroke="#5b6680" stroke-width="2" />

          <!-- DualSense outer body silhouette -->
          <path d="M 102 76 C 122 68 154 68 172 72 L 268 72 C 286 68 318 68 338 76 C 366 88 386 124 398 182 C 408 232 400 272 376 280 C 354 287 332 264 314 232 C 304 215 292 212 272 214 L 168 214 C 148 212 136 215 126 232 C 108 264 86 287 64 280 C 40 272 32 232 42 182 C 54 124 74 88 102 76 Z"
                fill="#293040" stroke="#63708d" stroke-width="2.5" />

          <!-- Lower dark grip trim (DualSense two-tone accent) -->
          <path d="M 134 198 C 144 176 168 168 190 172 L 250 172 C 272 168 296 176 306 198 L 298 220 C 286 212 274 214 260 214 L 180 214 C 166 214 154 212 142 220 Z"
                fill="#1d222e" stroke="#454e66" stroke-width="1.5" />

          <!-- Center Touchpad + subtle lightbar strips -->
          <rect x="174" y="76" width="92" height="62" rx="9" fill="#1b202b" stroke="#55617b" stroke-width="1.8" />
          <line x1="176" y1="84" x2="176" y2="128" stroke="#6ea2f7" stroke-width="2.2" opacity="0.7" />
          <line x1="264" y1="84" x2="264" y2="128" stroke="#6ea2f7" stroke-width="2.2" opacity="0.7" />

          <!-- Create (Select) & Options (Start) pills -->
          <rect x="152" y="84" width="11" height="20" rx="5.5" fill="#1e2330" stroke="#6b7794" stroke-width="1.6" />
          <rect x="277" y="84" width="11" height="20" rx="5.5" fill="#1e2330" stroke="#6b7794" stroke-width="1.6" />

          <!-- Speaker grille & PS home emblem -->
          <circle cx="220" cy="186" r="9" fill="#1e2330" stroke="#4f5a74" stroke-width="1.5" />
          <rect x="208" y="152" width="24" height="8" rx="4" fill="#171b25" stroke="#3c4458" stroke-width="1" />

          <!-- Left D-Pad well & directional cross -->
          <circle cx="120" cy="142" r="32" fill="#212735" stroke="#454e66" stroke-width="1.5" />
          <rect x="112" y="116" width="16" height="52" rx="4" fill="#181d28" stroke="#687490" stroke-width="1.6" />
          <rect x="94" y="134" width="52" height="16" rx="4" fill="#181d28" stroke="#687490" stroke-width="1.6" />
          <circle cx="120" cy="142" r="5" fill="#252c3b" />

          <!-- Symmetric Analog Sticks (L3 & R3) -->
          <circle cx="166" cy="198" r="24" fill="#171b24" stroke="#4d5770" stroke-width="1.8" />
          <circle cx="166" cy="198" r="17" fill="#262d3d" stroke="#707d9b" stroke-width="1.8" />
          <circle cx="166" cy="198" r="10" fill="#1f2533" />

          <circle cx="274" cy="198" r="24" fill="#171b24" stroke="#4d5770" stroke-width="1.8" />
          <circle cx="274" cy="198" r="17" fill="#262d3d" stroke="#707d9b" stroke-width="1.8" />
          <circle cx="274" cy="198" r="10" fill="#1f2533" />

          <!-- Right Face Button Well & PlayStation Buttons -->
          <circle cx="320" cy="142" r="34" fill="#212735" stroke="#454e66" stroke-width="1.5" />
          <circle cx="320" cy="118" r="11" fill="#1c2230" stroke="#5cc9a7" stroke-width="1.8" />
          <circle cx="344" cy="142" r="11" fill="#1c2230" stroke="#e87a86" stroke-width="1.8" />
          <circle cx="320" cy="166" r="11" fill="#1c2230" stroke="#78aaeb" stroke-width="1.8" />
          <circle cx="296" cy="142" r="11" fill="#1c2230" stroke="#c892e6" stroke-width="1.8" />
        </svg>
        """;

    private const string XboxSvgSource = """
        <svg xmlns="http://www.w3.org/2000/svg" width="440" height="300" viewBox="0 0 440 300">
          <!-- Back triggers LT / RT -->
          <rect x="92" y="20" width="60" height="26" rx="10" fill="#232836" stroke="#4d576e" stroke-width="2" />
          <rect x="288" y="20" width="60" height="26" rx="10" fill="#232836" stroke="#4d576e" stroke-width="2" />
          <!-- Shoulder bumpers LB / RB -->
          <rect x="86" y="52" width="68" height="24" rx="11" fill="#2d3446" stroke="#5b6680" stroke-width="2" />
          <rect x="286" y="52" width="68" height="24" rx="11" fill="#2d3446" stroke="#5b6680" stroke-width="2" />

          <!-- Xbox ergonomic silhouette -->
          <path d="M 104 76 C 128 66 164 66 196 72 L 244 72 C 276 66 312 66 336 76 C 368 90 388 128 398 184 C 406 232 396 270 370 278 C 346 285 326 258 310 228 C 298 208 286 206 266 206 L 174 206 C 154 206 142 208 130 228 C 114 258 94 285 70 278 C 44 270 34 232 42 184 C 52 128 72 90 104 76 Z"
                fill="#272e3d" stroke="#63708d" stroke-width="2.5" />

          <!-- Guide button (top center) + View (Back) & Menu (Start) -->
          <circle cx="220" cy="96" r="14" fill="#1d222f" stroke="#5f6c8a" stroke-width="1.8" />
          <line x1="213" y1="90" x2="227" y2="102" stroke="#6e7fa3" stroke-width="1.8" />
          <line x1="227" y1="90" x2="213" y2="102" stroke="#6e7fa3" stroke-width="1.8" />

          <circle cx="192" cy="128" r="9.5" fill="#1c212e" stroke="#6b7794" stroke-width="1.6" />
          <circle cx="248" cy="128" r="9.5" fill="#1c212e" stroke="#6b7794" stroke-width="1.6" />
          <rect x="212" y="150" width="16" height="9" rx="4.5" fill="#1b202b" stroke="#475168" stroke-width="1.2" />

          <!-- Offset Left Stick (upper left) -->
          <circle cx="124" cy="138" r="24" fill="#171b24" stroke="#4d5770" stroke-width="1.8" />
          <circle cx="124" cy="138" r="17" fill="#262d3d" stroke="#707d9b" stroke-width="1.8" />
          <circle cx="124" cy="138" r="10" fill="#1f2533" />

          <!-- Lower-left Faceted D-Pad -->
          <circle cx="166" cy="196" r="24" fill="#1d2230" stroke="#4d5770" stroke-width="1.6" />
          <rect x="160" y="177" width="12" height="38" rx="3" fill="#272e3e" stroke="#6c7894" stroke-width="1.4" />
          <rect x="147" y="190" width="38" height="12" rx="3" fill="#272e3e" stroke="#6c7894" stroke-width="1.4" />

          <!-- Lower-right Analog Stick (RS) -->
          <circle cx="274" cy="196" r="24" fill="#171b24" stroke="#4d5770" stroke-width="1.8" />
          <circle cx="274" cy="196" r="17" fill="#262d3d" stroke="#707d9b" stroke-width="1.8" />
          <circle cx="274" cy="196" r="10" fill="#1f2533" />

          <!-- Right Face Buttons (Y, B, A, X) -->
          <circle cx="318" cy="138" r="34" fill="#202634" stroke="#454e66" stroke-width="1.5" />
          <circle cx="318" cy="114" r="11" fill="#1c2230" stroke="#e5c158" stroke-width="1.8" />
          <circle cx="342" cy="138" r="11" fill="#1c2230" stroke="#e36d6d" stroke-width="1.8" />
          <circle cx="318" cy="162" r="11" fill="#1c2230" stroke="#65c47f" stroke-width="1.8" />
          <circle cx="294" cy="138" r="11" fill="#1c2230" stroke="#6ca4eb" stroke-width="1.8" />
        </svg>
        """;
}
