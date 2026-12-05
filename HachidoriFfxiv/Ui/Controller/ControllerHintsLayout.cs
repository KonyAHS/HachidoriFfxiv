namespace HachidoriFfxiv.Ui;

public enum ControllerHintsPosition { Auto, Top, Bottom, TopRight, BottomRight, TopLeft, BottomLeft }
public readonly record struct ControllerHintItem(string Key, string Action);
public readonly record struct HintsObstacle(UiScreenRect Rect, float Weight);
public readonly record struct HintsRow(int StartIndex, int Count, float Width);
public readonly record struct HintsPlacementResult(ControllerHintsPosition ResolvedSlot, UiScreenRect PanelRect, float ContentWidth, IReadOnlyList<HintsRow> Rows, float OverlapScore);

public readonly record struct UiScreenRect(float MinX, float MinY, float MaxX, float MaxY)
{
    public float Width => MathF.Max(0f, MaxX - MinX);
    public float Height => MathF.Max(0f, MaxY - MinY);
    public bool IsEmpty => MaxX <= MinX || MaxY <= MinY;
    public UiScreenRect Inflate(float pad) => new(MinX - pad, MinY - pad, MaxX + pad, MaxY + pad);

    public float IntersectionArea(UiScreenRect other)
    {
        var dx = MathF.Min(MaxX, other.MaxX) - MathF.Max(MinX, other.MinX);
        if (dx <= 0f) return 0f;
        var dy = MathF.Min(MaxY, other.MaxY) - MathF.Max(MinY, other.MinY);
        return dy > 0f ? dx * dy : 0f;
    }
}

/// <summary>Pure chip-wrapping and collision-avoiding placement solver for the controller mode hints panel.</summary>
public static class ControllerHintsLayout
{
    public static List<HintsRow> WrapItems(IReadOnlyList<float> itemWidths, float maxRowWidth, float gap)
    {
        var rows = new List<HintsRow>();
        if (itemWidths.Count == 0) return rows;
        float limit = MathF.Max(1f, maxRowWidth), rowW = 0f;
        var start = 0;
        for (var i = 0; i < itemWidths.Count; i++)
        {
            var w = MathF.Max(0f, itemWidths[i]);
            if (i == start) rowW = w;
            else if (rowW + gap + w <= limit + 0.5f) rowW += gap + w;
            else { rows.Add(new(start, i - start, rowW)); start = i; rowW = w; }
        }
        rows.Add(new(start, itemWidths.Count - start, rowW));
        return rows;
    }

    public static HintsPlacementResult Solve(
        ControllerHintsPosition preference, UiScreenRect viewport, IReadOnlyList<float> itemWidths,
        float rowHeight, float itemGap, float rowGap, float padX, float padY, float margin, float textScale,
        Func<float, float>? measureHeaderHeight, IReadOnlyList<HintsObstacle> obstacles, ControllerHintsPosition? previousAutoSlot = null)
    {
        float vpW = MathF.Max(160f, viewport.Width), vpH = MathF.Max(120f, viewport.Height);
        float safeMargin = Math.Clamp(margin, 4f, MathF.Min(vpW, vpH) * 0.1f), maxBarPanelW = MathF.Max(120f, vpW - safeMargin * 2f);
        float wideBarMaxW = MathF.Min(maxBarPanelW, MathF.Max(vpW * 0.84f, 640f * textScale));
        float cornerMaxW = MathF.Min(maxBarPanelW, MathF.Max(260f * textScale, MathF.Min(vpW * 0.34f, 440f * textScale)));

        HintsPlacementResult EvaluateSlot(ControllerHintsPosition slot)
        {
            var maxContentW = MathF.Max(60f, (slot is ControllerHintsPosition.Top or ControllerHintsPosition.Bottom ? wideBarMaxW : cornerMaxW) - padX * 2f);
            var rows = WrapItems(itemWidths, maxContentW, itemGap);
            var widestRow = 0f;
            foreach (var r in rows) widestRow = MathF.Max(widestRow, r.Width);

            var headerH = measureHeaderHeight?.Invoke(maxContentW) ?? 0f;
            var contentW = MathF.Min(maxContentW, headerH > 0f ? MathF.Max(widestRow, MathF.Min(maxContentW, 300f * textScale)) : widestRow);
            var bodyH = rows.Count > 0 ? rows.Count * rowHeight + (rows.Count - 1) * rowGap : 0f;
            var panelW = MathF.Min(maxBarPanelW, contentW + padX * 2f);
            var panelH = MathF.Min(vpH - safeMargin * 2f, padY * 2f + headerH + (headerH > 0f && bodyH > 0f ? rowGap : 0f) + bodyH);

            var (x, y) = slot switch
            {
                ControllerHintsPosition.Top => (viewport.MinX + (vpW - panelW) * 0.5f, viewport.MinY + safeMargin),
                ControllerHintsPosition.TopRight => (viewport.MaxX - safeMargin - panelW, viewport.MinY + safeMargin),
                ControllerHintsPosition.TopLeft => (viewport.MinX + safeMargin, viewport.MinY + safeMargin),
                ControllerHintsPosition.BottomRight => (viewport.MaxX - safeMargin - panelW, viewport.MaxY - safeMargin - panelH),
                ControllerHintsPosition.BottomLeft => (viewport.MinX + safeMargin, viewport.MaxY - safeMargin - panelH),
                _ => (viewport.MinX + (vpW - panelW) * 0.5f, viewport.MaxY - safeMargin - panelH),
            };
            x = Math.Clamp(x, viewport.MinX + safeMargin, MathF.Max(viewport.MinX + safeMargin, viewport.MaxX - safeMargin - panelW));
            y = Math.Clamp(y, viewport.MinY + safeMargin, MathF.Max(viewport.MinY + safeMargin, viewport.MaxY - safeMargin - panelH));

            var rect = new UiScreenRect(x, y, x + panelW, y + panelH);
            var score = 0f;
            foreach (var obs in obstacles) if (obs.Weight > 0f && !obs.Rect.IsEmpty) score += rect.IntersectionArea(obs.Rect) * obs.Weight;
            return new(slot, rect, contentW, rows, score);
        }

        if (preference != ControllerHintsPosition.Auto) return EvaluateSlot(preference);

        ReadOnlySpan<ControllerHintsPosition> candidates =
            [ControllerHintsPosition.Bottom, ControllerHintsPosition.BottomRight, ControllerHintsPosition.TopRight, ControllerHintsPosition.TopLeft, ControllerHintsPosition.BottomLeft, ControllerHintsPosition.Top];

        HintsPlacementResult? best = null, prevClear = null;
        foreach (var c in candidates)
        {
            var eval = EvaluateSlot(c);
            if (previousAutoSlot is { } prev && eval.ResolvedSlot == prev && eval.OverlapScore <= 0.01f) prevClear = eval;
            if (best is null || (eval.OverlapScore <= 0.01f && best.Value.OverlapScore > 0.01f) || (best.Value.OverlapScore > 0.01f && eval.OverlapScore < best.Value.OverlapScore - 1f))
                best = eval;
        }
        return best is { ResolvedSlot: ControllerHintsPosition.Bottom, OverlapScore: <= 0.01f } ? best.Value : prevClear ?? best!.Value;
    }
}
