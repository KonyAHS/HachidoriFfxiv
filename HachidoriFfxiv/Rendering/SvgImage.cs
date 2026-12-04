using System.Xml;
using System.Xml.Linq;
using HachidoriFfxiv.Rendering.Css;

namespace HachidoriFfxiv.Rendering;

public abstract record SvgPrimitive;
public sealed record SvgShape(IReadOnlyList<Vector2> Points, bool Closed, uint? Stroke, float StrokeWidth, uint? Fill, IReadOnlyList<int> Triangles) : SvgPrimitive;
public sealed record SvgText(Vector2 Baseline, float Size, uint? Fill, string Text, string Anchor) : SvgPrimitive;

/// <summary>Subset SVG interpreter (shapes, paths, polylines, text, transforms, inline styles) for ImGui draw lists.</summary>
public sealed class SvgImage
{
    public const uint CurrentColor = 0;
    private const int CurveSegments = 12;
    private readonly XElement root;
    private readonly Vector4 viewBox;

    private SvgImage(XElement root, float width, float height, Vector4 viewBox) => (this.root, Width, Height, this.viewBox) = (root, width, height, viewBox);
    public float Width { get; }
    public float Height { get; }

    public static bool LooksLikeSvg(ReadOnlySpan<byte> bytes)
    {
        var head = Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, 512)]).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) || head.StartsWith("<!DOCTYPE svg", StringComparison.OrdinalIgnoreCase)
            || ((head.StartsWith("<?xml", StringComparison.Ordinal) || head.StartsWith("<!--", StringComparison.Ordinal)) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    public static SvgImage Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
        var svg = XDocument.Load(reader).Root;
        if (svg is null || svg.Name.LocalName != "svg") throw new FormatException("The image is not an SVG document.");
        var box = Numbers(Attr(svg, "viewBox"));
        float width = Length(Attr(svg, "width"), 0), height = Length(Attr(svg, "height"), 0);
        var viewBox = box.Count == 4 && box[2] > 0 && box[3] > 0 ? new Vector4(box[0], box[1], box[2], box[3]) : new Vector4(0, 0, width > 0 ? width : 300, height > 0 ? height : 150);
        if (width <= 0 && height <= 0) (width, height) = (viewBox.Z, viewBox.W);
        else if (width <= 0) width = height * viewBox.Z / viewBox.W;
        else if (height <= 0) height = width * viewBox.W / viewBox.Z;
        return new SvgImage(svg, width, height, viewBox);
    }

    private sealed record Paint(uint? Fill, uint? Stroke, float StrokeWidth, float FontSize, string Anchor, float Opacity);

    public List<SvgPrimitive> Layout(Vector2 origin, Vector2 size)
    {
        var scale = Math.Min(size.X / viewBox.Z, size.Y / viewBox.W);
        var transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(origin + (size - new Vector2(viewBox.Z, viewBox.W) * scale) / 2 - new Vector2(viewBox.X, viewBox.Y) * scale);
        var (output, rootPaint) = (new List<SvgPrimitive>(), Inherit(root, new Paint(0xFF000000, null, 1, 16, "start", 1)));
        foreach (var child in root.Elements()) Walk(child, rootPaint, transform, output);
        return output;
    }

    private void Walk(XElement el, Paint inherited, Matrix3x2 transform, List<SvgPrimitive> output)
    {
        var name = el.Name.LocalName;
        if (name is "defs" or "style" or "title" or "desc" or "metadata" or "clipPath" or "mask" or "linearGradient" or "radialGradient" or "pattern" or "symbol") return;
        if (Attr(el, "display") == "none" || StyleOf(el).GetValueOrDefault("display") == "none") return;
        var (paint, local) = (Inherit(el, inherited), Transform(Attr(el, "transform")) * transform);
        var detScale = MathF.Sqrt(MathF.Abs(local.GetDeterminant()));
        var stroke = paint.StrokeWidth * detScale;

        switch (name)
        {
            case "g" or "a" or "svg": foreach (var child in el.Elements()) Walk(child, paint, local, output); break;
            case "rect":
                float x = X(el, "x"), y = Y(el, "y"), w = X(el, "width"), h = Y(el, "height");
                if (w <= 0 || h <= 0) break;
                float rx = Math.Min(Attr(el, "rx") is null ? (Attr(el, "ry") is null ? 0 : Y(el, "ry")) : X(el, "rx"), w / 2), ry = Math.Min(Attr(el, "ry") is null ? rx : Y(el, "ry"), h / 2);
                var rPts = new List<Vector2>();
                if (rx <= 0 || ry <= 0) rPts.AddRange([new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)]);
                else { Arc(rPts, new(x + w - rx, y + ry), rx, ry, -MathF.PI / 2, 0); Arc(rPts, new(x + w - rx, y + h - ry), rx, ry, 0, MathF.PI / 2); Arc(rPts, new(x + rx, y + h - ry), rx, ry, MathF.PI / 2, MathF.PI); Arc(rPts, new(x + rx, y + ry), rx, ry, MathF.PI, MathF.PI * 1.5f); }
                Emit(output, rPts, true, paint, stroke, local);
                break;
            case "circle" or "ellipse":
                float cx = X(el, "cx"), cy = Y(el, "cy"), crx = name == "circle" ? X(el, "r") : X(el, "rx"), cry = name == "circle" ? crx : Y(el, "ry");
                if (crx <= 0 || cry <= 0) break;
                var cPts = new List<Vector2>(33); Arc(cPts, new(cx, cy), crx, cry, 0, MathF.PI * 2, 32); cPts.RemoveAt(cPts.Count - 1);
                Emit(output, cPts, true, paint, stroke, local);
                break;
            case "line": Emit(output, [new(X(el, "x1"), Y(el, "y1")), new(X(el, "x2"), Y(el, "y2"))], false, paint with { Fill = null }, stroke, local); break;
            case "polyline" or "polygon": var n = Numbers(Attr(el, "points")); Emit(output, Enumerable.Range(0, n.Count / 2).Select(i => new Vector2(n[2 * i], n[2 * i + 1])).ToList(), name == "polygon", paint, stroke, local); break;
            case "path": foreach (var (pts, closed) in PathData(Attr(el, "d") ?? "")) Emit(output, pts, closed, paint, stroke, local); break;
            case "text":
                var text = string.Concat(el.DescendantNodes().OfType<XText>().Select(t => t.Value)).Trim();
                if (text.Length > 0 && paint.Fill is not null)
                    output.Add(new SvgText(Vector2.Transform(new(X(el, "x") + Em(Attr(el, "dx"), paint.FontSize, viewBox.Z), Y(el, "y") + Em(Attr(el, "dy"), paint.FontSize, viewBox.W)), local), paint.FontSize * detScale, Faded(paint.Fill, paint.Opacity), text, paint.Anchor));
                break;
        }
    }

    private static void Emit(List<SvgPrimitive> output, List<Vector2> points, bool closed, Paint paint, float strokeWidth, Matrix3x2 transform)
    {
        if (points.Count < 2) return;
        var screen = points.Select(p => Vector2.Transform(p, transform)).ToList();
        var (fill, stroke) = (closed || points.Count > 2 ? Faded(paint.Fill, paint.Opacity) : null, Faded(paint.Stroke, paint.Opacity));
        if (fill is not null || stroke is not null) output.Add(new SvgShape(screen, closed, stroke, Math.Max(0.5f, strokeWidth), fill, fill is null ? [] : Triangulate(screen)));
    }

    private static uint? Faded(uint? color, float opacity) => color is not { } c || c == CurrentColor || opacity >= 1 ? color : (c & 0x00FFFFFF) | ((uint)Math.Clamp((c >> 24) * opacity, 0, 255) << 24);

    private static Paint Inherit(XElement el, Paint parent)
    {
        var style = StyleOf(el);
        string? Get(string name) => style.TryGetValue(name, out var val) ? val : Attr(el, name);
        var paint = parent;
        if (Get("fill") is { } fill) paint = paint with { Fill = Color(fill, parent.Fill) };
        if (Get("stroke") is { } stroke) paint = paint with { Stroke = Color(stroke, parent.Stroke) };
        if (Get("stroke-width") is { } width) paint = paint with { StrokeWidth = Length(width, parent.StrokeWidth) };
        if (Get("font-size") is { } size && Em(size, parent.FontSize, parent.FontSize) is > 0 and var s) paint = paint with { FontSize = s };
        if (Get("text-anchor") is { } anchor) paint = paint with { Anchor = anchor.Trim() };
        var opacity = 1f;
        foreach (var k in new[] { "opacity", "fill-opacity" }) if (Get(k) is { } o && float.TryParse(o, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) opacity *= Math.Clamp(v, 0, 1);
        return opacity < 1 ? paint with { Opacity = paint.Opacity * opacity } : paint;
    }

    private static Dictionary<string, string> StyleOf(XElement el)
    {
        var style = new Dictionary<string, string>();
        foreach (var part in (Attr(el, "style") ?? "").Split(';')) if (part.IndexOf(':') is > 0 and var c) style[part[..c].Trim().ToLowerInvariant()] = part[(c + 1)..].Trim();
        return style;
    }

    public static uint? Color(string value, uint? inherited)
    {
        var v = value.Trim();
        if (v.Length == 0 || v.Equals("inherit", StringComparison.OrdinalIgnoreCase)) return inherited;
        if (v.Equals("none", StringComparison.OrdinalIgnoreCase) || v.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return null;
        if (v.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) return CurrentColor;
        if (CssColor.Parse(v, dark: true) is { } parsed) { var abgr = CssColor.ToAbgr(parsed); return abgr == CurrentColor ? 0x00000001 : abgr; }
        return v.StartsWith('#') || v.StartsWith("rgb", StringComparison.OrdinalIgnoreCase) ? inherited : 0xFF000000;
    }

    private float X(XElement el, string name) => Coordinate(Attr(el, name), viewBox.Z);
    private float Y(XElement el, string name) => Coordinate(Attr(el, name), viewBox.W);
    private static float Coordinate(string? value, float reference) => value?.Trim() is { Length: > 0 } v && v.EndsWith('%') && float.TryParse(v[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p / 100 * reference : Length(value, 0);
    private static float Em(string? value, float fontSize, float reference) => value?.Trim() is { Length: > 0 } v && v.EndsWith("em", StringComparison.OrdinalIgnoreCase) && float.TryParse(v[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var em) ? em * fontSize : Coordinate(value, reference);
    private static float Length(string? value, float fallback) => value?.Trim() is not { Length: > 0 } v ? fallback : v.EndsWith("pt", StringComparison.OrdinalIgnoreCase) && float.TryParse(v[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) ? pt * (4f / 3f) : CssText.Length(v, 16f) ?? (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : fallback);
    private static string? Attr(XElement el, string name) => el.Attribute(name)?.Value;

    private static bool TryReadNumber(string text, ref int i, out float value)
    {
        value = 0;
        while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ',')) i++;
        var start = i;
        if (i < text.Length && text[i] is '+' or '-') i++;
        bool dot = false, exp = false;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsAsciiDigit(c)) i++;
            else if (c == '.' && !dot && !exp) { dot = true; i++; }
            else if (c is 'e' or 'E' && !exp && i > start) { exp = true; i++; if (i < text.Length && text[i] is '+' or '-') i++; }
            else break;
        }
        return i > start && float.TryParse(text.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static List<float> Numbers(string? text)
    {
        var list = new List<float>();
        if (text is null) return list;
        for (var i = 0; i < text.Length;) if (TryReadNumber(text, ref i, out var n)) list.Add(n); else i++;
        return list;
    }

    private static Matrix3x2 Transform(string? text)
    {
        var result = Matrix3x2.Identity;
        if (string.IsNullOrWhiteSpace(text)) return result;
        for (var i = 0; i < text.Length;)
        {
            int open = text.IndexOf('(', i), close = open < 0 ? -1 : text.IndexOf(')', open);
            if (close < 0) break;
            var n = Numbers(text[(open + 1)..close]);
            var m = text[i..open].Trim(' ', ',', '\t', '\n', '\r') switch
            {
                "translate" when n.Count >= 1 => Matrix3x2.CreateTranslation(n[0], n.Count > 1 ? n[1] : 0),
                "scale" when n.Count >= 1 => Matrix3x2.CreateScale(n[0], n.Count > 1 ? n[1] : n[0]),
                "rotate" when n.Count >= 1 => Matrix3x2.CreateRotation(n[0] * MathF.PI / 180, n.Count >= 3 ? new Vector2(n[1], n[2]) : Vector2.Zero),
                "matrix" when n.Count >= 6 => new Matrix3x2(n[0], n[1], n[2], n[3], n[4], n[5]),
                "skewX" when n.Count >= 1 => Matrix3x2.CreateSkew(n[0] * MathF.PI / 180, 0),
                "skewY" when n.Count >= 1 => Matrix3x2.CreateSkew(0, n[0] * MathF.PI / 180),
                _ => Matrix3x2.Identity,
            };
            result = m * result; i = close + 1;
        }
        return result;
    }

    private static void Arc(List<Vector2> pts, Vector2 center, float rx, float ry, float from, float to, int segments = 6)
    {
        for (var s = 0; s <= segments; s++) { var t = from + (to - from) * s / segments; pts.Add(center + new Vector2(rx * MathF.Cos(t), ry * MathF.Sin(t))); }
    }

    private static List<(List<Vector2> Points, bool Closed)> PathData(string d)
    {
        var subpaths = new List<(List<Vector2>, bool)>();
        List<Vector2>? current = null;
        Vector2 pos = default, start = default, ctrl = default;
        char prev = ' ', cmd = ' '; var i = 0;
        float Next() => TryReadNumber(d, ref i, out var n) ? n : 0;

        while (true)
        {
            while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++;
            if (i >= d.Length) break;
            if (char.IsAsciiLetter(d[i])) cmd = d[i++]; else if (cmd == ' ') break;
            bool rel = char.IsLower(cmd); var orig = rel ? pos : Vector2.Zero; var upper = char.ToUpperInvariant(cmd);
            switch (upper)
            {
                case 'M': pos = orig + new Vector2(Next(), Next()); if (current is { Count: > 1 }) subpaths.Add((current, false)); current = [pos]; start = pos; cmd = rel ? 'l' : 'L'; break;
                case 'L': pos = orig + new Vector2(Next(), Next()); (current ??= [start]).Add(pos); break;
                case 'H': pos = new((rel ? pos.X : 0) + Next(), pos.Y); (current ??= [start]).Add(pos); break;
                case 'V': pos = new(pos.X, (rel ? pos.Y : 0) + Next()); (current ??= [start]).Add(pos); break;
                case 'C' or 'S':
                    Vector2 c1 = upper == 'C' ? orig + new Vector2(Next(), Next()) : prev is 'C' or 'S' ? 2 * pos - ctrl : pos, c2 = orig + new Vector2(Next(), Next()), cEnd = orig + new Vector2(Next(), Next());
                    current ??= [pos];
                    for (var s = 1; s <= CurveSegments; s++) { float t = s / (float)CurveSegments, u = 1 - t; current.Add(u * u * u * pos + 3 * u * u * t * c1 + 3 * u * t * t * c2 + t * t * t * cEnd); }
                    (ctrl, pos) = (c2, cEnd); break;
                case 'Q' or 'T':
                    Vector2 qc = upper == 'Q' ? orig + new Vector2(Next(), Next()) : prev is 'Q' or 'T' ? 2 * pos - ctrl : pos, qEnd = orig + new Vector2(Next(), Next());
                    current ??= [pos];
                    for (var s = 1; s <= CurveSegments; s++) { float t = s / (float)CurveSegments, u = 1 - t; current.Add(u * u * pos + 2 * u * t * qc + t * t * qEnd); }
                    (ctrl, pos) = (qc, qEnd); break;
                case 'A':
                    float rx = MathF.Abs(Next()), ry = MathF.Abs(Next()), rot = Next() * MathF.PI / 180; bool large = Next() != 0, sweep = Next() != 0;
                    var aEnd = orig + new Vector2(Next(), Next());
                    (current ??= [pos]).AddRange(ArcPoints(pos, aEnd, rx, ry, rot, large, sweep)); pos = aEnd; break;
                case 'Z': if (current is { Count: > 1 }) subpaths.Add((current, true)); current = null; pos = start; break;
                default: i++; break;
            }
            prev = upper;
        }
        if (current is { Count: > 1 }) subpaths.Add((current, false));
        return subpaths;
    }

    private static IEnumerable<Vector2> ArcPoints(Vector2 from, Vector2 to, float rx, float ry, float phi, bool large, bool sweep)
    {
        if (rx == 0 || ry == 0 || from == to) { yield return to; yield break; }
        float cos = MathF.Cos(phi), sin = MathF.Sin(phi); var half = (from - to) / 2;
        float x1 = cos * half.X + sin * half.Y, y1 = -sin * half.X + cos * half.Y, lambda = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
        if (lambda > 1) { var s = MathF.Sqrt(lambda); rx *= s; ry *= s; }
        float num = rx * rx * ry * ry - rx * rx * y1 * y1 - ry * ry * x1 * x1, factor = MathF.Sqrt(Math.Max(0, num / (rx * rx * y1 * y1 + ry * ry * x1 * x1))) * (large == sweep ? -1 : 1);
        float cx1 = factor * rx * y1 / ry, cy1 = -factor * ry * x1 / rx;
        var center = new Vector2(cos * cx1 - sin * cy1, sin * cx1 + cos * cy1) + (from + to) / 2;
        static float Angle(Vector2 u, Vector2 v) => MathF.Atan2(u.X * v.Y - u.Y * v.X, Vector2.Dot(u, v));
        var v1 = new Vector2((x1 - cx1) / rx, (y1 - cy1) / ry);
        float theta = Angle(Vector2.UnitX, v1), delta = Angle(v1, new Vector2((-x1 - cx1) / rx, (-y1 - cy1) / ry));
        if (!sweep && delta > 0) delta -= 2 * MathF.PI; else if (sweep && delta < 0) delta += 2 * MathF.PI;
        for (var s = 1; s <= 16; s++) { var t = theta + delta * s / 16; var p = new Vector2(rx * MathF.Cos(t), ry * MathF.Sin(t)); yield return new Vector2(cos * p.X - sin * p.Y, sin * p.X + cos * p.Y) + center; }
    }

    private static List<int> Triangulate(IReadOnlyList<Vector2> poly)
    {
        var (tris, n) = (new List<int>(), poly.Count);
        if (n < 3) return tris;
        var area = 0f; for (int p = n - 1, q = 0; q < n; p = q++) area += poly[p].X * poly[q].Y - poly[q].X * poly[p].Y;
        var idx = area > 0 ? Enumerable.Range(0, n).ToList() : Enumerable.Range(0, n).Reverse().ToList();
        static float Cross(Vector2 a, Vector2 b, Vector2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        for (var guard = 0; idx.Count > 2 && guard++ < n * n;)
        {
            var clipped = false;
            for (var i = 0; i < idx.Count; i++)
            {
                int iPrev = idx[(i + idx.Count - 1) % idx.Count], iCur = idx[i], iNext = idx[(i + 1) % idx.Count];
                Vector2 a = poly[iPrev], b = poly[iCur], c = poly[iNext];
                if (Cross(a, b, c) <= 0 || idx.Any(j => poly[j] is var p && p != a && p != b && p != c && Cross(a, b, p) >= 0 && Cross(b, c, p) >= 0 && Cross(c, a, p) >= 0)) continue;
                tris.AddRange([iPrev, iCur, iNext]); idx.RemoveAt(i); clipped = true; break;
            }
            if (!clipped) break;
        }
        return tris;
    }
}
