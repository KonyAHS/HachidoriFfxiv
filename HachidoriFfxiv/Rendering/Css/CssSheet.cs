namespace HachidoriFfxiv.Rendering.Css;

public readonly record struct CssShadow(Vector4 Color, float OffsetX, float OffsetY, float Blur, float Spread, bool Inset);
public sealed record CssRule(IReadOnlyList<string> Selectors, IReadOnlyList<CssDeclaration> Declarations, int Order);
public readonly record struct CssDeclaration(string Property, string Value, bool Important);

/// <summary>The paint of one CSS box, in CSS px. Null colours mean "not declared".</summary>
public sealed class CssBox
{
    public Vector4? Background, GradientTop, GradientBottom, Color, BorderColor, BorderTopColor;
    public float BorderWidth, BorderTopWidth, Radius, Inset;
    public Vector4 Padding; // top, right, bottom, left
    public float? FontSize;
    public List<CssShadow> Shadows = [];
    public bool HasPaint => Background is { W: > 0 } || GradientTop is not null || (BorderWidth > 0 && BorderColor is { W: > 0 }) || Shadows.Count > 0;
}

/// <summary>Computed popup look from a Hachidori theme stylesheet plus custom popup CSS.</summary>
public sealed class PopupTheme
{
    public string Renderer { get; init; } = "plugin";
    public string Palette { get; init; } = string.Empty;
    public string Variant { get; init; } = string.Empty;
    public bool Dark { get; init; } = true;
    public float Scale { get; set; } = 1f;
    public float BaseFontPx { get; init; } = 16f;
    public CssBox Popup { get; init; } = new();
    public CssBox? Frame { get; init; }
    public bool Crest { get; init; }
    public Vector4 CrestGold { get; init; } = new(0.82f, 0.68f, 0.39f, 1);
    public Vector4 CrestGem { get; init; } = new(0.32f, 0.71f, 1f, 1);
    public Vector4 Text { get; init; }
    public Vector4 TextMuted { get; init; }
    public Vector4 Accent { get; init; }
    public Vector4 Link { get; init; }
    public Vector4 Highlight { get; init; }
    public Vector4 PitchLine { get; init; }
    public Vector4? Headword { get; init; }
    public Vector4? Reading { get; init; }
    public float HeadwordScale { get; init; } = 1.7f;
    public CssBox Entry { get; init; } = new();
    public Vector4? Separator { get; init; }
    public float SeparatorWidth { get; init; } = 1f;
    public CssBox? Section { get; init; }
    public CssBox DictionaryChip { get; init; } = new();
    public CssBox TagChip { get; init; } = new();
    public CssBox FrequencyChip { get; init; } = new();
    public CssBox InflectionChip { get; init; } = new();
    public CssBox CountChip { get; init; } = new();
    public Vector4 Button { get; init; }
    public Vector4 ButtonHovered { get; init; }
    public Vector4 ButtonText { get; init; }
    public Vector4? ButtonBorder { get; init; }
    public float ButtonRadius { get; init; } = 4f;
    public Vector4? Scrollbar { get; init; }
    public bool IsPlugin => Renderer == "plugin";
    public static PopupTheme Current { get; set; } = PluginDefault();

    public static Vector4 Rgba(uint abgr) => new((abgr & 255) / 255f, ((abgr >> 8) & 255) / 255f, ((abgr >> 16) & 255) / 255f, ((abgr >> 24) & 255) / 255f);
    private static CssBox Chip(uint abgr) => new() { Background = Rgba(abgr), Color = Vector4.One, Radius = 5f };

    public static PopupTheme PluginDefault() => new()
    {
        Renderer = "plugin", Popup = new CssBox { BorderWidth = 1, BorderColor = Rgba(0xFFB98CF0), Radius = 8 },
        Text = Vector4.One, TextMuted = Rgba(0xFF9A9A9A), Accent = Rgba(0xFFB98CF0), Link = Rgba(0xFFF5B06A),
        Highlight = new(0.26f, 0.59f, 0.98f, 0.35f), PitchLine = Rgba(0xFF6AB0F5),
        DictionaryChip = Chip(0xFF6B4A3A), TagChip = Chip(0xFF505050), FrequencyChip = Chip(0xFF3F6B3A),
        InflectionChip = Chip(0xFF5A3F6B), CountChip = Chip(0xFF2F5F8F),
    };
}

/// <summary>String helpers that respect CSS quotes and nested parentheses/brackets.</summary>
public static class CssText
{
    internal static bool StepQuote(string text, ref int index, ref char quote)
    {
        var c = text[index];
        if (quote != '\0') { if (c == '\\') index++; else if (c == quote) quote = '\0'; return true; }
        if (c is '"' or '\'') { quote = c; return true; }
        return false;
    }

    public static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        int depth = 0, start = 0; char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            if (StepQuote(text, ref i, ref quote)) continue;
            var c = text[i];
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && (separator == ' ' ? char.IsWhiteSpace(c) : c == separator)) { if (i > start) parts.Add(text[start..i].Trim()); start = i + 1; }
        }
        if (start < text.Length) parts.Add(text[start..].Trim());
        parts.RemoveAll(p => p.Length == 0);
        return parts;
    }

    public static int MatchingParen(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++) if (s[i] == '(') depth++; else if (s[i] == ')' && --depth == 0) return i;
        return -1;
    }

    public static float? Length(string? value, float fontPx = 16f)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim().ToLowerInvariant();
        static float? Num(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;
        return v.EndsWith("px") ? Num(v[..^2]) : v.EndsWith("rem") ? Num(v[..^3]) * 16f : v.EndsWith("em") ? Num(v[..^2]) * fontPx : v == "0" ? 0 : null;
    }
}

/// <summary>Tolerant CSS stylesheet parser: strips comments, evaluates relevant @media blocks, skips unsupported at-rules.</summary>
public static class CssParser
{
    public static List<CssRule> Parse(string css, bool dark, List<CssRule>? into = null, int orderBase = 0)
    {
        var (rules, text, order) = (into ?? [], StripComments(css), orderBase);
        ParseBlock(text, 0, text.Length, dark, rules, ref order);
        return rules;
    }

    private static string StripComments(string css)
    {
        var sb = new StringBuilder(css.Length);
        char quote = '\0';
        for (var i = 0; i < css.Length; i++)
        {
            var c = css[i];
            if (quote != '\0') { sb.Append(c); if (c == '\\' && i + 1 < css.Length) sb.Append(css[++i]); else if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; sb.Append(c); continue; }
            if (c == '/' && i + 1 < css.Length && css[i + 1] == '*') { var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? css.Length : end + 1; sb.Append(' '); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static int CloseOf(string text, int start, int end)
    {
        int depth = 1; char quote = '\0';
        for (var i = start; i < end; i++) { if (CssText.StepQuote(text, ref i, ref quote)) continue; if (text[i] == '{') depth++; else if (text[i] == '}' && --depth == 0) return i; }
        return end;
    }

    private static void ParseBlock(string text, int start, int end, bool dark, List<CssRule> rules, ref int order)
    {
        for (var i = start; i < end;)
        {
            int open = -1, semi = -1, parens = 0; char quote = '\0';
            for (var j = i; j < end; j++)
            {
                if (CssText.StepQuote(text, ref j, ref quote)) continue;
                var c = text[j];
                if (c == '(') parens++;
                else if (c == ')') parens = Math.Max(0, parens - 1);
                else if (parens == 0 && c == '{') { open = j; break; }
                else if (parens == 0 && c == ';') { semi = j; break; }
            }
            if (open < 0) return;
            if (semi >= 0 && semi < open) { i = semi + 1; continue; }
            var prelude = text[i..open].Trim();
            var close = CloseOf(text, open + 1, end);
            if (prelude.StartsWith('@')) { if (AtRuleApplies(prelude, dark)) ParseBlock(text, open + 1, close, dark, rules, ref order); }
            else if (prelude.Length > 0 && CssText.SplitTopLevel(prelude, ',') is { Count: > 0 } sels && ParseDeclarations(text[(open + 1)..close]) is { Count: > 0 } decls)
                rules.Add(new(sels, decls, order++));
            i = close + 1;
        }
    }

    private static bool AtRuleApplies(string prelude, bool dark)
    {
        var p = prelude.ToLowerInvariant();
        if (p.StartsWith("@layer") || p.StartsWith("@supports") || p.StartsWith("@scope")) return true;
        if (!p.StartsWith("@media") || p.Contains("forced-colors: active") || p.Contains("forced-colors:active")) return false;
        if (p.Contains("prefers-color-scheme: light") || p.Contains("prefers-color-scheme:light")) return !dark;
        if (p.Contains("prefers-color-scheme: dark") || p.Contains("prefers-color-scheme:dark")) return dark;
        if (p.Contains("forced-colors: none") || p.Contains("forced-colors:none")) return true;
        if (p.Contains("prefers-reduced") || p.Contains("print") || p.Contains("hover: none") || p.Contains("pointer: coarse")) return false;
        return p.Trim() is "@media screen" or "@media all";
    }

    public static List<CssDeclaration> ParseDeclarations(string block)
    {
        var list = new List<CssDeclaration>();
        foreach (var part in CssText.SplitTopLevel(block, ';'))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            string prop = part[..colon].Trim(), val = part[(colon + 1)..].Trim();
            if (prop.Contains('{') || val.Contains('{')) continue;
            var bang = val.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
            var important = bang >= 0;
            if (important) val = val[..bang].Trim();
            list.Add(new(prop.StartsWith("--") ? prop : prop.ToLowerInvariant(), val, important));
        }
        return list;
    }
}
