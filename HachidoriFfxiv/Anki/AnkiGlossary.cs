namespace HachidoriFfxiv.Anki;

public sealed record DefinitionOptions(string? Dictionary = null, bool FirstOnly = false, bool Brief = false, bool NoDictionary = false, bool Plain = false);

/// <summary>Hachidori's Anki definition renderer matching render/glossary.js in "anki" layout.</summary>
public sealed partial class AnkiGlossary
{
    private const int MaxStructuredDataAttributes = 64, MaxStructuredDataKeyLength = 64, MaxStructuredDataValueLength = 4096, MaxLookupTextBytes = 4 * 1024;

    private static readonly HashSet<string> AllowedTags = ["a", "br", "code", "details", "div", "em", "img", "li", "ol", "p", "rp", "rt", "ruby", "small", "span", "strong", "sub", "summary", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul"];
    private static readonly HashSet<string> IgnoredTags = ["audio", "button", "canvas", "iframe", "input", "script", "source", "style", "svg", "video"];
    private static readonly HashSet<string> Blocks = ["br", "div", "li", "ol", "p", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul"];
    private static readonly (string Property, string Css)[] StyleProperties = ((string[])[
        "fontStyle", "fontWeight", "fontSize", "color", "background", "backgroundColor", "verticalAlign", "textAlign",
        "textEmphasis", "textShadow", "textDecorationLine", "textDecorationStyle", "textDecorationColor", "borderColor",
        "borderStyle", "borderRadius", "borderWidth", "clipPath", "margin", "marginTop", "marginLeft", "marginRight",
        "marginBottom", "padding", "paddingTop", "paddingLeft", "paddingRight", "paddingBottom", "wordBreak",
        "whiteSpace", "cursor", "listStyleType",
    ]).Select(p => (p, p == "textDecorationLine" ? "text-decoration" : AnkiInternal.CamelToKebab(p))).ToArray();

    private static readonly (int Low, int High)[] JapaneseRanges = [(0x3000, 0x30ff), (0x3400, 0x4dbf), (0x4e00, 0x9fff), (0xf900, 0xfaff), (0xff01, 0xff1f), (0xff21, 0xff3f), (0xff41, 0xff9f), (0xffe0, 0xffee), (0x20000, 0x2a6df), (0x2a700, 0x2ee5f), (0x2f800, 0x2fa1f), (0x30000, 0x323af)];
    private static readonly (int Low, int High)[] ChineseRanges = [(0x3100, 0x312f), (0x31a0, 0x31bf), (0xfe10, 0xfe1f), (0xfe50, 0xfe6f), (0x16fe0, 0x16fff)];

    [GeneratedRegex(@"\bvar\s*\(", RegexOptions.IgnoreCase)] private static partial Regex VarFunction();
    [GeneratedRegex("\r?\n|\r")] private static partial Regex LineBreakRegex();
    [GeneratedRegex("^[A-Za-z0-9-]{1,35}$")] private static partial Regex LangTagRegex();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*:")] private static partial Regex UriSchemeRegex();
    [GeneratedRegex("-[a-z]")] private static partial Regex InvalidDataKeyRegex();

    private readonly JsonObject request;
    private readonly Func<string, string, string?>? filenameFor;
    private readonly IReadOnlyList<(string Dictionary, string Styles)> dictionaryStyles;
    private readonly bool compactGlossaries;
    private readonly List<(string Name, List<JsonObject> Glossaries)> groups = [];

    public AnkiGlossary(JsonObject request, Func<string, string, string?>? filenameFor,
        IReadOnlyList<(string Dictionary, string Styles)> dictionaryStyles, bool compactGlossaries = false)
    {
        this.request = request; this.filenameFor = filenameFor; this.dictionaryStyles = dictionaryStyles; this.compactGlossaries = compactGlossaries;
        foreach (var g in (request["term"]?["glossaries"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = JsonUtil.Str(g["dictionary"]);
            var group = groups.FirstOrDefault(x => x.Name == name);
            if (group.Glossaries is null) groups.Add((name, [g]));
            else group.Glossaries.Add(g);
        }
    }

    public string Render(DefinitionOptions options)
    {
        var selected = groups.Where(g => options.Dictionary is null || g.Name == options.Dictionary).ToList();
        if (options.FirstOnly) selected = selected.Take(1).ToList();
        if (selected.Count == 0) return "";
        if (options.Plain) return PlainDefinition(selected, options.NoDictionary);

        var root = new HtmlElement("div") { ClassName = "yomitan-glossary" };
        root.SetStyleText("text-align: left; contain: layout paint style; isolation: isolate;");
        var list = new HtmlElement("ol");
        var images = new List<(HtmlElement Image, string Dictionary, string Path)>();
        foreach (var (name, glossaries) in selected)
            foreach (var g in glossaries)
            {
                var page = new HtmlElement("li");
                page.SetData("dictionary", name);
                page.Append(Entry(g, options.Brief, options.NoDictionary, images));
                list.Append(page);
            }
        root.Append(list);
        var names = selected.Select(s => s.Name).ToHashSet();
        DictionaryStyles.Apply(root, (long)JsonUtil.Number(request["generation"], 0), dictionaryStyles.Where(s => names.Contains(s.Dictionary)), DictionaryStyles.GlossaryScope);
        if (!options.Brief) AppendDetails(root);
        foreach (var (image, dictionary, path) in images)
            if (filenameFor?.Invoke(dictionary, path) is { } fn) image.SetAttribute("src", fn);
        StructuredContentStyle.Apply(list);
        return root.OuterHtml;
    }

    private HtmlElement Entry(JsonObject glossary, bool brief, bool noDictionary, List<(HtmlElement, string, string)>? images)
    {
        var wrapper = new HtmlElement("div");
        var tags = brief ? [] : DefinitionTagNames(glossary).Concat(ParseTagList(JsonUtil.Str(glossary["termTags"]))).Where(t => t.Length > 0).ToList();
        var name = brief || noDictionary ? "" : Alias(JsonUtil.Str(glossary["dictionary"]));
        if (tags.Count > 0 || name.Length > 0)
        {
            var meta = new HtmlElement("i") { ClassName = "yomitan-glossary-meta" };
            meta.Append($"({string.Join(", ", name.Length > 0 ? tags.Append("") : tags)}{name})");
            wrapper.Append(meta);
            wrapper.Append(" ");
        }
        wrapper.Append(ReplaceNewlines(Content(glossary, images)));
        return wrapper;
    }

    private HtmlElement Content(JsonObject glossary, List<(HtmlElement, string, string)>? images)
    {
        var body = new HtmlElement("div") { ClassName = "gsm-hoshidicts-glossary-content" };
        var dict = JsonUtil.Str(glossary["dictionary"]);
        body.SetData("hoshidictsDictionary", dict);
        AppendTextOnlyGlossary(body, JsonUtil.Str(glossary["glossary"]), dict, images);
        return body;
    }

    private static HtmlElement ReplaceNewlines(HtmlElement root)
    {
        foreach (var text in root.DescendantTexts().ToList())
        {
            var lines = LineBreakRegex().Split(text.Value);
            if (lines.Length < 2) continue;
            var rep = new List<HtmlNode>(lines.Length * 2 - 1);
            for (var i = 0; i < lines.Length; i++) { if (i > 0) rep.Add(new HtmlElement("br")); rep.Add(new HtmlText(lines[i])); }
            text.Parent!.ReplaceChild(text, rep);
        }
        return root;
    }

    private void AppendDetails(HtmlElement root)
    {
        var details = new List<string>(2);
        var rules = JsonUtil.Str(request["term"]?["rules"]);
        if (rules.Length > 0) details.Add($"Rules: {HtmlElement.EscapeText(rules)}");
        var trace = (request["trace"] as JsonArray ?? []).Select(s => HtmlElement.EscapeText(JsonUtil.Str(s?["name"]))).ToList();
        if (trace.Count > 0) details.Add($"Deinflection: {string.Join(" &gt; ", trace)}");
        if (details.Count == 0) return;
        var small = new HtmlElement("small") { ClassName = "yomitan-glossary-details" };
        small.Append(new HtmlRaw(string.Join("<br>", details)));
        root.Append(small);
    }

    private string PlainDefinition(List<(string Name, List<JsonObject> Glossaries)> selected, bool noDictionary)
    {
        var lines = new List<string>();
        foreach (var (dict, glossaries) in selected)
        {
            if (!noDictionary) lines.Add($"({HtmlElement.EscapeText(Alias(dict))})");
            foreach (var g in glossaries)
                lines.AddRange(LineBreakRegex().Split(PlainText(Content(g, null))).Select(l => l.Trim()).Where(l => l.Length > 0).Select(HtmlElement.EscapeText));
        }
        return string.Join("<br>", lines);
    }

    private static string PlainText(HtmlNode node)
    {
        var output = new StringBuilder();
        var stack = new Stack<object>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is string nl) output.Append(nl);
            else if (cur is HtmlText t) output.Append(t.Value);
            else if (cur is HtmlElement el && el.GetAttribute("aria-hidden") != "true")
            {
                if (Blocks.Contains(el.Tag)) stack.Push("\n");
                for (var i = el.Children.Count - 1; i >= 0; i--) stack.Push(el.Children[i]);
            }
        }
        return output.ToString();
    }

    private void AppendTextOnlyGlossary(HtmlElement parent, string value, string dictionary, List<(HtmlElement, string, string)>? images)
    {
        if (value.Length == 0) return;
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(value); } catch (JsonException) { parsed = JsonValue.Create(value); }
        var items = parsed is JsonArray arr ? arr.ToList() : [parsed];
        if (items.Count == 0) return;
        if (items.Any(item => item is JsonObject o && JsonUtil.Str(o["type"]) == "structured-content")) parent.AddClass("structured-content");
        if (items.Count == 1 || compactGlossaries)
        {
            for (var i = 0; i < items.Count; i++) { if (i > 0) parent.Append(" | "); AppendStructuredValue(parent, items[i], null, dictionary, images); }
            return;
        }
        var list = new HtmlElement("ul") { ClassName = "gloss-list" };
        foreach (var item in items) { var li = new HtmlElement("li") { ClassName = "gloss-item" }; AppendStructuredValue(li, item, null, dictionary, images); list.Append(li); }
        parent.Append(list);
    }

    private void AppendStructuredValue(HtmlElement parent, JsonNode? value, string? language, string dictionary, List<(HtmlElement, string, string)>? images)
    {
        switch (value)
        {
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                var text = v.GetValue<string>();
                parent.Append(text);
                if (language is null && LanguageFromText(text) is { } detected) parent.SetAttribute("lang", detected);
                return;
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number: parent.Append(JsNumber.Format(JsonUtil.Number(v, 0))); return;
            case JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False: parent.Append(v.GetValueKind() == JsonValueKind.True ? "true" : "false"); return;
            case JsonArray items: foreach (var item in items) AppendStructuredValue(parent, item, language, dictionary, images); return;
            case not JsonObject: return;
        }

        var record = (JsonObject)value;
        var type = JsonUtil.Str(record["type"]);
        if (type == "structured-content") { AppendStructuredValue(parent, record["content"], language, dictionary, images); return; }
        if (type == "text") { AppendStructuredValue(parent, record.ContainsKey("text") ? record["text"] : record["content"], language, dictionary, images); return; }

        var tag = type == "image" ? "img" : JsonUtil.Str(record["tag"]).ToLowerInvariant();
        if (IgnoredTags.Contains(tag)) return;
        if (!AllowedTags.Contains(tag)) { if (record.ContainsKey("content")) AppendStructuredValue(parent, record["content"], language, dictionary, images); return; }
        if (tag == "img") { if (NormalizeMediaPath(record["path"]) is { } path && images is not null) AppendImage(parent, record, dictionary, path, images); return; }

        var el = new HtmlElement(tag);
        el.AddClass($"gloss-sc-{tag}");
        ApplyStructuredStyle(el, record["style"] as JsonObject);
        ApplyStructuredData(el, record["data"] as JsonObject);
        var childLang = language;
        if (record["lang"] is JsonValue lv && lv.GetValueKind() == JsonValueKind.String && LangTagRegex().IsMatch(lv.GetValue<string>()))
            el.SetAttribute("lang", childLang = lv.GetValue<string>());
        if (tag is "td" or "th")
            foreach (var (prop, attr) in new[] { ("colSpan", "colspan"), ("rowSpan", "rowspan") })
                if (JsNumberOf(record[prop]) is >= 1 and <= 32 and var span && Math.Floor(span) == span) el.SetAttribute(attr, JsNumber.Format(span));
        if (record["title"] is JsonValue tv && tv.GetValueKind() == JsonValueKind.String && tv.GetValue<string>().Length <= 4096)
            el.SetAttribute("title", tv.GetValue<string>());
        if (tag == "details" && record["open"] is JsonValue open && open.GetValueKind() == JsonValueKind.True) el.SetAttribute("open", "");

        var external = false;
        if (tag == "a")
        {
            el.AddClass("gloss-link", "gsm-hoshidicts-structured-link");
            var link = ParseStructuredLink(record["href"]);
            if (link is { Internal: true })
            {
                el.SetAttribute("href", "#"); el.SetData("external", "false"); el.SetData("hoshidictsQuery", link.Query);
                if (link.PrimaryReading.Length > 0) el.SetData("hoshidictsReading", link.PrimaryReading);
            }
            else if (link is not null)
            {
                el.SetAttribute("href", link.Href); el.SetAttribute("target", "_blank"); el.SetAttribute("rel", "noopener noreferrer"); el.SetData("external", "true");
                external = true;
            }
        }
        var contentParent = tag == "a" ? el.Append(new HtmlElement("span") { ClassName = "gloss-link-text" }) : el;
        if (tag == "table") { var c = new HtmlElement("div") { ClassName = "gloss-sc-table-container" }; c.Append(el); parent.Append(c); }
        else parent.Append(el);

        if (tag != "br" && record.ContainsKey("content")) AppendStructuredValue(contentParent, record["content"], childLang, dictionary, images);
        if (external)
        {
            var icon = new HtmlElement("span") { ClassName = "gloss-link-external-icon icon" };
            icon.SetData("icon", "external-link"); icon.SetAttribute("aria-hidden", "true");
            el.Append(icon);
        }
    }

    private static void AppendImage(HtmlElement parent, JsonObject value, string dictionary, string path, List<(HtmlElement, string, string)> images)
    {
        var img = new HtmlElement("img") { ClassName = "gloss-sc-img" };
        images.Add((img, dictionary, path));
        img.SetAttribute("alt", value["title"] is JsonValue t && t.GetValueKind() == JsonValueKind.String ? t.GetValue<string>() : "Dictionary image");
        img.SetStyle("max-width", "100%"); img.SetStyle("object-fit", "contain");
        var units = JsonUtil.Str(value["sizeUnits"]) == "em" ? "em" : "px";
        static bool Pos(double? s) => s is { } v && double.IsFinite(v) && v > 0;
        double? Read(string k) => JsonUtil.TryNumber(value[k], out var d) ? d : null;
        var pref = (Read("preferredWidth"), Read("preferredHeight"));
        var styled = Pos(pref.Item1) || Pos(pref.Item2) ? pref : units == "em" ? (Read("width"), Read("height")) : ((double?)null, (double?)null);
        foreach (var (dim, own, style) in new[] { ("width", Read("width"), styled.Item1), ("height", Read("height"), styled.Item2) })
        {
            if (units == "px" && Pos(own)) img.SetAttribute(dim, JsNumber.Format(own!.Value));
            if (Pos(style)) img.SetStyle(dim, JsNumber.Format(style!.Value) + units);
        }
        if (img.Style.Get("width") is not null && img.Style.Get("height") is null) img.SetStyle("height", "auto");
        else if (img.Style.Get("height") is not null && img.Style.Get("width") is null) img.SetStyle("width", "auto");
        parent.Append(img);
    }

    private static string? NormalizeMediaPath(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        var val = v.GetValue<string>();
        if (val.Length is < 1 or > 4096 || val.Any(c => c == '\\' || c < 0x20 || c == 0x7f) || val.StartsWith('/') || UriSchemeRegex().IsMatch(val)) return null;
        return val.Split('/').Any(c => c.Length == 0 || c is "." or "..") ? null : val;
    }

    private static void ApplyStructuredStyle(HtmlElement el, JsonObject? style)
    {
        if (style is null) return;
        foreach (var (prop, css) in StyleProperties)
        {
            var raw = style[prop];
            string? val = raw switch
            {
                JsonValue n when n.GetValueKind() == JsonValueKind.Number && prop.StartsWith("margin", StringComparison.Ordinal) && prop.Length > 6 => JsNumber.Format(JsonUtil.Number(n, 0)) + "em",
                JsonArray arr when prop == "textDecorationLine" => string.Join(' ', arr.Select(JsonUtil.Str)),
                JsonValue s when s.GetValueKind() == JsonValueKind.String => s.GetValue<string>(),
                _ => null,
            };
            if (val is null || val.Contains('\\') || AnkiInternal.UnsafeStyleFunction().IsMatch(val) || VarFunction().IsMatch(val)) continue;
            el.SetStyle(css, val);
        }
    }

    private static void ApplyStructuredData(HtmlElement el, JsonObject? data)
    {
        if (data is null) return;
        var count = 0;
        foreach (var (key, raw) in data)
        {
            if (count >= MaxStructuredDataAttributes) break;
            var val = raw switch
            {
                JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
                JsonValue n when n.GetValueKind() == JsonValueKind.Number => JsNumber.Format(JsonUtil.Number(n, 0)),
                JsonValue b when b.GetValueKind() is JsonValueKind.True or JsonValueKind.False => b.GetValueKind() == JsonValueKind.True ? "true" : "false",
                _ => null,
            };
            if (val is null || key.Length is 0 or > MaxStructuredDataKeyLength || val.Length > MaxStructuredDataValueLength || val.Any(c => c < 0x20 || c == 0x7f)) continue;
            var prop = "sc" + key[..1].ToUpperInvariant() + key[1..];
            if (InvalidDataKeyRegex().IsMatch(prop)) continue;
            var attr = "data-" + AnkiInternal.CamelToKebab(prop);
            if (attr.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '>' or '/' or '=' or '<')) continue;
            el.SetAttribute(attr, val);
            count++;
        }
    }

    private sealed record StructuredLink(bool Internal, string Href, string Query, string PrimaryReading);

    private static StructuredLink? ParseStructuredLink(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        var href = v.GetValue<string>();
        if (href.Length is 0 or > 4096) return null;
        if (href.StartsWith('?'))
        {
            var parms = new Dictionary<string, string>();
            try
            {
                foreach (var part in href[1..].Split('&'))
                {
                    var eq = part.IndexOf('=');
                    parms.TryAdd(Uri.UnescapeDataString((eq < 0 ? part : part[..eq]).Replace('+', ' ')),
                        Uri.UnescapeDataString((eq < 0 ? "" : part[(eq + 1)..]).Replace('+', ' ')));
                }
            }
            catch (UriFormatException) { return null; }
            static string Bounded(string? s) => s is null ? "" : s.Length > MaxLookupTextBytes ? s[..MaxLookupTextBytes] : s;
            var query = Bounded(parms.GetValueOrDefault("query")).Trim();
            return query.Length == 0 ? null : new StructuredLink(true, "#", query, Bounded(parms.GetValueOrDefault("primary_reading")).Trim());
        }
        if (href.Any(c => c < 0x20 || c == 0x7f)) return null;
        var src = href.Trim();
        return (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            && Uri.TryCreate(src, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
            ? new StructuredLink(false, uri.AbsoluteUri, "", "") : null;
    }

    public static string? LanguageFromText(string text)
    {
        static bool Any(string t, (int Low, int High)[] r) => t.EnumerateRunes().Any(x => r.Any(rng => x.Value >= rng.Low && x.Value <= rng.High));
        return Any(text, JapaneseRanges) ? "ja" : Any(text, ChineseRanges) ? "zh" : null;
    }

    private static IEnumerable<string> DefinitionTagNames(JsonObject glossary) =>
        glossary["tags"] is JsonArray tags ? tags.Select(t => JsonUtil.Str(t?["name"])) : ParseTagList(JsonUtil.Str(glossary["definitionTags"]));

    public static IEnumerable<string> ParseTagList(string value) => value.Split(' ').Where(s => s.Length > 0);
    private string Alias(string dictionary) => request["dictionaryAliases"] is JsonObject a && a.ContainsKey(dictionary) ? JsonUtil.Str(a[dictionary]) : dictionary;

    private static double JsNumberOf(JsonNode? node) => node switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => JsonUtil.Number(v, double.NaN),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => 1,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Trim() is var s && s.Length == 0 ? 0
            : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN,
        _ => double.NaN,
    };
}
