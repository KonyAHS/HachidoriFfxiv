using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace HachidoriFfxiv.Rendering;

/// <summary>Managed hit targets in node-local coordinates built from game font measurements.</summary>
public sealed class NativeTextLayout
{
    public readonly record struct Cell(int Index, Vector2 Min, Vector2 Max);
    public delegate Vector2 MeasureSpan(ReadOnlySpan<char> text);
    public IReadOnlyList<Cell> Cells { get; }

    internal NativeTextLayout(IReadOnlyList<Cell> cells) => Cells = cells;

    public static NativeTextLayout Build(string text, float width, float height, int alignment, float glyphHeight, float lineAdvance, bool wrap, Func<string, Vector2> measure) =>
        Build(text, width, height, alignment, glyphHeight, lineAdvance, wrap, (ReadOnlySpan<char> span) => measure(span.ToString()));

    public static NativeTextLayout Build(string text, float width, float height, int alignment, float glyphHeight, float lineAdvance, bool wrap, MeasureSpan measure)
    {
        var cells = new List<Cell>(text.Length);
        var lineRanges = new List<(int Start, int Count, float Width)>(4);
        var textSpan = text.AsSpan();
        int lineStart = 0, lineCellStart = 0;
        var prevW = 0f;
        for (var i = 0; i < text.Length;)
        {
            if (text[i] is '\r' or '\n')
            {
                var lc = cells.Count - lineCellStart;
                lineRanges.Add((lineCellStart, lc, lc > 0 ? cells[^1].Max.X : 0f));
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                lineStart = ++i; lineCellStart = cells.Count; prevW = 0;
                continue;
            }
            var len = char.IsSurrogatePair(text, i) ? 2 : 1;
            var nextW = measure(textSpan.Slice(lineStart, i + len - lineStart)).X;
            if (wrap && nextW > width && cells.Count > lineCellStart)
            {
                lineRanges.Add((lineCellStart, cells.Count - lineCellStart, cells[^1].Max.X));
                lineStart = i; lineCellStart = cells.Count; prevW = 0;
                nextW = measure(textSpan.Slice(i, len)).X;
            }
            if (nextW > prevW) cells.Add(new(i, new(prevW, 0), new(nextW, glyphHeight)));
            prevW = nextW; i += len;
        }
        var lastCount = cells.Count - lineCellStart;
        lineRanges.Add((lineCellStart, lastCount, lastCount > 0 ? cells[^1].Max.X : 0f));

        var contentH = glyphHeight + (lineRanges.Count - 1) * lineAdvance;
        int vert = Math.Clamp(alignment / 3, 0, 2), horiz = Math.Clamp(alignment % 3, 0, 2);
        var y = Math.Max(0, height - contentH) * vert / 2f;
        foreach (var (start, count, lineW) in lineRanges)
        {
            var x = horiz == 0 ? 0f : Math.Max(0, width - lineW) * horiz / 2f;
            if (x != 0f || y != 0f)
            {
                var off = new Vector2(x, y);
                for (var c = start; c < start + count; c++) cells[c] = new(cells[c].Index, cells[c].Min + off, cells[c].Max + off);
            }
            y += lineAdvance;
        }
        return new(cells);
    }

    public Cell? Hit(Vector2 point)
    {
        for (var i = 0; i < Cells.Count; i++)
        {
            var c = Cells[i];
            if (Contains(c.Min, c.Max, point)) return c;
        }
        return null;
    }

    public Cell? HitScreen(Vector2 point, Vector2 origin, Vector2 scale, Vector2 clipMin, Vector2 clipMax)
    {
        if (!float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || scale.X <= 0 || scale.Y <= 0 || !Contains(clipMin, clipMax, point)) return null;
        if (Hit((point - origin) / scale) is not { } cell) return null;
        var (min, max) = (Vector2.Max(origin + cell.Min * scale, clipMin), Vector2.Min(origin + cell.Max * scale, clipMax));
        return Contains(min, max, point) ? cell with { Min = min, Max = max } : null;
    }

    public static bool Contains(Vector2 min, Vector2 max, Vector2 point) => point.X >= min.X && point.X < max.X && point.Y >= min.Y && point.Y < max.Y;
}

internal static class NativeChatLayout
{
    public static IReadOnlyList<(string Text, NativeTextLayout Layout)> Build(ReadOnlySpan<byte> text,
        float width, float height, int alignment, float glyphHeight, float lineAdvance, bool bottomAligned,
        Func<ReadOnlySpan<byte>, float> measure, float visibleTop = 0f, float visibleHeight = -1f)
    {
        var lineBounds = new List<(int Start, int End)>(32);
        var lineStart = 0;
        foreach (var entry in new ReadOnlySeStringSpan(text).GetOffsetEnumerator())
        {
            var offset = entry.Offset;
            var payload = entry.Payload;
            if (payload.Type == ReadOnlySePayloadType.Macro && payload.MacroCode == MacroCode.NewLine)
            {
                lineBounds.Add((lineStart, offset));
                lineStart = offset + payload.EnvelopeByteLength;
                continue;
            }
            if (payload.Type != ReadOnlySePayloadType.Text) continue;
            var bytes = payload.Body;
            var i = 0;
            while (i < bytes.Length)
            {
                var rel = bytes[i..].IndexOfAny((byte)'\r', (byte)'\n');
                if (rel < 0) break;
                i += rel;
                var breakStart = offset + i;
                i += bytes[i] == '\r' && i + 1 < bytes.Length && bytes[i + 1] == '\n' ? 2 : 1;
                lineBounds.Add((lineStart, breakStart));
                lineStart = offset + i;
            }
        }
        if (lineStart < text.Length) lineBounds.Add((lineStart, text.Length));

        var parts = new List<(string, NativeTextLayout)>();
        if (lineBounds.Count == 0 || lineAdvance <= 0f) return parts;
        float viewTop = Math.Max(0f, visibleTop), viewHeight = visibleHeight > 0f ? Math.Min(height - viewTop, visibleHeight) : height;
        if (viewHeight <= 0f) return parts;

        int visibleCount = Math.Min(lineBounds.Count, (int)Math.Ceiling(viewHeight / lineAdvance)), firstRow = bottomAligned ? lineBounds.Count - visibleCount : 0, horiz = Math.Clamp(alignment % 3, 0, 2);
        var contentH = glyphHeight + (visibleCount - 1) * lineAdvance;
        float y = bottomAligned ? viewTop + viewHeight - contentH : viewTop + Math.Max(0, viewHeight - contentH) * Math.Clamp(alignment / 3, 0, 2) / 2f, viewBottom = viewTop + viewHeight;

        var glyphs = new List<(int Index, int Start, int End)>(64);
        var plain = new StringBuilder(128);
        Span<char> utf16 = stackalloc char[2];
        for (var i = firstRow; i < firstRow + visibleCount && y < viewBottom; i++, y += lineAdvance)
        {
            var bound = lineBounds[i];
            var lineSlice = text[bound.Start..bound.End];
            if (lineSlice.IsEmpty) continue;
            plain.Clear();
            glyphs.Clear();
            var hasJapanese = false;
            foreach (var entry in new ReadOnlySeStringSpan(lineSlice).GetOffsetEnumerator())
            {
                var payload = entry.Payload;
                if (payload.Type != ReadOnlySePayloadType.Text) continue;
                var offset = entry.Offset;
                var bytes = payload.Body;
                for (var p = 0; p < bytes.Length;)
                {
                    var start = offset + p;
                    Rune.DecodeFromUtf8(bytes[p..], out var rune, out var consumed);
                    p += consumed;
                    if (!hasJapanese && Japanese.IsJapanese(rune.Value)) hasJapanese = true;
                    glyphs.Add((plain.Length, start, offset + p));
                    plain.Append(utf16[..rune.EncodeToUtf16(utf16)]);
                }
            }
            if (!hasJapanese || glyphs.Count == 0) continue;

            var lineText = plain.ToString();
            var x = horiz == 0 ? 0 : Math.Max(0, width - measure(lineSlice)) * horiz / 2f;
            var cells = new List<NativeTextLayout.Cell>(glyphs.Count);
            int prevEnd = 0; float right = 0f;
            for (var gi = 0; gi < glyphs.Count; gi++)
            {
                var g = glyphs[gi];
                var left = g.Start == prevEnd ? right : measure(lineSlice[..g.Start]);
                right = measure(lineSlice[..g.End]);
                prevEnd = g.End;
                if (right > left) cells.Add(new(g.Index, new(x + left, y), new(x + right, y + glyphHeight)));
            }
            if (cells.Count > 0) parts.Add((lineText, new NativeTextLayout(cells)));
        }
        return parts;
    }
}
