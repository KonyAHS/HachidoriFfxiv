using System;
using System.Collections.Generic;
using System.Numerics;

namespace HachidoriFfxiv.Rendering;

/// <summary>Managed hit targets in node-local coordinates. Measurements come from the game font.</summary>
public sealed class NativeTextLayout
{
    public readonly record struct Cell(int Index, Vector2 Min, Vector2 Max);
    public delegate Vector2 MeasureSpan(ReadOnlySpan<char> text);
    public IReadOnlyList<Cell> Cells { get; }

    internal NativeTextLayout(IReadOnlyList<Cell> cells) => Cells = cells;

    public static NativeTextLayout Build(string text, float width, float height, int alignment,
        float glyphHeight, float lineAdvance, bool wrap, Func<string, Vector2> measure) =>
        Build(text, width, height, alignment, glyphHeight, lineAdvance, wrap,
            (ReadOnlySpan<char> span) => measure(span.ToString()));

    public static NativeTextLayout Build(string text, float width, float height, int alignment,
        float glyphHeight, float lineAdvance, bool wrap, MeasureSpan measure)
    {
        var cells = new List<Cell>(text.Length);
        var lineRanges = new List<(int Start, int Count, float Width)>(4);
        var textSpan = text.AsSpan();
        var lineStart = 0;
        var lineCellStart = 0;
        var previousWidth = 0f;
        for (var i = 0; i < text.Length;)
        {
            if (text[i] is '\r' or '\n')
            {
                var lineCount = cells.Count - lineCellStart;
                var lineW = lineCount > 0 ? cells[^1].Max.X : 0f;
                lineRanges.Add((lineCellStart, lineCount, lineW));
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                lineStart = ++i;
                lineCellStart = cells.Count;
                previousWidth = 0;
                continue;
            }
            var length = char.IsSurrogatePair(text, i) ? 2 : 1;
            var nextWidth = measure(textSpan.Slice(lineStart, i + length - lineStart)).X;
            if (wrap && nextWidth > width && cells.Count > lineCellStart)
            {
                var lineCount = cells.Count - lineCellStart;
                lineRanges.Add((lineCellStart, lineCount, cells[^1].Max.X));
                lineStart = i;
                lineCellStart = cells.Count;
                previousWidth = 0;
                nextWidth = measure(textSpan.Slice(i, length)).X;
            }
            // A zero-width mark has no independent hover rectangle.
            if (nextWidth > previousWidth)
                cells.Add(new Cell(i, new(previousWidth, 0), new(nextWidth, glyphHeight)));
            previousWidth = nextWidth;
            i += length;
        }
        var lastCount = cells.Count - lineCellStart;
        lineRanges.Add((lineCellStart, lastCount, lastCount > 0 ? cells[^1].Max.X : 0f));

        var contentHeight = glyphHeight + (lineRanges.Count - 1) * lineAdvance;
        var vertical = Math.Clamp(alignment / 3, 0, 2);
        var horizontal = Math.Clamp(alignment % 3, 0, 2);
        var y = Math.Max(0, height - contentHeight) * vertical / 2f;
        for (var l = 0; l < lineRanges.Count; l++)
        {
            var (start, count, lineWidth) = lineRanges[l];
            var x = horizontal == 0 ? 0f : Math.Max(0, width - lineWidth) * horizontal / 2f;
            if (x != 0f || y != 0f)
            {
                var offset = new Vector2(x, y);
                for (var c = start; c < start + count; c++)
                {
                    var cell = cells[c];
                    cells[c] = new Cell(cell.Index, cell.Min + offset, cell.Max + offset);
                }
            }
            y += lineAdvance;
        }
        return new NativeTextLayout(cells);
    }

    public Cell? Hit(Vector2 point)
    {
        foreach (var cell in Cells)
            if (Contains(cell.Min, cell.Max, point)) return cell;
        return null;
    }

    public Cell? HitScreen(Vector2 point, Vector2 origin, Vector2 scale, Vector2 clipMin, Vector2 clipMax)
    {
        if (!float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || scale.X <= 0 || scale.Y <= 0
            || !Contains(clipMin, clipMax, point)) return null;
        if (Hit((point - origin) / scale) is not { } cell) return null;
        var min = Vector2.Max(origin + cell.Min * scale, clipMin);
        var max = Vector2.Min(origin + cell.Max * scale, clipMax);
        return Contains(min, max, point) ? cell with { Min = min, Max = max } : null;
    }

    public static bool Contains(Vector2 min, Vector2 max, Vector2 point) =>
        point.X >= min.X && point.X < max.X && point.Y >= min.Y && point.Y < max.Y;
}
