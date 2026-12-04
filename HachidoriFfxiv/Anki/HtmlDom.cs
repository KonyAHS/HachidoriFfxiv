namespace HachidoriFfxiv.Anki;

/// <summary>Shared CSS token/attribute scanning, style safety regexes, and Anki URL/field-classification helpers.</summary>
internal static partial class AnkiInternal
{
    private static readonly string[] AttributeOps = ["^=", "$=", "*=", "~=", "|=", "="];

    [GeneratedRegex(@"\b(?:url|src|image-set|paint|attr)\s*\(|(?<![A-Za-z0-9_\u0080-\uFFFF-])--[A-Za-z0-9_\u0080-\uFFFF-]+\(", RegexOptions.IgnoreCase)] public static partial Regex UnsafeStyleFunction();
    [GeneratedRegex(@"sent(ence)?[\s_-]*audio|voice", RegexOptions.IgnoreCase)] public static partial Regex SentenceAudioFieldRegex();
    [GeneratedRegex(@"\bgif\b|anim", RegexOptions.IgnoreCase)] public static partial Regex GifFieldRegex();
    [GeneratedRegex(@"sent(ence)?[\s_-]*(translation|meaning|eng)", RegexOptions.IgnoreCase)] public static partial Regex TranslationFieldRegex();

    public static List<string> SplitTopLevel(string text, char sep, bool brackets = false, bool escapes = false, bool trim = true, bool skipEmpty = false)
    {
        var list = new List<string>();
        int depth = 0, start = 0; char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (escapes && c == '\\') { i++; continue; }
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '(' || (brackets && c == '[')) depth++;
            else if (c == ')' || (brackets && c == ']')) depth--;
            else if (c == sep && depth == 0) { if (!skipEmpty || i > start) list.Add(trim ? text[start..i].Trim() : text[start..i]); start = i + 1; }
        }
        if (!skipEmpty || start < text.Length) list.Add(trim ? text[start..].Trim() : text[start..]);
        return list;
    }

    public static (int Index, char Found) ScanTo(string css, int i, params char[] stops)
    {
        char quote = '\0'; var depth = 0;
        for (; i < css.Length; i++)
        {
            var c = css[i];
            if (c == '\\') { i++; continue; }
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (depth == 0 && stops.Contains(c)) return (i, c);
            if (c is '"' or '\'') quote = c; else if (c is '(' or '[') depth++; else if (c is ')' or ']') depth--;
        }
        return (css.Length, '\0');
    }

    public static int MatchingBrace(string css, int open)
    {
        int depth = 0; char quote = '\0';
        for (var i = open; i < css.Length; i++)
        {
            var c = css[i];
            if (c == '\\') { i++; continue; }
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c; else if (c == '{') depth++; else if (c == '}' && --depth == 0) return i;
        }
        return css.Length;
    }

    public static (string Name, string? Op, string? RawValue) SplitAttribute(string test)
    {
        foreach (var op in AttributeOps) if (test.IndexOf(op, StringComparison.Ordinal) is >= 0 and var at) return (test[..at].Trim(), op, test[(at + op.Length)..].Trim());
        return (test.Trim(), null, null);
    }

    public static string CamelToKebab(string camel)
    {
        var sb = new StringBuilder(camel.Length + 4);
        foreach (var c in camel) if (char.IsAsciiLetterUpper(c)) sb.Append('-').Append(char.ToLowerInvariant(c)); else sb.Append(c);
        return sb.ToString();
    }

    public static string NormalizeAnkiUrl(string raw)
    {
        var t = raw.Trim();
        if (t.Length == 0 || t.Any(c => c < 0x20 || c == 0x7f)) return "";
        var cand = t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? t : t.Contains("://", StringComparison.Ordinal) ? "" : "http://" + t;
        return cand.Length > 0 && Uri.TryCreate(cand, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? cand : "";
    }
}

/// <summary>Browser-parity HTML DOM subset and CSSOM serializer matching Chrome's outerHTML for offline Anki fields.</summary>
public abstract class HtmlNode { public HtmlElement? Parent { get; internal set; } public void Remove() => Parent?.RemoveChild(this); }
public sealed class HtmlText(string value) : HtmlNode { public string Value { get; set; } = value; }
public sealed class HtmlRaw(string html) : HtmlNode { public string Html { get; } = html; }

public sealed class HtmlElement(string tag) : HtmlNode
{
    private static readonly HashSet<string> VoidElements = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];
    private const string StyleAttr = "style";
    private readonly List<(string Name, string Value)> attributes = [];
    private readonly List<HtmlNode> children = [];
    private string? literalStyle;
    private bool styleDirty;

    public string Tag { get; } = tag.ToLowerInvariant();
    public IReadOnlyList<HtmlNode> Children => children;
    public CssDeclarations Style { get; } = new();

    public string? GetAttribute(string name)
    {
        if (name == StyleAttr) { SynchronizeStyle(); return HasAttribute(StyleAttr) ? literalStyle ?? Style.CssText : null; }
        foreach (var (k, v) in attributes) if (k == name) return v;
        return null;
    }

    public bool HasAttribute(string name) => attributes.Any(a => a.Name == name);

    public void SetAttribute(string name, string value)
    {
        name = name.ToLowerInvariant();
        if (name == StyleAttr) { styleDirty = false; Style.SetCssText(value); literalStyle = value; EnsureAttribute(StyleAttr); return; }
        for (var i = 0; i < attributes.Count; i++) if (attributes[i].Name == name) { attributes[i] = (name, value); return; }
        attributes.Add((name, value));
    }

    private void EnsureAttribute(string name) { if (!HasAttribute(name)) attributes.Add((name, "")); }
    public void SetStyle(string property, string value) { if (Style.Set(property, value)) { literalStyle = null; styleDirty = true; } }
    public void SetStyleText(string text) { Style.SetCssText(text); literalStyle = null; styleDirty = true; }
    private void SynchronizeStyle() { if (styleDirty) { styleDirty = false; EnsureAttribute(StyleAttr); } }

    public string ClassName { get => GetAttribute("class") ?? ""; set => SetAttribute("class", value); }
    public IEnumerable<string> ClassList => ClassName.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries);
    public void AddClass(params string[] tokens) { var list = ClassList.ToList(); foreach (var t in tokens) if (!list.Contains(t)) list.Add(t); SetAttribute("class", string.Join(' ', list)); }
    public void SetData(string camelKey, string value) => SetAttribute("data-" + AnkiInternal.CamelToKebab(camelKey), value);

    public T Append<T>(T node) where T : HtmlNode { node.Remove(); node.Parent = this; children.Add(node); return node; }
    public HtmlText Append(string text) => Append(new HtmlText(text));
    internal void RemoveChild(HtmlNode node) { if (children.Remove(node)) node.Parent = null; }

    public void ReplaceChild(HtmlNode old, IEnumerable<HtmlNode> replacement)
    {
        var idx = children.IndexOf(old);
        if (idx < 0) return;
        children.RemoveAt(idx); old.Parent = null;
        foreach (var node in replacement.Reverse()) { node.Remove(); node.Parent = this; children.Insert(idx, node); }
    }

    public IEnumerable<HtmlElement> Descendants() { foreach (var c in children.OfType<HtmlElement>()) { yield return c; foreach (var d in c.Descendants()) yield return d; } }
    public IEnumerable<HtmlText> DescendantTexts() { foreach (var c in children) if (c is HtmlText t) yield return t; else if (c is HtmlElement e) foreach (var n in e.DescendantTexts()) yield return n; }

    public string OuterHtml { get { var sb = new StringBuilder(); Serialize(sb); return sb.ToString(); } }

    private void Serialize(StringBuilder sb)
    {
        SynchronizeStyle();
        sb.Append('<').Append(Tag);
        foreach (var (name, val) in attributes) sb.Append(' ').Append(name).Append("=\"").Append(EscapeAttribute(name == StyleAttr ? literalStyle ?? Style.CssText : val)).Append('"');
        sb.Append('>');
        if (VoidElements.Contains(Tag)) return;
        foreach (var c in children)
            if (c is HtmlElement el) el.Serialize(sb);
            else if (c is HtmlText t) sb.Append(Tag is "style" or "script" ? t.Value : EscapeText(t.Value));
            else if (c is HtmlRaw raw) sb.Append(raw.Html);
        sb.Append("</").Append(Tag).Append('>');
    }

    public static string EscapeText(string value) => value.IndexOfAny(['&', '<', '>', '\u00A0']) < 0 ? value : value.Replace("&", "&amp;").Replace("\u00A0", "&nbsp;").Replace("<", "&lt;").Replace(">", "&gt;");
    public static string EscapeAttribute(string value) => value.IndexOfAny(['&', '"', '<', '>', '\u00A0']) < 0 ? value : value.Replace("&", "&amp;").Replace("\u00A0", "&nbsp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}

public sealed class CssDeclarations
{
    private readonly List<(string Property, string Value)> declarations = [];
    public string? Get(string property) => declarations.FirstOrDefault(d => d.Property == property).Value;
    public string CssText => string.Join(' ', declarations.Select(d => $"{d.Property}: {d.Value};"));

    public bool Set(string property, string value)
    {
        property = property.Trim().ToLowerInvariant();
        if (CssValues.Normalize(property, value) is not { } norm) return false;
        for (var i = 0; i < declarations.Count; i++) if (declarations[i].Property == property) { declarations[i] = (property, norm); return true; }
        declarations.Add((property, norm));
        return true;
    }

    public void SetCssText(string text)
    {
        declarations.Clear();
        foreach (var part in CssValues.SplitDeclarations(text))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            var prop = part[..colon].Trim().ToLowerInvariant();
            if (CssValues.Normalize(prop, part[(colon + 1)..]) is not { } norm) continue;
            declarations.RemoveAll(p => p.Property == prop);
            declarations.Add((prop, norm));
        }
    }
}

public static class CssValues
{
    private static readonly HashSet<string> LengthProperties =
    [
        "font-size", "margin", "margin-top", "margin-right", "margin-bottom", "margin-left", "padding", "padding-top",
        "padding-right", "padding-bottom", "padding-left", "border-width", "border-radius", "width", "height",
        "max-width", "max-height", "min-width", "min-height", "padding-inline", "top", "left", "right", "bottom",
    ];
    private static readonly HashSet<string> BoxShorthands = ["margin", "padding", "border-width", "border-color", "border-style", "padding-inline"];
    private static readonly string[] ContainOrder = ["size", "inline-size", "layout", "style", "paint"];

    public static string? Normalize(string property, string value)
    {
        var text = CollapseWhitespace(value.Trim());
        var important = text.EndsWith("!important", StringComparison.OrdinalIgnoreCase);
        if (important) text = text[..^"!important".Length].TrimEnd();
        if (text.Length == 0) return null;
        var tokens = Tokens(text).Select(t => NormalizeToken(property, t)).ToList();
        if (BoxShorthands.Contains(property) && tokens.Count is > 1 and <= 4)
        {
            if (tokens.Count == 4 && tokens[3] == tokens[1]) tokens.RemoveAt(3);
            if (tokens.Count == 3 && tokens[2] == tokens[0]) tokens.RemoveAt(2);
            if (tokens.Count == 2 && tokens[1] == tokens[0]) tokens.RemoveAt(1);
        }
        if (property == "contain") tokens = tokens.OrderBy(t => Array.IndexOf(ContainOrder, t) is var i && i < 0 ? int.MaxValue : i).ToList();
        return string.Join(' ', tokens) + (important ? " !important" : "");
    }

    private static string NormalizeToken(string property, string token)
    {
        if (token.StartsWith('#') && HexColor(token) is { } color) return color;
        if (token.Length >= 2 && token[0] == '\'' && token[^1] == '\'') return "\"" + token[1..^1].Replace("\\'", "'").Replace("\"", "\\\"") + "\"";
        var lower = token.ToLowerInvariant();
        if (lower.StartsWith("rgb(") || lower.StartsWith("rgba("))
        {
            var open = lower.IndexOf('(');
            return lower[..open] + "(" + string.Join(", ", lower[(open + 1)..].TrimEnd(')').Split(',').Select(a => a.Trim())) + ")";
        }
        if (LengthProperties.Contains(property) && token == "0") return "0px";
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return token;
        var u = 0;
        while (u < token.Length && (char.IsAsciiDigit(token[u]) || token[u] is '.' or '-' or '+')) u++;
        if (u > 0 && u < token.Length && char.IsAsciiLetter(token[u]) && double.TryParse(token[..u], NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            return JsNumber.Format(num) + token[u..].ToLowerInvariant();
        return token.All(c => char.IsAsciiLetter(c) || c == '-') ? lower : token;
    }

    private static string? HexColor(string token)
    {
        var hex = token[1..];
        if (!hex.All(char.IsAsciiHexDigit) || hex.Length is not (3 or 4 or 6 or 8)) return null;
        if (hex.Length <= 4) hex = string.Concat(hex.Select(c => $"{c}{c}"));
        int r = Convert.ToInt32(hex[..2], 16), g = Convert.ToInt32(hex[2..4], 16), b = Convert.ToInt32(hex[4..6], 16);
        return hex.Length == 6 ? $"rgb({r}, {g}, {b})" : $"rgba({r}, {g}, {b}, {JsNumber.Format(Math.Round(Convert.ToInt32(hex[6..8], 16) / 255.0, 3))})";
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text) { if (char.IsWhiteSpace(c)) { space = true; continue; } if (space && sb.Length > 0) sb.Append(' '); space = false; sb.Append(c); }
        return sb.ToString();
    }

    public static List<string> Tokens(string text) => AnkiInternal.SplitTopLevel(text, ' ', trim: false, skipEmpty: true);
    public static IEnumerable<string> SplitDeclarations(string text) => AnkiInternal.SplitTopLevel(text, ';', trim: false, skipEmpty: true);
}

public static class JsNumber
{
    public static string Format(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == 0) return "0";
        var inv = CultureInfo.InvariantCulture;
        if (Math.Abs(value) is >= 1e-6 and < 1e21)
        {
            var text = value.ToString("R", inv);
            return !text.Contains('E') ? text : decimal.TryParse(text, NumberStyles.Float, inv, out var d) ? d.ToString(inv) : text;
        }
        var exp = value.ToString("R", inv).Replace("E+", "e+").Replace("E-", "e-");
        return exp.Contains('e') ? exp : value.ToString(inv);
    }
}
