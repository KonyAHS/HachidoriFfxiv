using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering.Css;

namespace HachidoriFfxiv.Rendering;

/// <summary>Turns a Yomitan glossary (strings and structured content) into <see cref="RichBlock"/>s.</summary>
public sealed class GlossaryBuilder
{
    private readonly List<RichBlock> blocks = [];
    private readonly bool showAttribution;
    private readonly string dictionary;
    private RichBlock? current;
    private float indent;
    private string? pendingMarker;

    private GlossaryBuilder(float baseIndent, bool showAttribution, string dictionary)
        => (indent, this.showAttribution, this.dictionary) = (baseIndent, showAttribution, dictionary);

    private readonly record struct Style(uint Color, float Scale, bool Bold, bool Underline, bool Strike, bool Link);

    public static List<RichBlock> Build(JsonNode? glossary, float baseIndent, bool showAttribution, string dictionary = "")
    {
        var b = new GlossaryBuilder(baseIndent, showAttribution, dictionary);
        var style = new Style(0, 1f, false, false, false, false);
        if (glossary is JsonArray items)
        {
            var many = items.Count > 1;
            var number = 1;
            foreach (var item in items)
            {
                b.Break();
                if (many) b.pendingMarker = $"{number++}.";
                b.indent += many ? 1.4f : 0f;
                b.Visit(item, style, isItem: true);
                b.Break();
                b.indent -= many ? 1.4f : 0f;
            }
        }
        else b.Visit(glossary, style, isItem: true);
        b.Break();
        return b.blocks.Where(x => !x.IsEmpty).ToList();
    }

    private void Visit(JsonNode? node, Style style, bool isItem = false)
    {
        switch (node)
        {
            case null: return;
            case JsonValue v: Text(LookupResult.Str(v), style); return;
            case JsonArray a: foreach (var child in a) Visit(child, style); return;
            case JsonObject o when isItem:
                switch (LookupResult.Str(o["type"]))
                {
                    case "text": Text(LookupResult.Str(o["text"]), style); return;
                    case "structured-content": Visit(o["content"], style); return;
                    case "image": Image(o, style); return;
                    default: Element(o, style); return;
                }
            case JsonObject o: Element(o, style); return;
        }
    }

    private void Element(JsonObject el, Style style)
    {
        var tag = LookupResult.Str(el["tag"]).ToLowerInvariant();
        var dataContent = LookupResult.Str((el["data"] as JsonObject)?["content"]);
        if (!showAttribution && dataContent is "attribution" or "attribution-footnote") return;

        var css = el["style"] as JsonObject;
        var next = ApplyStyle(style, css, tag);
        var marginLeft = Em(css?["marginLeft"]) + Em(css?["paddingLeft"]);
        var content = el["content"];

        switch (tag)
        {
            case "br": Text("\n", style); return;
            case "img" or "image": Image(el, style); return;
            case "ruby": Ruby(el, next); return;
            case "rt" or "rp": return;
            case "ul" or "ol":
                Break();
                var listType = ListStyle(css) ?? (tag == "ol" ? null : "•");
                var number = 1;
                indent += 1.2f + marginLeft;
                foreach (var child in Children(content))
                {
                    if (child is JsonObject li && LookupResult.Str(li["tag"]) == "li")
                    {
                        pendingMarker = ListStyle(li["style"] as JsonObject) ?? listType ?? $"{number}.";
                        number++;
                        Element(li, next);
                    }
                    else Visit(child, next);
                }
                Break();
                indent -= 1.2f + marginLeft;
                return;
            case "li" or "div" or "p" or "details" or "summary" or "table" or "thead" or "tbody" or "tfoot" or "tr" or "section" or "blockquote":
                var marker = pendingMarker;
                pendingMarker = null;
                Break();
                pendingMarker = marker;
                indent += marginLeft;
                if (tag == "summary") next = next with { Bold = true };
                if (dataContent == "example-sentence") next = next with { Color = next.Color == 0 ? Colors.Example : next.Color };
                Visit(content, next);
                Break();
                indent -= marginLeft;
                return;
            case "td" or "th":
                if (current is { IsEmpty: false }) Text("  ", style);
                Visit(content, tag == "th" ? next with { Bold = true } : next);
                return;
            default:
                var bg = ParseColor(css?["backgroundColor"]?.ToString() ?? css?["background"]?.ToString());
                if (bg != 0)
                {
                    var text = PlainText(content);
                    if (text.Length > 0)
                    {
                        var blk = Current();
                        blk.Add(new RichRun { Text = text, Chip = true, Background = bg, Color = next.Color != 0 ? next.Color : 0xFFFFFFFF, Scale = next.Scale, Bold = next.Bold });
                        blk.Add(" ");
                    }
                    return;
                }
                Visit(content, next);
                return;
        }
    }

    private void Ruby(JsonObject el, Style style)
    {
        string baseText = "", ruby = "";
        foreach (var child in Children(el["content"]))
        {
            if (child is JsonObject o && LookupResult.Str(o["tag"]) == "rt") ruby += PlainText(o["content"]);
            else if (child is JsonObject rp && LookupResult.Str(rp["tag"]) == "rp") continue;
            else baseText += PlainText(child);
        }
        if (baseText.Length > 0)
            Current().Add(new RichRun { Text = baseText, Ruby = ruby.Length > 0 ? ruby : null, Color = style.Color, Scale = style.Scale, Bold = style.Bold });
    }

    private void Text(string text, Style style)
    {
        if (text.Length == 0) return;
        Current().Add(new RichRun
        {
            Text = text.Replace("\r\n", "\n"), Color = style.Color, Scale = style.Scale,
            Bold = style.Bold, Underline = style.Underline, Strike = style.Strike, Link = style.Link,
        });
    }

    private RichBlock Current()
    {
        if (current is null) { current = new RichBlock { IndentEm = indent, Marker = pendingMarker }; pendingMarker = null; blocks.Add(current); }
        return current;
    }

    private void Break() => current = null;

    private void Image(JsonObject value, Style style)
    {
        if (DictionaryImage.Parse(value, dictionary) is not { } image)
        {
            var label = JsonUtil.OptStr(value["alt"]) ?? JsonUtil.OptStr(value["title"]) ?? JsonUtil.OptStr(value["description"]) ?? "[image]";
            Text(label, style with { Color = Colors.Dim });
            return;
        }
        Break();
        blocks.Add(new RichBlock { Image = image, IndentEm = indent, Marker = pendingMarker });
        pendingMarker = null;
        Break();
    }

    private static IEnumerable<JsonNode?> Children(JsonNode? content) =>
        content is JsonArray a ? a : content is null ? Array.Empty<JsonNode?>() : new[] { content };

    public static string PlainText(JsonNode? node) => node switch
    {
        JsonValue v => LookupResult.Str(v),
        JsonArray a => string.Concat(a.Select(PlainText)),
        JsonObject o when LookupResult.Str(o["tag"]) is "rt" or "rp" => "",
        JsonObject o when LookupResult.Str(o["tag"]) == "br" => "\n",
        JsonObject o => PlainText(o["content"]),
        _ => "",
    };

    private static string? ListStyle(JsonObject? css)
    {
        var v = css?["listStyleType"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        if (v.Length >= 2 && v[0] is '"' or '\'' && v[^1] == v[0]) return v[1..^1].Trim();
        return v switch { "none" => "", "disc" => "•", "circle" => "◦", "square" => "▪", _ => null };
    }

    private static Style ApplyStyle(Style style, JsonObject? css, string tag)
    {
        style = tag switch
        {
            "b" or "strong" or "th" => style with { Bold = true },
            "u" => style with { Underline = true },
            "s" or "del" => style with { Strike = true },
            "sub" or "sup" or "small" => style with { Scale = style.Scale * 0.8f },
            "a" => style with { Link = true },
            _ => style,
        };
        if (css is null) return style;
        if (css["fontSize"]?.ToString() is { Length: > 0 } fs && !string.IsNullOrWhiteSpace(fs))
            style = style with { Scale = style.Scale * FontScale(fs) };
        var weight = css["fontWeight"]?.ToString();
        if (weight is "bold" or "bolder" or "600" or "700" or "800" or "900") style = style with { Bold = true };
        else if (weight is "normal" or "400") style = style with { Bold = false };
        var deco = css["textDecorationLine"]?.ToString() ?? css["textDecoration"]?.ToString();
        if (deco?.Contains("underline") == true) style = style with { Underline = true };
        if (deco?.Contains("line-through") == true) style = style with { Strike = true };
        if (ParseColor(css["color"]?.ToString()) is var color && color != 0) style = style with { Color = color };
        return style;
    }

    private static float FontScale(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        return v switch
        {
            "xx-small" => 0.6f, "x-small" => 0.7f, "small" or "smaller" => 0.85f, "medium" => 1f,
            "large" or "larger" => 1.15f, "x-large" => 1.35f, "xx-large" => 1.6f,
            _ when v.EndsWith("em") && float.TryParse(v.TrimEnd('m', 'e', 'r'), NumberStyles.Float, CultureInfo.InvariantCulture, out var em) => Math.Clamp(em, 0.5f, 3f),
            _ when v.EndsWith('%') && float.TryParse(v[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) => Math.Clamp(pct / 100f, 0.5f, 3f),
            _ => 1f,
        };
    }

    private static float Em(JsonNode? node) =>
        CssText.Length(node?.ToString(), 16f) is { } px ? Math.Clamp(px / 16f, 0, 6) : 0;

    public static uint ParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var v = value.Trim();
        if (v.Equals("transparent", StringComparison.OrdinalIgnoreCase) || v.Equals("inherit", StringComparison.OrdinalIgnoreCase)
            || v.Equals("initial", StringComparison.OrdinalIgnoreCase) || v.Equals("currentcolor", StringComparison.OrdinalIgnoreCase))
            return 0;
        return CssColor.Parse(v, dark: true) is { W: > 0 } c ? CssColor.ToAbgr(c) : 0;
    }
}

public static class Colors
{
    public const uint Dim = 0xFF9A9A9A;
    public const uint Example = 0xFFC8D8E8;
}
