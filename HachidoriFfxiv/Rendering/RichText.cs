using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;

namespace HachidoriFfxiv.Rendering;

/// <summary>A font rasterised at <see cref="Scale"/> times its ladder's base size.</summary>
public readonly record struct SizedFontRung(ImFontPtr Font, float Scale);

/// <summary>A styled piece of inline text.</summary>
public sealed class RichRun
{
    public string Text = string.Empty;
    public uint Color;        // 0: the theme's text colour
    public float Scale = 1f;
    public bool Bold;
    public bool Underline;
    public bool Strike;
    public uint Background;   // with Chip: the chip's fill
    public bool Chip;         // an unbreakable rounded label
    public uint ChipBorder;   // with Chip: an outline colour, or 0
    public float ChipRadiusEm = 0.3f; // with Chip: corner radius in ems of the run
    public uint RubyColor;    // furigana colour; 0: the run's colour
    public string? Ruby;      // furigana drawn above this run (unbreakable)
    public bool Link;
}

/// <summary>
/// A paragraph: inline runs laid out together and scanned as one string, so a lookup
/// can start anywhere and run across style changes.
/// </summary>
public sealed class RichBlock
{
    public DictionaryImage? Image { get; init; }
    public readonly List<RichRun> Runs = new();
    public float IndentEm;
    public string? Marker;
    public float MarginTopEm;

    private string? scanText;
    internal Layout? CachedLayout;

    /// <summary>Where the block was last drawn (screen) and on which ImGui frame; for controller navigation.</summary>
    public System.Numerics.Vector2 LastOrigin { get; internal set; }
    public int LastDrawnFrame { get; internal set; } = -1;

    public string ScanText
    {
        get
        {
            if (scanText is null)
            {
                var sb = new StringBuilder();
                foreach (var run in Runs)
                    sb.Append(run.Text);
                scanText = sb.ToString();
            }

            return scanText;
        }
    }

    public bool IsEmpty => Image is null && Runs.TrueForAll(r => r.Text.Length == 0);

    public RichBlock Add(string text, uint color = 0, float scale = 1f, bool bold = false)
    {
        if (text.Length > 0)
        {
            Runs.Add(new RichRun { Text = text, Color = color, Scale = scale, Bold = bold });
            scanText = null;
            CachedLayout = null;
        }

        return this;
    }

    public RichBlock Add(RichRun run)
    {
        Runs.Add(run);
        scanText = null;
        CachedLayout = null;
        return this;
    }

    internal sealed class Layout
    {
        public float Width;
        public float BaseSize;
        public nint Font;
        public int LadderVersion;
        public float Height;
        public readonly List<Glyph> Glyphs = new();
        public readonly List<Line> Lines = new();
        public readonly List<Decoration> Decorations = new();
        public readonly List<Segment> Segments = new();
    }

    internal struct Glyph
    {
        public int CharIndex;
        public int Length;
        public int Line;
        public float X;
        public float W;
        public float Size;
    }

    internal struct Line
    {
        public float Top;
        public float Height;
        public float RubyHeight;
    }

    /// <summary>A chip background or ruby, drawn per unit.</summary>
    internal struct Decoration
    {
        public int Run;
        public int Line;
        public float X;
        public float W;
        public float Size;
        public float RubyWidth;
        public ImFontPtr RubyFont;
        public float RubySize;
    }

    /// <summary>Consecutive glyphs of one run on one line, drawn with a single AddText.</summary>
    internal struct Segment
    {
        public int Run;
        public int Line;
        public float X;
        public float Width;
        public float Size;
        public ImFontPtr Font;
        public int CharStart;
        public int CharEnd;
        public string Text;
    }
}

/// <summary>Result of hovering a block: the scanned character and its rectangle on screen.</summary>
public readonly record struct TextHit(RichBlock Block, int CharIndex, Vector2 Min, Vector2 Max);

public static unsafe class RichText
{
    private const float LineSpacing = 1.3f;
    private const float RubyScale = 0.5f;
    private const float ChipPadEm = 0.35f;
    private readonly record struct CachedRung(ImFontPtr Font, float Scale, float LogScale);
    private static readonly Dictionary<(nint Font, int Codepoint), float> Advances = new();
    private static Dictionary<nint, CachedRung[]> ladders = new();
    private static int ladderVersion;

    public static uint DefaultLinkColor => 0xFFF5B06A; // ABGR: soft blue

    /// <summary>Links in popups follow the popup theme; elsewhere the default.</summary>
    public static uint LinkColor { get; set; } = DefaultLinkColor;

    private static uint contrastBackground;
    private static uint contrastText;
    private static readonly Dictionary<uint, uint> Readable = new();

    /// <summary>
    /// The opaque background (ABGR) explicit text colours must stay readable on, and the colour
    /// to pull them towards; 0 turns the check off. Dictionaries pick colours for one background
    /// (usually dark), which can vanish on another theme's.
    /// </summary>
    public static void SetContrast(uint background, uint text)
    {
        if (background == contrastBackground && text == contrastText)
            return;
        contrastBackground = background;
        contrastText = text;
        Readable.Clear();
    }

    public static (uint Background, uint Text) Contrast => (contrastBackground, contrastText);

    private const float MinimumContrast = 4.5f; // WCAG AA for body text

    /// <summary>The colour, moved towards the theme's text colour until it reads on the background.</summary>
    public static uint ReadableColor(uint color)
    {
        if (contrastBackground == 0 || color == 0)
            return color;
        if (Readable.TryGetValue(color, out var cached))
            return cached;
        var result = color;
        for (var step = 1; step <= 10 && ContrastRatio(result, contrastBackground) < MinimumContrast; step++)
            result = Lerp(color, contrastText, step / 10f);
        if (Readable.Count > 512)
            Readable.Clear();
        return Readable[color] = result;
    }

    private static float Channel(uint abgr, int shift)
    {
        var c = ((abgr >> shift) & 255) / 255f;
        return c <= 0.03928f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    private static float Luminance(uint abgr) => 0.2126f * Channel(abgr, 0) + 0.7152f * Channel(abgr, 8) + 0.0722f * Channel(abgr, 16);

    private static float ContrastRatio(uint a, uint b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
    }

    private static uint Lerp(uint a, uint b, float t)
    {
        uint Mix(int shift) => (uint)MathF.Round(((a >> shift) & 255) * (1 - t) + ((b >> shift) & 255) * t) << shift;
        return Mix(0) | Mix(8) | Mix(16) | (a & 0xFF000000);
    }

    /// <summary>Sets the sized fonts for each base font; a change invalidates cached layouts and advances.</summary>
    public static void SetFontLadders(Dictionary<nint, SizedFontRung[]> next)
    {
        var same = next.Count == ladders.Count;
        foreach (var (font, rungs) in next)
        {
            same = same && ladders.TryGetValue(font, out var old) && SameRungs(rungs, old);
            if (!same)
                break;
        }

        if (same)
            return;

        var built = new Dictionary<nint, CachedRung[]>(next.Count);
        foreach (var (font, rungs) in next)
        {
            var cached = new CachedRung[rungs.Length];
            for (var i = 0; i < rungs.Length; i++)
                cached[i] = new CachedRung(rungs[i].Font, rungs[i].Scale, MathF.Log(rungs[i].Scale));
            built[font] = cached;
        }
        ladders = built;
        ladderVersion++;
        Advances.Clear();
    }

    private static bool SameRungs(SizedFontRung[] a, CachedRung[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
        {
            if ((nint)a[i].Font.Handle != (nint)b[i].Font.Handle || a[i].Scale != b[i].Scale)
                return false;
        }

        return true;
    }

    /// <summary>
    /// The font and exact size to draw <paramref name="size"/> with: the nearest font rasterised for the
    /// current base font, snapped to its native size so glyphs are not resampled. Without one, the current font.
    /// </summary>
    public static (ImFontPtr Font, float Size) Sized(float size)
    {
        var font = ImGui.GetFont();
        if (!ladders.TryGetValue((nint)font.Handle, out var rungs) || rungs.Length == 0)
            return (font, size);
        var baseSize = ImGui.GetFontSize();
        var wanted = MathF.Log(size / baseSize);
        var best = rungs[0];
        var bestDist = MathF.Abs(best.LogScale - wanted);
        for (var i = 1; i < rungs.Length; i++)
        {
            var d = MathF.Abs(rungs[i].LogScale - wanted);
            if (d < bestDist)
            {
                bestDist = d;
                best = rungs[i];
            }
        }

        return (best.Font, baseSize * best.Scale);
    }

    /// <summary>
    /// Draws a block at the cursor, advances the cursor, and reports the character under the mouse.
    /// <paramref name="highlight"/> is a [start, end) range in <see cref="RichBlock.ScanText"/>.
    /// </summary>
    public static TextHit? Draw(RichBlock block, float width, (int Start, int End)? highlight = null, bool hitTest = true)
    {
        var font = ImGui.GetFont();
        var baseSize = ImGui.GetFontSize();
        width = MathF.Max(width, baseSize * 2);
        var layout = block.CachedLayout;
        var fontId = (nint)font.Handle;
        if (layout is null || layout.Font != fontId || MathF.Abs(layout.Width - width) > 0.5f || MathF.Abs(layout.BaseSize - baseSize) > 0.01f || layout.LadderVersion != ladderVersion)
        {
            layout = BuildLayout(block, fontId, baseSize, width);
            block.CachedLayout = layout;
        }

        var origin = ImGui.GetCursorScreenPos() + new Vector2(0, block.MarginTopEm * baseSize);
        block.LastOrigin = origin;
        block.LastDrawnFrame = ImGui.GetFrameCount();
        var drawList = ImGui.GetWindowDrawList();
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);

        // Marker (list bullet) in the indent gutter, on the first line.
        if (!string.IsNullOrEmpty(block.Marker) && layout.Lines.Count > 0)
        {
            var markerWidth = Measure(font, fontId, baseSize, block.Marker);
            var first = layout.Lines[0];
            var x = origin.X + block.IndentEm * baseSize - markerWidth - baseSize * 0.25f;
            var y = origin.Y + first.Top + first.RubyHeight + (first.Height - first.RubyHeight - baseSize) * 0.5f;
            drawList.AddText(font, baseSize, new Vector2(x, y), ImGui.GetColorU32(ImGuiCol.TextDisabled), block.Marker);
        }

        // Chip backgrounds.
        foreach (var deco in layout.Decorations)
        {
            var run = block.Runs[deco.Run];
            if (!run.Chip)
                continue;
            var line = layout.Lines[deco.Line];
            var top = origin.Y + line.Top + line.RubyHeight + (line.Height - line.RubyHeight - deco.Size * LineSpacing) * 0.5f;
            var min = new Vector2(origin.X + deco.X, top + deco.Size * 0.08f);
            var max = new Vector2(origin.X + deco.X + deco.W, top + deco.Size * LineSpacing - deco.Size * 0.08f);
            var rounding = MathF.Min(deco.Size * run.ChipRadiusEm, (max.Y - min.Y) * 0.5f);
            if (run.Background != 0)
                drawList.AddRectFilled(min, max, run.Background, rounding);
            if (run.ChipBorder != 0)
                drawList.AddRect(min, max, run.ChipBorder, rounding, ImDrawFlags.None, MathF.Max(1f, deco.Size / 14f));
        }

        // Highlight of the scanned word.
        if (highlight is { } hl && hl.End > hl.Start)
        {
            var color = ImGui.GetColorU32(ImGuiCol.TextSelectedBg);
            foreach (var glyph in layout.Glyphs)
            {
                if (glyph.CharIndex < hl.Start || glyph.CharIndex >= hl.End)
                    continue;
                var line = layout.Lines[glyph.Line];
                var min = new Vector2(origin.X + glyph.X, origin.Y + line.Top + line.RubyHeight);
                var max = new Vector2(origin.X + glyph.X + glyph.W, origin.Y + line.Top + line.Height);
                drawList.AddRectFilled(min, max, color, 2f);
            }
        }

        // Text.
        var segments = layout.Segments;
        for (var s = 0; s < segments.Count; s++)
        {
            var seg = segments[s];
            var run = block.Runs[seg.Run];
            var line = layout.Lines[seg.Line];
            var y = origin.Y + line.Top + line.RubyHeight + (line.Height - line.RubyHeight - seg.Size) * 0.6f;
            var pos = new Vector2(origin.X + seg.X + (run.Chip ? seg.Size * ChipPadEm : 0), y);
            var color = run.Color != 0 ? (run.Chip ? run.Color : ReadableColor(run.Color)) : run.Link ? ReadableColor(LinkColor) : textColor;
            drawList.AddText(seg.Font, seg.Size, pos, color, seg.Text);
            if (run.Bold)
                drawList.AddText(seg.Font, seg.Size, pos + new Vector2(MathF.Max(1f, MathF.Round(seg.Size / 28f)), 0), color, seg.Text);
            if (run.Underline || run.Strike)
            {
                var ly = run.Strike ? y + seg.Size * 0.55f : y + seg.Size * 1.02f;
                drawList.AddLine(new Vector2(pos.X, ly), new Vector2(pos.X + seg.Width, ly), color, MathF.Max(1f, seg.Size / 18f));
            }
        }

        // Ruby (furigana).
        var decos = layout.Decorations;
        for (var d = 0; d < decos.Count; d++)
        {
            var deco = decos[d];
            var run = block.Runs[deco.Run];
            if (string.IsNullOrEmpty(run.Ruby))
                continue;
            var line = layout.Lines[deco.Line];
            var x = origin.X + deco.X + (deco.W - deco.RubyWidth) * 0.5f;
            var baseTop = origin.Y + line.Top + line.RubyHeight + (line.Height - line.RubyHeight - deco.Size) * 0.6f;
            drawList.AddText(deco.RubyFont, deco.RubySize, new Vector2(x, baseTop - deco.RubySize * 1.05f),
                ReadableColor(run.RubyColor != 0 ? run.RubyColor : run.Color) is var ruby && ruby != 0 ? ruby : textColor, run.Ruby);
        }

        var size = new Vector2(width, layout.Height + block.MarginTopEm * baseSize);
        ImGui.Dummy(size);

        if (!hitTest || !ImGui.IsWindowHovered(ImGuiHoveredFlags.None))
            return null;
        var mouse = ImGui.GetMousePos();
        if (mouse.X < origin.X || mouse.Y < origin.Y || mouse.X > origin.X + width || mouse.Y > origin.Y + layout.Height)
            return null;
        foreach (var glyph in layout.Glyphs)
        {
            var line = layout.Lines[glyph.Line];
            var min = new Vector2(origin.X + glyph.X, origin.Y + line.Top);
            var max = new Vector2(origin.X + glyph.X + glyph.W, origin.Y + line.Top + line.Height);
            if (mouse.X >= min.X && mouse.X < max.X && mouse.Y >= min.Y && mouse.Y < max.Y)
                return new TextHit(block, glyph.CharIndex, min with { Y = min.Y + line.RubyHeight }, max);
        }

        return null;
    }

    /// <summary>Screen rectangles of each glyph of a block drawn on the previous frame or this one, in text order.</summary>
    public static List<(int Index, Vector2 Min, Vector2 Max)> GlyphRects(RichBlock block)
    {
        var result = new List<(int, Vector2, Vector2)>();
        var layout = block.CachedLayout;
        if (layout is null || block.LastDrawnFrame < ImGui.GetFrameCount() - 1)
            return result;
        foreach (var g in layout.Glyphs)
        {
            var line = layout.Lines[g.Line];
            result.Add((g.CharIndex,
                block.LastOrigin + new Vector2(g.X, line.Top + line.RubyHeight),
                block.LastOrigin + new Vector2(g.X + g.W, line.Top + line.Height)));
        }

        return result;
    }

    public static float Measure(ImFontPtr font, float size, string text) => Measure(font, (nint)font.Handle, size, text);

    private static float Measure(ImFontPtr font, nint fontId, float size, string text)
    {
        var w = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }

            w += Advance(font, fontId, cp) * size;
        }

        return w;
    }

    /// <summary>Glyph advance for a 1px font (multiply by the size).</summary>
    private static float Advance(ImFontPtr font, nint fontId, int codepoint)
    {
        if (Advances.TryGetValue((fontId, codepoint), out var advance))
            return advance;
        if (Advances.Count > 50_000)
            Advances.Clear();
        if (codepoint <= 0xFFFF)
        {
            advance = font.GetCharAdvance((ushort)codepoint) / font.FontSize;
        }
        else
        {
            var size = ImGui.CalcTextSizeA(font, font.FontSize, float.MaxValue, 0f, char.ConvertFromUtf32(codepoint), out _);
            advance = size.X / font.FontSize;
        }

        Advances[(fontId, codepoint)] = advance;
        return advance;
    }

    private static bool IsWordChar(int cp) =>
        cp < 0x2E80 && !char.IsWhiteSpace((char)Math.Min(cp, 0xFFFF)) && cp != '\n';

    private struct Unit
    {
        public int Run;
        public int Start; // in run text
        public int End;
        public bool Atomic;
        public bool Space;
        public bool Newline;
        public float W;
    }

    private static RichBlock.Layout BuildLayout(RichBlock block, nint fontId, float baseSize, float width)
    {
        var layout = new RichBlock.Layout { Width = width, BaseSize = baseSize, Font = fontId, LadderVersion = ladderVersion };
        var units = new List<Unit>();
        var runOffsets = new int[block.Runs.Count];
        var offset = 0;
        for (var r = 0; r < block.Runs.Count; r++)
        {
            runOffsets[r] = offset;
            var run = block.Runs[r];
            var text = run.Text;
            offset += text.Length;
            var (runFont, size) = Sized(baseSize * run.Scale);
            var runFontId = (nint)runFont.Handle;
            if (text.Length == 0)
                continue;
            if (run.Chip || run.Ruby is not null)
            {
                var w = Measure(runFont, runFontId, size, text);
                if (run.Ruby is not null)
                {
                    var (rubyFont, rubySize) = Sized(size * RubyScale);
                    w = MathF.Max(w, Measure(rubyFont, rubySize, run.Ruby));
                }

                if (run.Chip)
                    w += size * ChipPadEm * 2;
                units.Add(new Unit { Run = r, Start = 0, End = text.Length, Atomic = true, W = w });
                continue;
            }

            var i = 0;
            while (i < text.Length)
            {
                int cp = text[i];
                var len = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
                if (len == 2)
                    cp = char.ConvertToUtf32(text[i], text[i + 1]);
                if (cp == '\n')
                {
                    units.Add(new Unit { Run = r, Start = i, End = i + 1, Newline = true });
                    i++;
                    continue;
                }

                if (char.IsWhiteSpace((char)Math.Min(cp, 0xFFFF)))
                {
                    units.Add(new Unit { Run = r, Start = i, End = i + len, Space = true, W = Advance(runFont, runFontId, cp) * size });
                    i += len;
                    continue;
                }

                if (!IsWordChar(cp))
                {
                    units.Add(new Unit { Run = r, Start = i, End = i + len, W = Advance(runFont, runFontId, cp) * size });
                    i += len;
                    continue;
                }

                var start = i;
                var w2 = 0f;
                while (i < text.Length)
                {
                    int c = text[i];
                    var l = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
                    if (l == 2)
                        c = char.ConvertToUtf32(text[i], text[i + 1]);
                    if (!IsWordChar(c))
                        break;
                    w2 += Advance(runFont, runFontId, c) * size;
                    i += l;
                }

                units.Add(new Unit { Run = r, Start = start, End = i, W = w2 });
            }
        }

        var indent = block.IndentEm * baseSize;
        var lineIndex = 0;
        var x = indent;
        var lineHasContent = false;
        var lineMaxSize = baseSize;
        var lineHasRuby = false;
        var lines = layout.Lines;
        float top = 0;

        void FinishLine()
        {
            var height = lineMaxSize * LineSpacing;
            var ruby = lineHasRuby ? lineMaxSize * RubyScale * 1.1f : 0f;
            lines.Add(new RichBlock.Line { Top = top, Height = height + ruby, RubyHeight = ruby });
            top += height + ruby;
            lineIndex++;
            x = indent;
            lineHasContent = false;
            lineMaxSize = baseSize;
            lineHasRuby = false;
        }

        void PlaceGlyphs(Unit unit, bool breakAnywhere)
        {
            var run = block.Runs[unit.Run];
            var (runFont, size) = Sized(baseSize * run.Scale);
            var runFontId = (nint)runFont.Handle;
            var text = run.Text;
            if (unit.Atomic)
            {
                ImFontPtr rubyFont = default;
                float rubySize = 0f, rubyWidth = 0f;
                if (!string.IsNullOrEmpty(run.Ruby))
                {
                    (rubyFont, rubySize) = Sized(size * RubyScale);
                    rubyWidth = Measure(rubyFont, rubySize, run.Ruby);
                }
                layout.Decorations.Add(new RichBlock.Decoration
                {
                    Run = unit.Run,
                    Line = lineIndex,
                    X = x,
                    W = unit.W,
                    Size = size,
                    RubyFont = rubyFont,
                    RubySize = rubySize,
                    RubyWidth = rubyWidth,
                });
                // Ruby/chip glyphs share the unit's width evenly for hit testing.
                var count = 0;
                for (var i = unit.Start; i < unit.End; i += char.IsHighSurrogate(text[i]) && i + 1 < unit.End ? 2 : 1)
                    count++;
                var each = unit.W / Math.Max(1, count);
                var gx = x;
                for (var i = unit.Start; i < unit.End;)
                {
                    var l = char.IsHighSurrogate(text[i]) && i + 1 < unit.End ? 2 : 1;
                    layout.Glyphs.Add(new RichBlock.Glyph { CharIndex = runOffsets[unit.Run] + i, Length = l, Line = lineIndex, X = gx, W = each, Size = size });
                    gx += each;
                    i += l;
                }

                x += unit.W;
                lineMaxSize = MathF.Max(lineMaxSize, size);
                lineHasRuby |= run.Ruby is not null;
                lineHasContent = true;
                return;
            }

            for (var i = unit.Start; i < unit.End;)
            {
                int cp = text[i];
                var l = char.IsHighSurrogate(text[i]) && i + 1 < unit.End ? 2 : 1;
                if (l == 2)
                    cp = char.ConvertToUtf32(text[i], text[i + 1]);
                var w = Advance(runFont, runFontId, cp) * size;
                if (breakAnywhere && lineHasContent && x + w > width)
                    FinishLine();
                layout.Glyphs.Add(new RichBlock.Glyph { CharIndex = runOffsets[unit.Run] + i, Length = l, Line = lineIndex, X = x, W = w, Size = size });
                x += w;
                lineMaxSize = MathF.Max(lineMaxSize, size);
                lineHasContent = true;
                i += l;
            }
        }

        foreach (var unit in units)
        {
            if (unit.Newline)
            {
                FinishLine();
                continue;
            }

            if (unit.Space && !lineHasContent)
            {
                continue;
            }

            if (lineHasContent && x + unit.W > width && !unit.Space)
                FinishLine();
            PlaceGlyphs(unit, !unit.Atomic && unit.W > width - indent);
        }

        if (lineHasContent || lines.Count == 0)
            FinishLine();
        layout.Height = top;

        // Segments: consecutive glyphs of the same run on the same line.
        var scanText = block.ScanText;
        RichBlock.Segment? current = null;
        var runOf = new int[offset + 1];
        for (var r = 0; r < block.Runs.Count; r++)
        {
            for (var i = 0; i < block.Runs[r].Text.Length; i++)
                runOf[runOffsets[r] + i] = r;
        }

        void AddFinalizedSegment(RichBlock.Segment seg)
        {
            seg.Text = scanText.Substring(seg.CharStart, seg.CharEnd - seg.CharStart);
            seg.Font = Sized(seg.Size).Font;
            layout.Segments.Add(seg);
        }

        foreach (var glyph in layout.Glyphs)
        {
            var run = runOf[glyph.CharIndex];
            if (current is { } c && c.Run == run && c.Line == glyph.Line && c.CharEnd == glyph.CharIndex)
            {
                current = c with { CharEnd = glyph.CharIndex + glyph.Length, Width = c.Width + glyph.W };
                continue;
            }

            if (current is { } done)
                AddFinalizedSegment(done);
            current = new RichBlock.Segment
            {
                Run = run,
                Line = glyph.Line,
                X = block.Runs[run].Chip
                    ? FindDecorationX(layout, run, glyph.Line, glyph.X)
                    : block.Runs[run].Ruby is not null
                        ? CenteredRubyBaseX(layout, block.Runs[run], run, glyph.Line, glyph.X, glyph.Size)
                        : glyph.X,
                Width = glyph.W,
                Size = glyph.Size,
                CharStart = glyph.CharIndex,
                CharEnd = glyph.CharIndex + glyph.Length,
                Text = string.Empty,
            };
        }

        if (current is { } last)
            AddFinalizedSegment(last);
        return layout;
    }

    private static float CenteredRubyBaseX(RichBlock.Layout layout, RichRun run, int runIndex, int line, float fallback, float size)
    {
        foreach (var d in layout.Decorations)
        {
            if (d.Run == runIndex && d.Line == line)
                return d.X + (d.W - Measure(Sized(size).Font, size, run.Text)) * 0.5f;
        }

        return fallback;
    }

    private static float FindDecorationX(RichBlock.Layout layout, int run, int line, float fallback)
    {
        foreach (var d in layout.Decorations)
        {
            if (d.Run == run && d.Line == line)
                return d.X;
        }

        return fallback;
    }
}
