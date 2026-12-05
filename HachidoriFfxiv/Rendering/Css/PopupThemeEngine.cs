namespace HachidoriFfxiv.Rendering.Css;

/// <summary>Computes a <see cref="PopupTheme"/> from Hachidori's theme stylesheets and custom popup CSS.</summary>
public static partial class PopupThemeEngine
{
    public enum Role { Host, Popup, PopupFrame, PopupOrnament, Scroll, Entry, EntrySibling, Section, Headword, Reading, Definitions, DictionaryChip, TagChip, FrequencyChip, InflectionChip, PitchMark, Button, Link }

    private static readonly Dictionary<string, Role> ClassRoles = new()
    {
        ["gsm-hoshidicts-popup"] = Role.Popup,
        ["jl-scroll"] = Role.Scroll, ["nazeka-scroll"] = Role.Scroll, ["plain-scroll"] = Role.Scroll, ["crystal-scroll"] = Role.Scroll, ["gsm-hoshidicts-scroll"] = Role.Scroll, ["gsm-hoshidicts-content"] = Role.Scroll,
        ["gsm-hoshidicts-entry"] = Role.Entry, ["jl-entry"] = Role.Entry, ["crystal-result"] = Role.Entry,
        ["gsm-hoshidicts-glossary-card"] = Role.Section, ["crystal-block"] = Role.Section,
        ["gsm-hoshidicts-expression"] = Role.Headword, ["jl-spelling"] = Role.Headword, ["nazeka-word"] = Role.Headword, ["crystal-spelling"] = Role.Headword,
        ["gsm-hoshidicts-reading"] = Role.Reading, ["jl-reading"] = Role.Reading, ["nazeka-reading"] = Role.Reading, ["crystal-reading"] = Role.Reading,
        ["gsm-hoshidicts-definitions"] = Role.Definitions, ["nazeka-sense"] = Role.Definitions,
        ["gsm-hoshidicts-tag-dictionary"] = Role.DictionaryChip, ["gsm-hoshidicts-dictionary"] = Role.DictionaryChip, ["jl-dictionary"] = Role.DictionaryChip, ["nazeka-dictionary"] = Role.DictionaryChip, ["crystal-plaque"] = Role.DictionaryChip, ["crystal-dictionary"] = Role.DictionaryChip,
        ["gsm-hoshidicts-tag"] = Role.TagChip, ["crystal-tag"] = Role.TagChip,
        ["gsm-hoshidicts-tag-frequency"] = Role.FrequencyChip, ["jl-frequency"] = Role.FrequencyChip, ["nazeka-frequency"] = Role.FrequencyChip, ["crystal-frequency"] = Role.FrequencyChip,
        ["jl-deconj"] = Role.InflectionChip, ["nazeka-deconj"] = Role.InflectionChip, ["gsm-hoshidicts-inflection"] = Role.InflectionChip, ["crystal-deconj"] = Role.InflectionChip,
        ["jl-mora"] = Role.PitchMark, ["gsm-hoshidicts-pitch-mora"] = Role.PitchMark,
        ["gsm-hoshidicts-audio-button"] = Role.Button, ["gsm-hoshidicts-mine-button"] = Role.Button, ["gsm-hoshidicts-link"] = Role.Link,
    };

    private static readonly Dictionary<string, Role> ElementRoles = new() { ["button"] = Role.Button, ["rt"] = Role.Reading, ["a"] = Role.Link };
    private static readonly HashSet<string> AncestorClasses = ["gsm-hoshidicts-popup", "gsm-hoshidicts-entry", "jl-entry", "crystal-result", "jl-scroll", "nazeka-scroll", "plain-scroll", "crystal-scroll", "gsm-hoshidicts-scroll", "gsm-hoshidicts-content", "gsm-hoshidicts-entry-actions", "jl-top", "crystal-head", "crystal-word", "gsm-hoshidicts-headword", "gsm-hoshidicts-entry-header", "crystal-banner", "jl-frequency", "gsm-hoshidicts-definitions", "crystal-block", "gsm-hoshidicts-expression", "gsm-hoshidicts-glossary-card", "gsm-hoshidicts-tags", "gsm-hoshidicts-frequency-metadata", "gsm-hoshidicts-audio-control", "jl-header", "crystal-senses", "crystal-sense", "gsm-hoshidicts-entry-body"];
    private static readonly HashSet<string> BlockedPseudo = ["hover", "focus", "focus-visible", "focus-within", "active", "disabled", "checked", "empty", "has", "first-child", "last-child", "only-child", "nth-child", "nth-of-type", "first-of-type", "last-of-type", "placeholder-shown", "visited", "target", "lang", "dir", "where", "defined", "popover-open"];

    private sealed record Match(Role Role, int Specificity);
    private readonly record struct Winner(string Value, bool Important, int Specificity, int Order);
    public sealed record Input(string Renderer, string Palette, string Variant, string ThemeCss, string CustomCss, float OpacityPercent);

    [GeneratedRegex(@"^\s*(?::host(?:\((?<cond>[^)]*)\))?|:root|html(?<cond>(?:\[[^\]]*\])*))(?<rest>.*)$", RegexOptions.Singleline)] private static partial Regex HostPrefix();
    [GeneratedRegex(@"\[\s*(?<name>[\w-]+)\s*=\s*[""']?(?<value>[^""'\]]*)[""']?\s*\]")] private static partial Regex AttributeEquals();
    [GeneratedRegex(@"(?<!:):(?!:)(?!not\()(?!is\()")] private static partial Regex PseudoClassRegex();
    [GeneratedRegex(@":not\((?:[^()]|\([^()]*\))*\)")] private static partial Regex NotPseudoRegex();
    [GeneratedRegex(@"(?<!:):([a-z-]+)")] private static partial Regex PseudoNameRegex();
    [GeneratedRegex(@"^(?:ruby|li|ol|ul|div|span|\*)$")] private static partial Regex SimpleAncestorRegex();
    [GeneratedRegex(@":(?:is|matches)\(")] private static partial Regex IsMatchesRegex();
    [GeneratedRegex(@"\.([A-Za-z0-9_-]+)")] private static partial Regex ClassNameRegex();
    [GeneratedRegex(@"::([a-z-]+)")] private static partial Regex PseudoElementRegex();
    [GeneratedRegex(@"^[a-z]+")] private static partial Regex ElementTagRegex();

    public static PopupTheme Compute(Input input)
    {
        var (dark, styles) = (true, Cascade(input, true));
        var scheme = (styles.Value(Role.Popup, "color-scheme") ?? styles.Value(Role.Host, "color-scheme") ?? "dark").Trim();
        if (scheme.StartsWith("light", StringComparison.OrdinalIgnoreCase) && !scheme.Contains("dark")) { dark = false; styles = Cascade(input, false); }
        return Build(input, styles, dark);
    }

    private sealed class Styles
    {
        public readonly Dictionary<Role, Dictionary<string, Winner>> Props = new();
        public void Set(Role role, CssDeclaration d, int specificity, int order)
        {
            if (!Props.TryGetValue(role, out var map)) Props[role] = map = new();
            var next = new Winner(d.Value, d.Important, specificity, order);
            if (!map.TryGetValue(d.Property, out var old) || (next.Important != old.Important ? next.Important : next.Specificity != old.Specificity ? next.Specificity > old.Specificity : next.Order >= old.Order))
                map[d.Property] = next;
        }
        public string? Raw(Role role, string prop) => Props.TryGetValue(role, out var m) && m.TryGetValue(prop, out var w) ? w.Value : null;
        public string? Value(Role role, string prop) => Raw(role, prop) is { } raw ? Substitute(raw, role, 0) : null;
        public string? Variable(Role role, string name) => ResolveVar(role, name, 0);

        private string? ResolveVar(Role role, string name, int depth)
        {
            foreach (var scope in new[] { role, Role.Popup, Role.Host }.Distinct()) if (Raw(scope, name) is { } v) return Substitute(v, scope, depth);
            return null;
        }

        private string Substitute(string value, Role role, int depth)
        {
            if (depth > 16) return value;
            for (var idx = value.IndexOf("var(", StringComparison.Ordinal); idx >= 0;)
            {
                var close = CssText.MatchingParen(value, idx + 3);
                if (close < 0) break;
                var inner = value[(idx + 4)..close];
                var parts = CssText.SplitTopLevel(inner, ',');
                var name = parts.Count > 0 ? parts[0] : "";
                var fallback = parts.Count > 1 ? inner[(inner.IndexOf(name, StringComparison.Ordinal) + name.Length)..].TrimStart().TrimStart(',').Trim() : null;
                var replacement = ResolveVar(role, name, depth + 1) ?? (fallback is null ? "" : Substitute(fallback, role, depth + 1));
                value = value[..idx] + replacement + value[(close + 1)..];
                idx = value.IndexOf("var(", idx + replacement.Length, StringComparison.Ordinal);
            }
            return value.Trim();
        }
    }

    private static Styles Cascade(Input input, bool dark)
    {
        var rules = new List<CssRule>();
        CssParser.Parse(input.ThemeCss, dark, rules);
        CssParser.Parse(input.CustomCss, dark, rules, 1_000_000);
        var (attrs, styles) = (new Dictionary<string, string> { ["data-hoshidicts-theme"] = input.Palette, ["data-hoshidicts-theme-variant"] = input.Variant }, new Styles());
        foreach (var rule in rules) foreach (var sel in rule.Selectors) foreach (var m in Analyze(sel, attrs)) foreach (var decl in rule.Declarations) styles.Set(m.Role, decl, m.Specificity, rule.Order);
        foreach (var d in new CssDeclaration[] { new("--gsm-hoshidicts-popup-opacity", $"{input.OpacityPercent.ToString(CultureInfo.InvariantCulture)}%", false), new("--gsm-hoshidicts-popup-scale", "100%", false), new("--gsm-hoshidicts-page-zoom", "1", false) })
            styles.Set(Role.Host, d, 1_000_000, int.MaxValue);
        return styles;
    }

    private static IEnumerable<Match> Analyze(string selector, Dictionary<string, string> attrs)
    {
        int specificity = 0; var rest = selector.Trim();
        var host = HostPrefix().Match(rest);
        if (host.Success)
        {
            var cond = host.Groups["cond"].Value;
            foreach (System.Text.RegularExpressions.Match attr in AttributeEquals().Matches(cond))
            {
                if (!attrs.TryGetValue(attr.Groups["name"].Value, out var actual) || actual != attr.Groups["value"].Value) yield break;
                specificity += 10;
            }
            if (cond.Contains('[') && !AttributeEquals().IsMatch(cond)) yield break;
            rest = host.Groups["rest"].Value.Trim(); specificity += 1;
            if (rest.Length == 0) { yield return new Match(Role.Host, specificity); yield break; }
        }

        var compounds = new List<string>(); bool sibling = false; int depth = 0, start = 0;
        for (var i = 0; i <= rest.Length; i++)
        {
            var c = i < rest.Length ? rest[i] : ' ';
            if (c is '(' or '[') depth++; else if (c is ')' or ']') depth--;
            else if (depth == 0 && (char.IsWhiteSpace(c) || c is '>' or '+' or '~' || i == rest.Length))
                { if (i > start) compounds.Add(rest[start..i]); if (c is '+' or '~') sibling = true; start = i + 1; }
        }
        if (compounds.Count == 0) yield break;
        for (var i = 0; i < compounds.Count - 1; i++) { if (!AncestorOk(compounds[i])) yield break; specificity += CompoundSpecificity(compounds[i]); }
        var last = compounds[^1]; specificity += CompoundSpecificity(last);
        foreach (var role in CompoundRoles(last, sibling)) yield return new Match(role, specificity);
    }

    private static int CompoundSpecificity(string c) => c.Sum(ch => ch is '.' or '[' ? 10 : ch == '#' ? 100 : 0) + PseudoClassRegex().Count(c) * 10 + (c.Length > 0 && char.IsLetter(c[0]) ? 1 : 0);
    private static bool HasBlockedState(string c) { var w = NotPseudoRegex().Replace(c, ""); return w.Contains('[') || PseudoNameRegex().Matches(w).Any(m => BlockedPseudo.Contains(m.Groups[1].Value)); }
    private static bool AncestorOk(string c) => !HasBlockedState(c) && (Classes(c) is var cls && cls.Count == 0 ? SimpleAncestorRegex().IsMatch(c) : cls.Any(AncestorClasses.Contains));
    private static List<string> Classes(string c) => ClassNameRegex().Matches(NotPseudoRegex().Replace(IsMatchesRegex().Replace(c, " "), "")).Select(m => m.Groups[1].Value).ToList();

    private static IEnumerable<Role> CompoundRoles(string compound, bool sibling)
    {
        if (HasBlockedState(compound)) yield break;
        string? pseudoElement = null;
        if (PseudoElementRegex().Match(compound) is { Success: true } pe) { pseudoElement = pe.Groups[1].Value; compound = compound[..pe.Index]; }
        var roles = new HashSet<Role>();
        foreach (var cls in Classes(compound)) if (ClassRoles.TryGetValue(cls, out var role)) roles.Add(role);
        if (roles.Count == 0 && ElementTagRegex().Match(compound).Value is { Length: > 0 } el && ElementRoles.TryGetValue(el, out var elRole)) roles.Add(elRole);
        foreach (var role in roles)
        {
            if (pseudoElement is not null) { if (role == Role.Popup && pseudoElement == "before") yield return Role.PopupFrame; else if (role == Role.Popup && pseudoElement == "after") yield return Role.PopupOrnament; continue; }
            yield return role == Role.Entry && sibling ? Role.EntrySibling : role;
        }
    }

    private static PopupTheme Build(Input input, Styles s, bool dark)
    {
        Vector4? Color(Role role, string prop) => CssColor.Parse(s.Value(role, prop), dark);
        Vector4? Var(string name) => CssColor.Parse(s.Variable(Role.Popup, name), dark);

        var basePx = FontSize(s.Value(Role.Popup, "font-size") ?? s.Value(Role.Popup, "font")) ?? 16f;
        var popup = Box(s, Role.Popup, dark, basePx);
        var text = popup.Color ?? Var("--hoshidicts-text") ?? (dark ? new Vector4(0.9f, 0.9f, 0.9f, 1) : new Vector4(0.07f, 0.07f, 0.07f, 1));
        popup.Color = text;
        var opacity = Math.Clamp(input.OpacityPercent / 100f, 0, 1);
        popup.Background ??= dark ? new Vector4(0.12f, 0.12f, 0.14f, opacity) : new Vector4(1, 1, 1, opacity);
        var background = popup.Background.Value with { W = 1 };
        Vector4 MixBg(Vector4 c, float amount) => CssColor.Mix(c, amount, background, 1 - amount);

        var frame = s.Props.ContainsKey(Role.PopupFrame) ? Box(s, Role.PopupFrame, dark, basePx) : null;
        var accent = Var("--hoshidicts-accent") ?? frame?.BorderColor ?? Color(Role.Link, "color") ?? new Vector4(0.6f, 0.55f, 0.9f, 1);
        var ornament = s.Value(Role.PopupOrnament, "background") ?? s.Value(Role.PopupOrnament, "background-image");
        var crest = ornament is not null && ornament.Contains("url(", StringComparison.Ordinal) && (CssText.Length(s.Value(Role.PopupOrnament, "width")) ?? 0) >= 60;
        var (entry, sibling) = (Box(s, Role.Entry, dark, basePx), Box(s, Role.EntrySibling, dark, basePx));
        var (separator, sepWidth) = (sibling.BorderTopColor ?? (entry.BorderTopWidth > 0 ? entry.BorderTopColor : null), sibling.BorderTopColor is not null ? sibling.BorderTopWidth : entry.BorderTopWidth);
        var section = s.Props.ContainsKey(Role.Section) && Box(s, Role.Section, dark, basePx) is { HasPaint: true } sec ? sec : null;
        var (headwordBox, readingBox) = (Box(s, Role.Headword, dark, basePx), Box(s, Role.Reading, dark, basePx));
        var headwordPx = headwordBox.FontSize ?? FontSize(s.Variable(Role.Popup, "--hd-font-headword"));

        CssBox ChipBox(Role role, Vector4 fallbackBg)
        {
            var box = Box(s, role, dark, basePx);
            bool hasFill = box.Background is { W: > 0.05f }, hasBorder = box.BorderWidth > 0 && box.BorderColor is { W: > 0 };
            if (!hasFill && !hasBorder) box.Background = box.Color is { } c ? MixBg(c, 0.14f) : fallbackBg;
            box.Color ??= text;
            if (box.Radius <= 0 && !hasBorder) box.Radius = 3;
            return box;
        }

        var (tag, buttonBox) = (ChipBox(Role.TagChip, MixBg(text, 0.16f)), Box(s, Role.Button, dark, basePx));
        var (buttonBg, buttonText) = (buttonBox.Background ?? CssColor.Transparent, buttonBox.Color is { } bc && bc != Vector4.Zero ? bc : text);
        var pitch = CssColor.Parse(BorderColorOf(s.Value(Role.PitchMark, "border") ?? s.Value(Role.PitchMark, "border-color")), dark) ?? accent;
        var scrollbar = s.Value(Role.Scroll, "scrollbar-color") is { } sc && CssText.SplitTopLevel(sc, ' ') is { Count: >= 1 } parts ? CssColor.Parse(parts[0], dark) : null;

        return new PopupTheme
        {
            Renderer = input.Renderer, Palette = input.Palette, Variant = input.Variant, Dark = dark, BaseFontPx = basePx,
            Popup = popup, Frame = frame is { HasPaint: true } ? frame : null, Crest = crest, CrestGold = frame?.BorderColor ?? Var("--crystal-gold") ?? accent,
            Text = text, TextMuted = Var("--hoshidicts-text-muted") ?? Var("--crystal-muted") ?? MixBg(text, 0.62f),
            Accent = accent, Link = Color(Role.Link, "color") ?? Var("--crystal-link") ?? accent, Highlight = accent with { W = 0.35f },
            PitchLine = pitch, Headword = headwordBox.Color, Reading = readingBox.Color, HeadwordScale = Math.Clamp(headwordPx is { } hp ? hp / basePx : 1.7f, 1f, 3f),
            Entry = entry, Separator = separator is { W: > 0 } ? separator : null, SeparatorWidth = Math.Max(1, sepWidth), Section = section,
            DictionaryChip = ChipBox(Role.DictionaryChip, MixBg(accent, 0.3f)), TagChip = tag, FrequencyChip = ChipBox(Role.FrequencyChip, MixBg(Var("--hoshidicts-frequency") ?? accent, 0.22f)),
            InflectionChip = ChipBox(Role.InflectionChip, MixBg(text, 0.12f)), CountChip = new CssBox { Background = MixBg(accent, 0.22f), Color = text, Radius = tag.Radius, BorderColor = accent, BorderWidth = 1 },
            Button = buttonBg, ButtonHovered = buttonBg.W > 0.05f ? CssColor.Mix(buttonBg, 0.8f, text, 0.2f) : accent with { W = 0.22f },
            ButtonText = buttonText, ButtonBorder = buttonBox.BorderWidth > 0 ? buttonBox.BorderColor : null, ButtonRadius = buttonBox.Radius > 0 ? buttonBox.Radius : 4, Scrollbar = scrollbar,
        };
    }

    private static float? FontSize(string? value)
    {
        if (value is null) return null;
        foreach (var tok in CssText.SplitTopLevel(value, ' ')) if (tok.Split('/')[0] is var t && t.EndsWith("px") && CssText.Length(t) is > 0 and var px) return px;
        return null;
    }

    private static string? BorderColorOf(string? border) => border is null ? null : CssText.SplitTopLevel(border, ' ').FirstOrDefault(t => CssText.Length(t) is null && t is not ("solid" or "dotted" or "dashed" or "double" or "none"));

    private static CssBox Box(Styles s, Role role, bool dark, float basePx)
    {
        var box = new CssBox();
        string? V(string p) => s.Value(role, p);
        Vector4? C(string? v) => CssColor.Parse(v, dark);

        box.Color = C(V("color")); box.FontSize = FontSize(V("font-size") ?? V("font"));
        foreach (var src in new[] { V("background"), V("background-image") })
        {
            if (src is null) continue;
            foreach (var layer in CssText.SplitTopLevel(src, ','))
            {
                var l = layer.Trim();
                if (l.StartsWith("linear-gradient(", StringComparison.OrdinalIgnoreCase))
                {
                    var stops = CssText.SplitTopLevel(l[16..^1], ',').Select(stop => C(CssText.SplitTopLevel(stop, ' ').FirstOrDefault())).Where(c => c is not null).ToList();
                    if (stops.Count >= 2 && box.GradientTop is null) (box.GradientTop, box.GradientBottom) = (stops[0], stops[^1]);
                }
                else if (!l.Contains("gradient(") && !l.Contains("url("))
                {
                    foreach (var tok in CssText.SplitTopLevel(l, ' ')) if (C(tok) is { } c) box.Background = c;
                    if (l == "none") box.Background = CssColor.Transparent;
                }
            }
        }
        if (C(V("background-color")) is { } bgc) box.Background = bgc;

        ParseBorder(V("border"), out box.BorderWidth, out box.BorderColor, dark);
        if (V("border-width") is { } bw && CssText.Length(CssText.SplitTopLevel(bw, ' ').FirstOrDefault(), basePx) is { } w) box.BorderWidth = w;
        if (C(V("border-color")) is { } bcol) box.BorderColor = bcol;
        if (V("border-image") is not null || V("border-image-source") is not null) { box.BorderWidth = 1; box.BorderColor = box.Background is { } fill && box.Color is { } ink ? CssColor.Mix(fill, 0.5f, ink, 0.5f) : box.Color; }
        if (box.BorderColor is null && box.BorderWidth > 0) box.BorderColor = box.Color;
        ParseBorder(V("border-top"), out var topW, out var topCol, dark);
        if (topCol is not null) (box.BorderTopWidth, box.BorderTopColor) = (topW, topCol);
        if (V("border-radius") is { } rad && CssText.Length(CssText.SplitTopLevel(rad, ' ').FirstOrDefault(), basePx) is { } r) box.Radius = r;
        if (V("inset") is { } ins && CssText.Length(CssText.SplitTopLevel(ins, ' ').FirstOrDefault(), basePx) is { } iVal) box.Inset = iVal;

        if (V("padding") is { } pad)
        {
            var p = CssText.SplitTopLevel(pad, ' ').Select(t => CssText.Length(t, basePx) ?? 0).ToList();
            box.Padding = p.Count switch { 1 => new(p[0], p[0], p[0], p[0]), 2 => new(p[0], p[1], p[0], p[1]), 3 => new(p[0], p[1], p[2], p[1]), >= 4 => new(p[0], p[1], p[2], p[3]), _ => default };
        }
        if (V("box-shadow") is { } shadow && shadow != "none")
            foreach (var layer in CssText.SplitTopLevel(shadow, ','))
            {
                var tokens = CssText.SplitTopLevel(layer, ' ');
                var insetShadow = tokens.Remove("inset");
                var lens = new List<float>(); Vector4? col = null;
                foreach (var t in tokens) if (CssText.Length(t, basePx) is { } len) lens.Add(len); else col ??= C(t);
                if (col is not null && lens.Count >= 2) box.Shadows.Add(new(col.Value, lens[0], lens[1], lens.Count > 2 ? lens[2] : 0, lens.Count > 3 ? lens[3] : 0, insetShadow));
            }
        return box;
    }

    private static void ParseBorder(string? value, out float width, out Vector4? color, bool dark)
    {
        (width, color) = (0, null);
        if (value is null) return;
        if (value.Trim() is "none" or "0") { color = CssColor.Transparent; return; }
        var style = "solid";
        foreach (var tok in CssText.SplitTopLevel(value, ' '))
        {
            if (CssText.Length(tok) is { } w) width = w;
            else if (tok is "solid" or "dotted" or "dashed" or "double" or "groove" or "ridge" or "inset" or "outset" or "none" or "hidden") style = tok;
            else if (tok == "thin") width = 1; else if (tok == "medium") width = 3;
            else color = CssColor.Parse(tok, dark) ?? color;
        }
        if (style is "none" or "hidden") width = 0; else if (width == 0 && color is not null) width = 3;
    }
}
