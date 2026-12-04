using System.Security.Cryptography;
using HachidoriFfxiv.Offline;

namespace HachidoriFfxiv.Anki;

/// <summary>Note fields from a mining request and Hachidori's saved settings, with no Anki involved.</summary>
public static class AnkiNoteRenderer
{
    public sealed record PlannedImage(string Dictionary, string Path, string Filename);

    private static readonly HashSet<string> ImageExtensions = ["png", "jpg", "jpeg", "gif", "webp", "svg", "avif", "bmp", "ico", "tiff"];
    private const string CompactGlossStyles = """
        .yomitan-glossary ul[data-sc-content="glossary"] > li:not(:first-child)::before {
          white-space: pre-wrap;
          content: ' | ';
          display: inline;
          color: #777777;
        }
        .yomitan-glossary ul[data-sc-content="glossary"] > li {
          display: inline;
        }
        .yomitan-glossary ul[data-sc-content="glossary"] {
          display: inline;
          list-style: none;
          padding-left: 0;
        }
        """;

    public static Dictionary<string, string> RenderFields(JsonObject snapshot, JsonObject request, IReadOnlyDictionary<string, FieldTemplate> templates,
        string audio, LocalEngine? local, List<PlannedImage> images, bool splitSentence = true)
    {
        var options = snapshot["options"] as JsonObject ?? new JsonObject();
        var compactGlossaries = JsonUtil.Str(options["glossaryLayoutMode"]) == "compact-popup-anki";
        var paths = ((snapshot["dictionaryState"]?["dictionaries"] as JsonArray) ?? []).OfType<JsonObject>()
            .Where(d => d["enabled"] is not JsonValue e || e.GetValueKind() != JsonValueKind.False)
            .GroupBy(d => JsonUtil.Str(d["title"])).ToDictionary(g => g.Key, g => JsonUtil.Str(g.First()["path"]));

        string? FilenameFor(string dictionary, string path)
        {
            if (local is null) return null;
            var genPath = paths.TryGetValue(dictionary, out var found) && found.Length > 0 ? found : $"local:{dictionary}";
            if (images.FirstOrDefault(i => i.Dictionary == dictionary && i.Path == path) is { } existing) return existing.Filename;
            var suffix = path.Split('.').Last().ToLowerInvariant();
            var filename = MediaFilename(Encoding.UTF8.GetBytes($"[{JsString(genPath)},{JsString(path)}]"), ImageExtensions.Contains(suffix) ? suffix : "bin");
            images.Add(new PlannedImage(dictionary, path, filename));
            return filename;
        }

        AnkiGlossary? rich = null, plain = null;
        string Definition(DefinitionOptions def)
        {
            if (def.Plain) return (plain ??= new AnkiGlossary(request, null, [], compactGlossaries)).Render(def);
            var html = (rich ??= new AnkiGlossary(request, local is not null ? FilenameFor : null, local?.Styles() ?? [], compactGlossaries)).Render(def);
            if (!compactGlossaries || !html.EndsWith("</div>", StringComparison.Ordinal)) return html;
            var details = html.LastIndexOf("<small class=\"yomitan-glossary-details\">", StringComparison.Ordinal);
            var at = details >= 0 ? details : html.Length - 6;
            return html[..at] + $"<style>{CompactGlossStyles}</style>" + html[at..];
        }

        return AnkiFields.Build(request, templates, Definition, audio, splitSentence && local is not null ? SentenceSegments(options, request, templates, local) : null);
    }

    private static IReadOnlyList<IReadOnlyList<JsonObject>>? SentenceSegments(JsonObject options, JsonObject request,
        IReadOnlyDictionary<string, FieldTemplate> templates, LocalEngine local)
    {
        if (!templates.Values.Any(t => AnkiFields.MarkerNames(t.Value).Any(m => m is "sentence-furigana" or "sentence-furigana-plain"))) return null;
        var sentence = JsonUtil.Str(request["sentence"]);
        var offset = (int)Math.Clamp(JsonUtil.Number(request["matchOffset"], 0), 0, sentence.Length);
        var end = Math.Min(sentence.Length, offset + JsonUtil.Str(request["matched"]).Length);
        var reply = local.Segment(new JsonObject
        {
            ["chunks"] = new JsonArray(new JsonObject { ["id"] = 0, ["text"] = sentence[..offset] }, new JsonObject { ["id"] = 1, ["text"] = sentence[end..] }),
            ["scanLength"] = JsonUtil.Number(options["scanLength"], 16),
            ["options"] = new JsonObject
            {
                ["frequencyDictionary"] = options["frequencyDictionary"]?.DeepClone(),
                ["frequencyOrder"] = options["frequencyOrder"]?.DeepClone(),
                ["personalDictionary"] = options["personalDictionaryEnabled"]?.DeepClone(),
            },
        });
        return (reply["segments"] as JsonArray ?? []).Select(s => (IReadOnlyList<JsonObject>)(s?["spans"] as JsonArray ?? []).OfType<JsonObject>().ToList()).ToList();
    }

    public static string MediaFilename(byte[] bytes, string extension) => $"hachidori_{Convert.ToHexStringLower(SHA256.HashData(bytes))}.{extension}";

    public static string JsString(string value)
    {
        var sb = new StringBuilder("\"");
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    var lone = char.IsSurrogate(c)
                        && !(char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(value[i - 1]));
                    if (c < 0x20 || lone) sb.Append($"\\u{(int)c:x4}"); else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
