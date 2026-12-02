using System;
using System.Collections.Generic;
using System.Numerics;

namespace HachidoriFfxiv.Ui;

public enum ControllerHintsPosition
{
    Auto,
    Top,
    Bottom,
    TopRight,
    BottomRight,
    TopLeft,
    BottomLeft,
}

/// <summary>One controller hint pill: a highlighted button/input badge plus its short action label.</summary>
public readonly record struct ControllerHintItem(string Key, string Action);

public readonly record struct UiScreenRect(float MinX, float MinY, float MaxX, float MaxY)
{
    public float Width => MathF.Max(0f, MaxX - MinX);
    public float Height => MathF.Max(0f, MaxY - MinY);
    public bool IsEmpty => MaxX <= MinX || MaxY <= MinY;

    public UiScreenRect Inflate(float pad) => new(MinX - pad, MinY - pad, MaxX + pad, MaxY + pad);

    public float IntersectionArea(UiScreenRect other)
    {
        var dx = MathF.Min(MaxX, other.MaxX) - MathF.Max(MinX, other.MinX);
        if (dx <= 0f)
            return 0f;
        var dy = MathF.Min(MaxY, other.MaxY) - MathF.Max(MinY, other.MinY);
        return dy > 0f ? dx * dy : 0f;
    }
}

public readonly record struct HintsObstacle(UiScreenRect Rect, float Weight);

public readonly record struct HintsRow(int StartIndex, int Count, float Width);

public readonly record struct HintsPlacementResult(
    ControllerHintsPosition ResolvedSlot,
    UiScreenRect PanelRect,
    float ContentWidth,
    IReadOnlyList<HintsRow> Rows,
    float OverlapScore);

/// <summary>
/// Pure chip-wrapping and collision-avoiding placement solver for the controller mode hints panel.
/// Kept free of ImGui/Dalamud types so every wrapping and dialogue-avoidance case is unit-tested.
/// </summary>
public static class ControllerHintsLayout
{
    public static List<HintsRow> WrapItems(IReadOnlyList<float> itemWidths, float maxRowWidth, float gap)
    {
        var rows = new List<HintsRow>();
        if (itemWidths.Count == 0)
            return rows;

        var limit = MathF.Max(1f, maxRowWidth);
        var start = 0;
        var rowW = 0f;
        for (var i = 0; i < itemWidths.Count; i++)
        {
            var w = MathF.Max(0f, itemWidths[i]);
            if (i == start)
            {
                rowW = w;
                continue;
            }

            if (rowW + gap + w <= limit + 0.5f)
            {
                rowW += gap + w;
            }
            else
            {
                rows.Add(new HintsRow(start, i - start, rowW));
                start = i;
                rowW = w;
            }
        }

        rows.Add(new HintsRow(start, itemWidths.Count - start, rowW));
        return rows;
    }

    public static HintsPlacementResult Solve(
        ControllerHintsPosition preference,
        UiScreenRect viewport,
        IReadOnlyList<float> itemWidths,
        float rowHeight,
        float itemGap,
        float rowGap,
        float padX,
        float padY,
        float margin,
        float textScale,
        Func<float, float>? measureHeaderHeight,
        IReadOnlyList<HintsObstacle> obstacles,
        ControllerHintsPosition? previousAutoSlot = null)
    {
        var vpW = MathF.Max(160f, viewport.Width);
        var vpH = MathF.Max(120f, viewport.Height);
        var safeMargin = Math.Clamp(margin, 4f, MathF.Min(vpW, vpH) * 0.1f);
        var maxBarPanelW = MathF.Max(120f, vpW - safeMargin * 2f);
        var wideBarMaxW = MathF.Min(maxBarPanelW, MathF.Max(vpW * 0.84f, 640f * textScale));
        var cornerMaxW = MathF.Min(maxBarPanelW, MathF.Max(260f * textScale, MathF.Min(vpW * 0.34f, 440f * textScale)));

        HintsPlacementResult EvaluateSlot(ControllerHintsPosition slot)
        {
            var isBar = slot is ControllerHintsPosition.Top or ControllerHintsPosition.Bottom;
            var maxPanelW = isBar ? wideBarMaxW : cornerMaxW;
            var maxContentW = MathF.Max(60f, maxPanelW - padX * 2f);

            var rows = WrapItems(itemWidths, maxContentW, itemGap);
            var widestRow = 0f;
            foreach (var r in rows)
                widestRow = MathF.Max(widestRow, r.Width);

            var headerH = measureHeaderHeight?.Invoke(maxContentW) ?? 0f;
            var contentW = headerH > 0f
                ? MathF.Min(maxContentW, MathF.Max(widestRow, MathF.Min(maxContentW, 300f * textScale)))
                : MathF.Min(maxContentW, widestRow);
            var bodyH = rows.Count > 0 ? rows.Count * rowHeight + (rows.Count - 1) * rowGap : 0f;
            var headerGap = headerH > 0f && bodyH > 0f ? rowGap : 0f;
            var panelW = MathF.Min(maxBarPanelW, contentW + padX * 2f);
            var panelH = MathF.Min(vpH - safeMargin * 2f, padY * 2f + headerH + headerGap + bodyH);

            float x;
            float y;
            switch (slot)
            {
                case ControllerHintsPosition.Top:
                    x = viewport.MinX + (vpW - panelW) * 0.5f;
                    y = viewport.MinY + safeMargin;
                    break;
                case ControllerHintsPosition.TopRight:
                    x = viewport.MaxX - safeMargin - panelW;
                    y = viewport.MinY + safeMargin;
                    break;
                case ControllerHintsPosition.TopLeft:
                    x = viewport.MinX + safeMargin;
                    y = viewport.MinY + safeMargin;
                    break;
                case ControllerHintsPosition.BottomRight:
                    x = viewport.MaxX - safeMargin - panelW;
                    y = viewport.MaxY - safeMargin - panelH;
                    break;
                case ControllerHintsPosition.BottomLeft:
                    x = viewport.MinX + safeMargin;
                    y = viewport.MaxY - safeMargin - panelH;
                    break;
                default: // Bottom
                    x = viewport.MinX + (vpW - panelW) * 0.5f;
                    y = viewport.MaxY - safeMargin - panelH;
                    break;
            }

            x = Math.Clamp(x, viewport.MinX + safeMargin, MathF.Max(viewport.MinX + safeMargin, viewport.MaxX - safeMargin - panelW));
            y = Math.Clamp(y, viewport.MinY + safeMargin, MathF.Max(viewport.MinY + safeMargin, viewport.MaxY - safeMargin - panelH));

            var rect = new UiScreenRect(x, y, x + panelW, y + panelH);
            var score = 0f;
            foreach (var obs in obstacles)
            {
                if (obs.Weight <= 0f || obs.Rect.IsEmpty)
                    continue;
                score += rect.IntersectionArea(obs.Rect) * obs.Weight;
            }

            return new HintsPlacementResult(slot, rect, contentW, rows, score);
        }

        if (preference != ControllerHintsPosition.Auto)
            return EvaluateSlot(preference);

        // Priority order for Auto:
        // 1. Bottom-center (slim bar) whenever completely clear of dialogue/stops/popups.
        // 2. Bottom-right corner (right beside FFXIV's Talk box, away from ChatLog and Dalamud's top banner).
        // 3. Top-right corner (completely clear in cutscenes).
        // 4. Top-left corner.
        // 5. Bottom-left corner.
        // 6. Top-center (fallback).
        ReadOnlySpan<ControllerHintsPosition> candidates =
        [
            ControllerHintsPosition.Bottom,
            ControllerHintsPosition.BottomRight,
            ControllerHintsPosition.TopRight,
            ControllerHintsPosition.TopLeft,
            ControllerHintsPosition.BottomLeft,
            ControllerHintsPosition.Top,
        ];

        // Mild stability hysteresis: if the previously chosen auto slot is still completely unobstructed
        // and is already a preferred corner/bar (or Bottom became free again), prefer staying put so
        // moving the dictionary popup slightly left/right does not cause corner-hopping.
        HintsPlacementResult? best = null;
        HintsPlacementResult? prevClear = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            var eval = EvaluateSlot(candidates[i]);
            if (previousAutoSlot is { } prev && eval.ResolvedSlot == prev && eval.OverlapScore <= 0.01f)
                prevClear = eval;

            if (best is null)
            {
                best = eval;
                continue;
            }

            if (eval.OverlapScore <= 0.01f && best.Value.OverlapScore > 0.01f)
            {
                best = eval;
            }
            else if (best.Value.OverlapScore > 0.01f && eval.OverlapScore < best.Value.OverlapScore - 1f)
            {
                best = eval;
            }
        }

        // If Bottom-center is completely clear, prefer it (cleanest when no Talk box is at bottom).
        // Otherwise, if the previous auto corner is still completely clear, stick to it to avoid jitter.
        if (best is { ResolvedSlot: ControllerHintsPosition.Bottom, OverlapScore: <= 0.01f })
            return best.Value;
        if (prevClear is { } sticky)
            return sticky;
        return best!.Value;
    }
}
