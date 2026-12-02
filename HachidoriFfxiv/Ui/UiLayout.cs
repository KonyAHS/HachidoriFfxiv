using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace HachidoriFfxiv.Ui;

/// <summary>
/// Responsive ImGui layout helpers that track Dalamud's actual rendered font size
/// (both global UI scale and custom Dalamud font-size overrides) so text, buttons,
/// inputs, tables, and cards stay inside bounds at any text size.
/// </summary>
internal static class UiLayout
{
    private const float BaseDalamudFontPx = 17f;

    // Tracks nested container inner right edges (e.g. ConfigStyle.Card) on the draw thread
    // so FlowSameLine wraps cleanly inside card borders rather than overshooting to the window edge.
    private static readonly Stack<float> ContentRightEdgeStack = new(4);

    /// <summary>
    /// Effective scale factor reflecting whichever is larger: Dalamud's <see cref="ImGuiHelpers.GlobalScale"/>
    /// or the current font size relative to Dalamud's 17 px default.
    /// </summary>
    public static float TextScale
    {
        get
        {
            var global = MathF.Max(0.5f, ImGuiHelpers.GlobalScale);
            var font = ImGui.GetFontSize();
            return font > 1f ? MathF.Max(global, font / BaseDalamudFontPx) : global;
        }
    }

    public static void PushContentRightEdge(float screenX) => ContentRightEdgeStack.Push(screenX);

    public static void PopContentRightEdge()
    {
        if (ContentRightEdgeStack.Count > 0)
            ContentRightEdgeStack.Pop();
    }

    /// <summary>Screen-space X coordinate of the active container's right content boundary.</summary>
    public static float CurrentContentRightScreenX =>
        ContentRightEdgeStack.Count > 0
            ? ContentRightEdgeStack.Peek()
            : ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;

    /// <summary>Returns the visible portion of an ImGui label (stripping any <c>##id</c> suffix).</summary>
    public static ReadOnlySpan<char> VisibleLabel(string label)
    {
        if (string.IsNullOrEmpty(label))
            return ReadOnlySpan<char>.Empty;
        var idx = label.IndexOf("##", StringComparison.Ordinal);
        return idx >= 0 ? label.AsSpan(0, idx) : label.AsSpan();
    }

    public static float CalcLabelWidth(string label)
    {
        var visible = VisibleLabel(label);
        return visible.IsEmpty ? 0f : ImGui.CalcTextSize(visible).X;
    }

    public static float ButtonWidth(string label, float extraPad = 0f) =>
        CalcLabelWidth(label) + ImGui.GetStyle().FramePadding.X * 2f + extraPad;

    public static float SmallButtonWidth(string label, float extraPad = 0f) =>
        CalcLabelWidth(label) + ImGui.GetStyle().FramePadding.X * 2f + extraPad;

    public static float CheckboxWidth(string label)
    {
        var textW = CalcLabelWidth(label);
        return ImGui.GetFrameHeight() + (textW > 0f ? ImGui.GetStyle().ItemInnerSpacing.X + textW : 0f);
    }

    public static float RadioButtonWidth(string label) => CheckboxWidth(label);

    /// <summary>
    /// Computes an item width for a widget whose label is rendered to its right (Combo, Slider, InputText)
    /// so widget + label + optional help marker stay within the active container width.
    /// </summary>
    public static float LabeledControlWidth(string label, float preferredBasePx, float minBasePx = 110f, bool hasHelpMarker = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var textScale = TextScale;
        var style = ImGui.GetStyle();
        var avail = MathF.Max(60f * scale, CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X);

        var labelW = CalcLabelWidth(label);
        var rightReserve = labelW > 0f ? style.ItemInnerSpacing.X + labelW : 0f;
        if (hasHelpMarker)
            rightReserve += style.ItemSpacing.X + ImGui.CalcTextSize("(?)").X;

        var preferred = preferredBasePx * textScale;
        var minW = MathF.Min(minBasePx * scale, avail * 0.45f);
        var maxFitting = avail - rightReserve - 4f * scale;
        if (maxFitting < minW)
            return MathF.Max(minW, MathF.Min(preferred, avail * 0.55f));
        return Math.Clamp(preferred, minW, maxFitting);
    }

    /// <summary>
    /// Computes a fixed table column width that expands with <see cref="TextScale"/> and guarantees
    /// all sample strings fit without clipping.
    /// </summary>
    public static float ColumnWidth(float minBasePx, float extraPadBasePx = 16f, params string[] samples)
    {
        var width = minBasePx * TextScale;
        var pad = extraPadBasePx * ImGuiHelpers.GlobalScale;
        foreach (var sample in samples)
        {
            if (!string.IsNullOrEmpty(sample))
                width = MathF.Max(width, ImGui.CalcTextSize(sample).X + pad);
        }
        return width;
    }

    /// <summary>
    /// Places the next widget on the same line as the previous widget only if <paramref name="nextItemWidth"/>
    /// fits within the active container's right boundary; otherwise wraps cleanly onto the next row.
    /// </summary>
    public static bool FlowSameLine(float nextItemWidth, float spacing = -1f)
    {
        var gap = spacing >= 0f ? spacing : ImGui.GetStyle().ItemSpacing.X;
        var lastRight = ImGui.GetItemRectMax().X;
        var rightEdge = CurrentContentRightScreenX;
        if (lastRight + gap + nextItemWidth <= rightEdge + 0.5f)
        {
            ImGui.SameLine(0f, gap);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Chooses how many equal-width columns fit inside <paramref name="availWidth"/> given a minimum
    /// column width scaled by <see cref="TextScale"/>.
    /// </summary>
    public static int FitColumns(float availWidth, int maxCols, float minColBasePx, float gapPx)
    {
        if (maxCols <= 1)
            return 1;
        var minCol = minColBasePx * TextScale;
        for (var cols = maxCols; cols >= 2; cols--)
        {
            var colW = (availWidth - gapPx * (cols - 1)) / cols;
            if (colW >= minCol)
                return cols;
        }
        return 1;
    }

    /// <summary>Truncates <paramref name="text"/> with an ellipsis so it fits inside <paramref name="maxWidth"/>.</summary>
    public static string TruncateToWidth(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0f || ImGui.CalcTextSize(text).X <= maxWidth || text.Length <= 2)
            return text;
        var ellipsisW = ImGui.CalcTextSize("…").X;
        if (ellipsisW >= maxWidth)
            return "…";
        var lo = 1;
        var hi = text.Length - 1;
        var best = 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var w = ImGui.CalcTextSize(text.AsSpan(0, mid)).X + ellipsisW;
            if (w <= maxWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return text[..best] + "…";
    }
}
