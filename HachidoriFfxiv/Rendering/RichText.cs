using Dalamud.Bindings.ImGui;
using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Rendering;

public sealed record DictionaryImage(string Dictionary, string Path, string Label, float Width, float Height, bool Em)
{
    public static DictionaryImage? Parse(JsonObject image, string dictionary)
    {
        var path = LookupResult.Str(image["path"]);
        if (path.Length == 0 || path.Length > 4096 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/') || Array.Exists(path.Split('/'), p => p is "" or "." or "..")) return null;
        static float Dim(JsonNode? v) => float.TryParse(v?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && float.IsFinite(n) && n > 0 ? n : 0;
        var label = new[] { "alt", "title", "description" }.Select(k => LookupResult.Str(image[k])).FirstOrDefault(s => s.Length > 0) ?? string.Empty;
        return new(dictionary, path, label, Dim(image["preferredWidth"] ?? image["width"]), Dim(image["preferredHeight"] ?? image["height"]), image["sizeUnits"]?.ToString() == "em");
    }

    public Vector2 Size(float availableWidth, float fontSize, int naturalWidth, int naturalHeight)
    {
        float aspect = naturalWidth / (float)Math.Max(1, naturalHeight), unit = Em ? fontSize : 1f;
        float w = Width > 0 ? Width * unit : Height > 0 ? Height * unit * aspect : naturalWidth, h = Height > 0 ? Height * unit : Width > 0 ? Width * unit / aspect : naturalHeight;
        var scale = Math.Min(1, Math.Min(Math.Max(1, availableWidth) / Math.Max(1, w), 320 * fontSize / 18 / Math.Max(1, h)));
        return new Vector2(Math.Max(1, w * scale), Math.Max(1, h * scale));
    }
}

public readonly record struct SizedFontRung(ImFontPtr Font, float Scale);
public readonly record struct TextHit(RichBlock Block, int CharIndex, Vector2 Min, Vector2 Max);

public enum WordHighlightKind : byte { IPlusOne = 1, Unknown = 2, DueOrLeech = 3, Learning = 4 }
public enum HighlightDrawStyle : byte { Underline = 0, SoftFill = 1, Both = 2 }
public readonly record struct TextHighlightSpan(int Start, int End, WordHighlightKind Kind, uint ColorAbgr, HighlightDrawStyle Style);

public sealed class RichRun
{
    public string Text = string.Empty;
    public uint Color, Background, ChipBorder, RubyColor;
    public float Scale = 1f, ChipRadiusEm = 0.3f;
    public bool Bold, Underline, Strike, Chip, Link;
    public string? Ruby;
}

public sealed class RichBlock
{
    public DictionaryImage? Image { get; init; }
    public readonly List<RichRun> Runs = [];
    public float IndentEm, MarginTopEm;
    public string? Marker;
    private string? scanText;
    internal Layout? CachedLayout;
    public Vector2 LastOrigin { get; internal set; }
    public int LastDrawnFrame { get; internal set; } = -1;

    public string ScanText => scanText ??= BuildScanText();
    public bool IsEmpty
    {
        get
        {
            if (Image is not null) return false;
            for (var i = 0; i < Runs.Count; i++) if (Runs[i].Text.Length > 0) return false;
            return true;
        }
    }

    private string BuildScanText()
    {
        if (Runs.Count == 0) return string.Empty;
        if (Runs.Count == 1) return Runs[0].Text;
        var total = 0;
        for (var i = 0; i < Runs.Count; i++) total += Runs[i].Text.Length;
        if (total == 0) return string.Empty;
        return string.Create(total, Runs, static (dst, runs) =>
        {
            var pos = 0;
            for (var i = 0; i < runs.Count; i++)
            {
                var t = runs[i].Text;
                t.AsSpan().CopyTo(dst[pos..]);
                pos += t.Length;
            }
        });
    }
    public RichBlock Add(string text, uint color = 0, float scale = 1f, bool bold = false) => text.Length > 0 ? Add(new RichRun { Text = text, Color = color, Scale = scale, Bold = bold }) : this;
    public RichBlock Add(RichRun run) { Runs.Add(run); scanText = null; CachedLayout = null; return this; }

    internal sealed class Layout
    {
        public float Width, BaseSize, Height;
        public nint Font;
        public int LadderVersion;
        public bool HasLadders;
        public readonly List<Glyph> Glyphs = [];
        public readonly List<Line> Lines = [];
        public readonly List<Decoration> Decorations = [];
        public readonly List<Segment> Segments = [];
    }

    internal struct Glyph { public int CharIndex, Length, Line; public float X, W, Size; }
    internal struct Line { public float Top, Height, RubyHeight; }
    internal struct Decoration { public int Run, Line; public float X, W, Size, RubyWidth, RubySize; public ImFontPtr RubyFont; }
    internal struct Segment { public int Run, Line, CharStart, CharEnd; public float X, Width, Size; public ImFontPtr Font; public string Text; }
}

public static unsafe class RichText
{
    private const float LineSpacing = 1.3f, RubyScale = 0.5f, ChipPadEm = 0.35f, MinimumContrast = 4.5f;
    private readonly record struct CachedRung(ImFontPtr Font, float Scale, float LogScale);
    private readonly record struct RunFont(ImFontPtr Font, nint FontId, float Size);
    private struct Unit { public int Run, Start, End; public bool Atomic, Space, Newline; public float W; }

    private static readonly Dictionary<(nint Font, int Codepoint), float> Advances = new();
    private static readonly Dictionary<nint, CachedRung[]> EmptyCachedLadders = new();
    private static Dictionary<nint, CachedRung[]> ladders = EmptyCachedLadders, lastNonEmptyLadders = EmptyCachedLadders;
    private static int ladderVersion;
    private static uint contrastBackground, contrastText, readableCacheBg, readableCacheText;
    private static readonly Dictionary<uint, uint> Readable = new();

    public static uint DefaultLinkColor => 0xFFF5B06A;
    public static uint LinkColor { get; set; } = DefaultLinkColor;
    public static (uint Background, uint Text) Contrast => (contrastBackground, contrastText);

    public static void SetContrast(uint background, uint text)
    {
        if (background == contrastBackground && text == contrastText) return;
        (contrastBackground, contrastText) = (background, text);
        if (background != 0 && (background != readableCacheBg || text != readableCacheText))
        {
            (readableCacheBg, readableCacheText) = (background, text);
            Readable.Clear();
        }
    }

    public static uint ReadableColor(uint color)
    {
        if (contrastBackground == 0 || color == 0) return color;
        if (Readable.TryGetValue(color, out var cached)) return cached;
        var result = color;
        for (var step = 1; step <= 10 && ContrastRatio(result, contrastBackground) < MinimumContrast; step++) result = Lerp(color, contrastText, step / 10f);
        if (Readable.Count > 512) Readable.Clear();
        return Readable[color] = result;
    }

    private static float Channel(uint abgr, int shift) { var c = ((abgr >> shift) & 255) / 255f; return c <= 0.03928f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f); }
    private static float Luminance(uint abgr) => 0.2126f * Channel(abgr, 0) + 0.7152f * Channel(abgr, 8) + 0.0722f * Channel(abgr, 16);
    private static float ContrastRatio(uint a, uint b) { float la = Luminance(a), lb = Luminance(b); return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f); }
    private static uint Lerp(uint a, uint b, float t) { uint M(int s) => (uint)MathF.Round(((a >> s) & 255) * (1 - t) + ((b >> s) & 255) * t) << s; return M(0) | M(8) | M(16) | (a & 0xFF000000); }

    /// <summary>Temporarily detaches per-frame font handles between frames without invalidating cached layouts or glyph advances.</summary>
    internal static void SuspendFontLadders() => ladders = EmptyCachedLadders;

    public static void SetFontLadders(Dictionary<nint, SizedFontRung[]> next)
    {
        if (next.Count == 0)
        {
            if (ladders.Count == 0) return;
            ladders = EmptyCachedLadders;
            return;
        }
        if (LaddersEqual(next, lastNonEmptyLadders))
        {
            ladders = lastNonEmptyLadders;
            return;
        }
        var rebuilt = new Dictionary<nint, CachedRung[]>(next.Count);
        foreach (var kv in next)
        {
            var src = kv.Value;
            var arr = new CachedRung[src.Length];
            for (var i = 0; i < src.Length; i++) arr[i] = new CachedRung(src[i].Font, src[i].Scale, MathF.Log(src[i].Scale));
            rebuilt[kv.Key] = arr;
        }
        ladders = lastNonEmptyLadders = rebuilt;
        ladderVersion++;
        Advances.Clear();
    }

    private static bool LaddersEqual(Dictionary<nint, SizedFontRung[]> next, Dictionary<nint, CachedRung[]> existing)
    {
        if (next.Count != existing.Count) return false;
        foreach (var kv in next)
        {
            if (!existing.TryGetValue(kv.Key, out var old) || kv.Value.Length != old.Length) return false;
            var cur = kv.Value;
            for (var i = 0; i < cur.Length; i++)
                if ((nint)cur[i].Font.Handle != (nint)old[i].Font.Handle || cur[i].Scale != old[i].Scale) return false;
        }
        return true;
    }

    public static (ImFontPtr Font, float Size) Sized(float size)
    {
        var font = ImGui.GetFont();
        if (!ladders.TryGetValue((nint)font.Handle, out var rungs) || rungs.Length == 0) return (font, size);
        var (baseSize, wanted, best) = (ImGui.GetFontSize(), MathF.Log(size / ImGui.GetFontSize()), rungs[0]);
        var bestDist = MathF.Abs(best.LogScale - wanted);
        for (var i = 1; i < rungs.Length; i++) if (MathF.Abs(rungs[i].LogScale - wanted) is var d && d < bestDist) (bestDist, best) = (d, rungs[i]);
        return (best.Font, baseSize * best.Scale);
    }

    public static TextHit? Draw(RichBlock block, float width, (int Start, int End)? highlight = null, bool hitTest = true, IReadOnlyList<TextHighlightSpan>? wordHighlights = null)
    {
        var (font, baseSize) = (ImGui.GetFont(), ImGui.GetFontSize());
        width = MathF.Max(width, baseSize * 2);
        var fontId = (nint)font.Handle;
        var hasLadders = ladders.Count > 0;
        var layout = block.CachedLayout;
        if (layout is null || layout.Font != fontId || MathF.Abs(layout.Width - width) > 0.5f || MathF.Abs(layout.BaseSize - baseSize) > 0.01f || layout.LadderVersion != ladderVersion || layout.HasLadders != hasLadders)
            layout = block.CachedLayout = BuildLayout(block, fontId, baseSize, width);

        var (origin, drawList, textColor) = (ImGui.GetCursorScreenPos() + new Vector2(0, block.MarginTopEm * baseSize), ImGui.GetWindowDrawList(), ImGui.GetColorU32(ImGuiCol.Text));
        (block.LastOrigin, block.LastDrawnFrame) = (origin, ImGui.GetFrameCount());

        if (!string.IsNullOrEmpty(block.Marker) && layout.Lines.Count > 0)
        {
            var first = layout.Lines[0];
            drawList.AddText(font, baseSize, new(origin.X + block.IndentEm * baseSize - Measure(font, fontId, baseSize, block.Marker) - baseSize * 0.25f, origin.Y + first.Top + first.RubyHeight + (first.Height - first.RubyHeight - baseSize) * 0.5f), ImGui.GetColorU32(ImGuiCol.TextDisabled), block.Marker);
        }

        foreach (var deco in layout.Decorations)
        {
            var run = block.Runs[deco.Run];
            if (!run.Chip) continue;
            var line = layout.Lines[deco.Line];
            var top = origin.Y + line.Top + line.RubyHeight + (line.Height - line.RubyHeight - deco.Size * LineSpacing) * 0.5f;
            Vector2 min = new(origin.X + deco.X, top + deco.Size * 0.08f), max = new(origin.X + deco.X + deco.W, top + deco.Size * LineSpacing - deco.Size * 0.08f);
            var rounding = MathF.Min(deco.Size * run.ChipRadiusEm, (max.Y - min.Y) * 0.5f);
            if (run.Background != 0) drawList.AddRectFilled(min, max, run.Background, rounding);
            if (run.ChipBorder != 0) drawList.AddRect(min, max, run.ChipBorder, rounding, ImDrawFlags.None, MathF.Max(1f, deco.Size / 14f));
        }

        if (wordHighlights is { Count: > 0 }) DrawWordHighlights(drawList, layout, origin, wordHighlights);

        if (highlight is { } hl && hl.End > hl.Start)
        {
            var color = ImGui.GetColorU32(ImGuiCol.TextSelectedBg);
            foreach (var g in layout.Glyphs)
                if (g.CharIndex >= hl.Start && g.CharIndex < hl.End) { var l = layout.Lines[g.Line]; drawList.AddRectFilled(new(origin.X + g.X, origin.Y + l.Top + l.RubyHeight), new(origin.X + g.X + g.W, origin.Y + l.Top + l.Height), color, 2f); }
        }

        foreach (var seg in layout.Segments)
        {
            var (run, line) = (block.Runs[seg.Run], layout.Lines[seg.Line]);
            var y = origin.Y + line.Top + line.RubyHeight + (line.Height - line.RubyHeight - seg.Size) * 0.6f;
            var pos = new Vector2(origin.X + seg.X + (run.Chip ? seg.Size * ChipPadEm : 0), y);
            var color = run.Color != 0 ? (run.Chip ? run.Color : ReadableColor(run.Color)) : run.Link ? ReadableColor(LinkColor) : textColor;
            drawList.AddText(seg.Font, seg.Size, pos, color, seg.Text);
            if (run.Bold) drawList.AddText(seg.Font, seg.Size, pos + new Vector2(MathF.Max(1f, MathF.Round(seg.Size / 28f)), 0), color, seg.Text);
            if (run.Underline || run.Strike) { var ly = y + seg.Size * (run.Strike ? 0.55f : 1.02f); drawList.AddLine(new(pos.X, ly), new(pos.X + seg.Width, ly), color, MathF.Max(1f, seg.Size / 18f)); }
        }

        foreach (var deco in layout.Decorations)
        {
            var run = block.Runs[deco.Run];
            if (string.IsNullOrEmpty(run.Ruby)) continue;
            var line = layout.Lines[deco.Line];
            var baseTop = origin.Y + line.Top + line.RubyHeight + (line.Height - line.RubyHeight - deco.Size) * 0.6f;
            var rubyColor = ReadableColor(run.RubyColor != 0 ? run.RubyColor : run.Color);
            drawList.AddText(deco.RubyFont, deco.RubySize, new(origin.X + deco.X + (deco.W - deco.RubyWidth) * 0.5f, baseTop - deco.RubySize * 1.05f), rubyColor != 0 ? rubyColor : textColor, run.Ruby);
        }

        ImGui.Dummy(new Vector2(width, layout.Height + block.MarginTopEm * baseSize));
        if (!hitTest || !ImGui.IsWindowHovered(ImGuiHoveredFlags.None)) return null;
        var mouse = ImGui.GetMousePos();
        if (mouse.X < origin.X || mouse.Y < origin.Y || mouse.X > origin.X + width || mouse.Y > origin.Y + layout.Height) return null;
        foreach (var g in layout.Glyphs)
        {
            var line = layout.Lines[g.Line];
            Vector2 min = new(origin.X + g.X, origin.Y + line.Top), max = new(origin.X + g.X + g.W, origin.Y + line.Top + line.Height);
            if (mouse.X >= min.X && mouse.X < max.X && mouse.Y >= min.Y && mouse.Y < max.Y) return new(block, g.CharIndex, min with { Y = min.Y + line.RubyHeight }, max);
        }
        return null;
    }

    public static List<(int Index, Vector2 Min, Vector2 Max)> GlyphRects(RichBlock block) =>
        block.CachedLayout is not { } layout || block.LastDrawnFrame < ImGui.GetFrameCount() - 1 ? []
        : layout.Glyphs.Select(g => { var l = layout.Lines[g.Line]; return (g.CharIndex, block.LastOrigin + new Vector2(g.X, l.Top + l.RubyHeight), block.LastOrigin + new Vector2(g.X + g.W, l.Top + l.Height)); }).ToList();

    private static void DrawWordHighlights(ImDrawListPtr drawList, RichBlock.Layout layout, Vector2 origin, IReadOnlyList<TextHighlightSpan> spans)
    {
        var glyphs = layout.Glyphs;
        if (glyphs.Count == 0) return;
        for (var s = 0; s < spans.Count; s++)
        {
            var span = spans[s];
            if (span.End <= span.Start || span.ColorAbgr == 0) continue;
            var hasSeg = false;
            var segLine = -1;
            Vector2 segMin = default, segMax = default;
            for (var i = 0; i < glyphs.Count; i++)
            {
                var g = glyphs[i];
                if (g.CharIndex < span.Start || g.CharIndex >= span.End) continue;
                var l = layout.Lines[g.Line];
                Vector2 gMin = new(origin.X + g.X, origin.Y + l.Top + l.RubyHeight), gMax = new(origin.X + g.X + g.W, origin.Y + l.Top + l.Height);
                if (!hasSeg) { hasSeg = true; segLine = g.Line; (segMin, segMax) = (gMin, gMax); }
                else if (g.Line == segLine) (segMin, segMax) = (Vector2.Min(segMin, gMin), Vector2.Max(segMax, gMax));
                else { PaintWordHighlightSegment(drawList, segMin, segMax, span); segLine = g.Line; (segMin, segMax) = (gMin, gMax); }
            }
            if (hasSeg) PaintWordHighlightSegment(drawList, segMin, segMax, span);
        }
    }

    /// <summary>Draws i+1 / vocabulary highlight spans over native FFXIV text cells, merging glyphs per visual line.</summary>
    public static void DrawNativeHighlights(ImDrawListPtr drawList, IReadOnlyList<NativeTextLayout.Cell> cells, IReadOnlyList<TextHighlightSpan> spans,
        Vector2 origin, Vector2 scale, Vector2 clipMin, Vector2 clipMax)
    {
        if (cells.Count == 0 || spans.Count == 0) return;
        for (var s = 0; s < spans.Count; s++)
        {
            var span = spans[s];
            if (span.End <= span.Start || span.ColorAbgr == 0) continue;
            var hasSeg = false;
            Vector2 segMin = default, segMax = default;
            for (var i = 0; i < cells.Count; i++)
            {
                var c = cells[i];
                if (c.Index < span.Start || c.Index >= span.End) continue;
                var (gMin, gMax) = (Vector2.Max(origin + c.Min * scale, clipMin), Vector2.Min(origin + c.Max * scale, clipMax));
                if (gMax.X <= gMin.X || gMax.Y <= gMin.Y) continue;
                if (!hasSeg) { hasSeg = true; (segMin, segMax) = (gMin, gMax); continue; }
                var tol = MathF.Max(4f, MathF.Max(segMax.Y - segMin.Y, gMax.Y - gMin.Y) * 0.5f);
                if (MathF.Abs((gMin.Y + gMax.Y) * 0.5f - (segMin.Y + segMax.Y) * 0.5f) <= tol)
                    (segMin, segMax) = (Vector2.Min(segMin, gMin), Vector2.Max(segMax, gMax));
                else { PaintWordHighlightSegment(drawList, segMin, segMax, span); (segMin, segMax) = (gMin, gMax); }
            }
            if (hasSeg) PaintWordHighlightSegment(drawList, segMin, segMax, span);
        }
    }

    private static void PaintWordHighlightSegment(ImDrawListPtr drawList, Vector2 min, Vector2 max, TextHighlightSpan span)
    {
        var height = max.Y - min.Y;
        var baseColor = span.ColorAbgr;
        if (span.Style is HighlightDrawStyle.SoftFill or HighlightDrawStyle.Both)
        {
            var fillAlpha = span.Kind == WordHighlightKind.IPlusOne ? (span.Style == HighlightDrawStyle.Both ? 0.22f : 0.28f) : (span.Style == HighlightDrawStyle.Both ? 0.14f : 0.20f);
            var fillCol = (baseColor & 0x00FFFFFFu) | ((uint)Math.Clamp(MathF.Round(fillAlpha * 255f), 0f, 255f) << 24);
            drawList.AddRectFilled(min, max, fillCol, MathF.Min(3f, height * 0.18f));
        }
        if (span.Style is HighlightDrawStyle.Underline or HighlightDrawStyle.Both)
        {
            var thickness = span.Kind == WordHighlightKind.IPlusOne ? MathF.Max(2.2f, height / 10f) : MathF.Max(1.6f, height / 13f);
            var lineAlpha = span.Kind == WordHighlightKind.IPlusOne ? 0.95f : 0.80f;
            var lineCol = (baseColor & 0x00FFFFFFu) | ((uint)Math.Clamp(MathF.Round(lineAlpha * 255f), 0f, 255f) << 24);
            var y = max.Y + MathF.Max(0.5f, thickness * 0.35f);
            drawList.AddLine(new Vector2(min.X, y), new Vector2(max.X, y), lineCol, thickness);
        }
    }

    public static float Measure(ImFontPtr font, float size, string text) => Measure(font, (nint)font.Handle, size, text);

    private static float Measure(ImFontPtr font, nint fontId, float size, string text)
    {
        var w = 0f;
        for (var i = 0; i < text.Length;) { var cp = Japanese.CodePointAt(text, i); w += Advance(font, fontId, cp) * size; i += cp > 0xFFFF ? 2 : 1; }
        return w;
    }

    private static float Advance(ImFontPtr font, nint fontId, int cp)
    {
        if (Advances.TryGetValue((fontId, cp), out var advance)) return advance;
        if (Advances.Count > 50_000) Advances.Clear();
        return Advances[(fontId, cp)] = cp <= 0xFFFF ? font.GetCharAdvance((ushort)cp) / font.FontSize : ImGui.CalcTextSizeA(font, font.FontSize, float.MaxValue, 0f, char.ConvertFromUtf32(cp), out _).X / font.FontSize;
    }

    private static bool IsWordChar(int cp) => cp < 0x2E80 && !char.IsWhiteSpace((char)Math.Min(cp, 0xFFFF)) && cp != '\n';

    private static RichBlock.Layout BuildLayout(RichBlock block, nint fontId, float baseSize, float width)
    {
        var layout = new RichBlock.Layout { Width = width, BaseSize = baseSize, Font = fontId, LadderVersion = ladderVersion, HasLadders = ladders.Count > 0 };
        var (units, runOffsets, runFonts, offset) = (new List<Unit>(), new int[block.Runs.Count], new RunFont[block.Runs.Count], 0);

        for (var r = 0; r < block.Runs.Count; r++)
        {
            runOffsets[r] = offset;
            var (run, text) = (block.Runs[r], block.Runs[r].Text);
            offset += text.Length;
            var (rf, size) = Sized(baseSize * run.Scale);
            var rfId = (nint)rf.Handle;
            runFonts[r] = new(rf, rfId, size);
            if (text.Length == 0) continue;

            if (run.Chip || run.Ruby is not null)
            {
                var w = Measure(rf, rfId, size, text);
                if (run.Ruby is not null) { var (rubyF, rubyS) = Sized(size * RubyScale); w = MathF.Max(w, Measure(rubyF, rubyS, run.Ruby)); }
                units.Add(new Unit { Run = r, Start = 0, End = text.Length, Atomic = true, W = w + (run.Chip ? size * ChipPadEm * 2 : 0) });
                continue;
            }

            for (var i = 0; i < text.Length;)
            {
                var cp = Japanese.CodePointAt(text, i);
                var len = cp > 0xFFFF ? 2 : 1;
                if (cp == '\n') { units.Add(new Unit { Run = r, Start = i, End = i + 1, Newline = true }); i++; }
                else if (char.IsWhiteSpace((char)Math.Min(cp, 0xFFFF))) { units.Add(new Unit { Run = r, Start = i, End = i + len, Space = true, W = Advance(rf, rfId, cp) * size }); i += len; }
                else if (!IsWordChar(cp)) { units.Add(new Unit { Run = r, Start = i, End = i + len, W = Advance(rf, rfId, cp) * size }); i += len; }
                else
                {
                    int start = i; var w2 = 0f;
                    while (i < text.Length && IsWordChar(Japanese.CodePointAt(text, i)) is true) { var c = Japanese.CodePointAt(text, i); w2 += Advance(rf, rfId, c) * size; i += c > 0xFFFF ? 2 : 1; }
                    units.Add(new Unit { Run = r, Start = start, End = i, W = w2 });
                }
            }
        }

        float indent = block.IndentEm * baseSize, x = indent, lineMaxSize = baseSize, top = 0;
        int lineIndex = 0; bool lineHasContent = false, lineHasRuby = false;
        var decoByRunLine = new Dictionary<(int Run, int Line), RichBlock.Decoration>();

        void FinishLine()
        {
            float height = lineMaxSize * LineSpacing, ruby = lineHasRuby ? lineMaxSize * RubyScale * 1.1f : 0f;
            layout.Lines.Add(new RichBlock.Line { Top = top, Height = height + ruby, RubyHeight = ruby });
            top += height + ruby; lineIndex++; x = indent; lineHasContent = lineHasRuby = false; lineMaxSize = baseSize;
        }

        foreach (var unit in units)
        {
            if (unit.Newline) { FinishLine(); continue; }
            if (unit.Space && !lineHasContent) continue;
            if (lineHasContent && x + unit.W > width && !unit.Space) FinishLine();

            var (run, rf, text) = (block.Runs[unit.Run], runFonts[unit.Run], block.Runs[unit.Run].Text);
            if (unit.Atomic)
            {
                ImFontPtr rubyFont = default; float rubySize = 0f, rubyWidth = 0f;
                if (!string.IsNullOrEmpty(run.Ruby)) { (rubyFont, rubySize) = Sized(rf.Size * RubyScale); rubyWidth = Measure(rubyFont, rubySize, run.Ruby); }
                var deco = new RichBlock.Decoration { Run = unit.Run, Line = lineIndex, X = x, W = unit.W, Size = rf.Size, RubyFont = rubyFont, RubySize = rubySize, RubyWidth = rubyWidth };
                layout.Decorations.Add(deco); decoByRunLine[(unit.Run, lineIndex)] = deco;
                var count = 0; for (var i = unit.Start; i < unit.End; i += Japanese.CodePointAt(text, i) > 0xFFFF ? 2 : 1) count++;
                float each = unit.W / Math.Max(1, count), gx = x;
                for (var i = unit.Start; i < unit.End;) { var l = Japanese.CodePointAt(text, i) > 0xFFFF ? 2 : 1; layout.Glyphs.Add(new RichBlock.Glyph { CharIndex = runOffsets[unit.Run] + i, Length = l, Line = lineIndex, X = gx, W = each, Size = rf.Size }); gx += each; i += l; }
                x += unit.W; lineMaxSize = MathF.Max(lineMaxSize, rf.Size); lineHasRuby |= run.Ruby is not null; lineHasContent = true;
            }
            else
            {
                var breakAnywhere = unit.W > width - indent;
                for (var i = unit.Start; i < unit.End;)
                {
                    var cp = Japanese.CodePointAt(text, i); var l = cp > 0xFFFF ? 2 : 1; var w = Advance(rf.Font, rf.FontId, cp) * rf.Size;
                    if (breakAnywhere && lineHasContent && x + w > width) FinishLine();
                    layout.Glyphs.Add(new RichBlock.Glyph { CharIndex = runOffsets[unit.Run] + i, Length = l, Line = lineIndex, X = x, W = w, Size = rf.Size });
                    x += w; lineMaxSize = MathF.Max(lineMaxSize, rf.Size); lineHasContent = true; i += l;
                }
            }
        }

        if (lineHasContent || layout.Lines.Count == 0) FinishLine();
        layout.Height = top;

        var (scanText, runOf) = (block.ScanText, new int[offset + 1]);
        for (var r = 0; r < block.Runs.Count; r++) Array.Fill(runOf, r, runOffsets[r], block.Runs[r].Text.Length);
        void EmitSegment(RichBlock.Segment seg) { seg.Text = scanText[seg.CharStart..seg.CharEnd]; seg.Font = runFonts[seg.Run].Font; layout.Segments.Add(seg); }

        RichBlock.Segment? current = null;
        foreach (var g in layout.Glyphs)
        {
            var r = runOf[g.CharIndex];
            if (current is { } c && c.Run == r && c.Line == g.Line && c.CharEnd == g.CharIndex) { current = c with { CharEnd = g.CharIndex + g.Length, Width = c.Width + g.W }; continue; }
            if (current is { } done) EmitSegment(done);
            var segX = decoByRunLine.TryGetValue((r, g.Line), out var deco) ? (block.Runs[r].Chip ? deco.X : block.Runs[r].Ruby is not null ? deco.X + (deco.W - Measure(runFonts[r].Font, runFonts[r].FontId, g.Size, block.Runs[r].Text)) * 0.5f : g.X) : g.X;
            current = new RichBlock.Segment { Run = r, Line = g.Line, X = segX, Width = g.W, Size = g.Size, CharStart = g.CharIndex, CharEnd = g.CharIndex + g.Length, Text = "" };
        }
        if (current is { } last) EmitSegment(last);
        return layout;
    }
}
