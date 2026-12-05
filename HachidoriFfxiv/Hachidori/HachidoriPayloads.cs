namespace HachidoriFfxiv.Hachidori;

public static class HachidoriPayloads
{
    public static JsonObject Submit(JsonObject request, ScreenshotMedia? screenshot = null)
    {
        if (request["clientSpeech"] is JsonObject)
            throw new HachidoriException("This audio source requires browser speech recording. Select a downloadable pronunciation source in Hachidori before mining from FFXIV.");
        var copy = request.DeepClone().AsObject();
        var media = new JsonObject();
        if (screenshot is not null)
        {
            copy["screenshot"] = new JsonObject { ["token"] = screenshot.Token, ["filename"] = screenshot.Filename };
            media["screenshot"] = new JsonObject { ["token"] = screenshot.Token, ["filename"] = screenshot.Filename, ["data"] = screenshot.Base64 };
            if (copy["captureUnavailable"] is JsonArray unavailable)
                copy["captureUnavailable"] = new JsonArray(unavailable.Where(n => n?.ToString() != "screenshot").Select(n => n?.DeepClone()).ToArray());
        }
        else
        {
            copy.Remove("screenshot");
            var unavailable = copy["captureUnavailable"] as JsonArray ?? new JsonArray();
            if (!unavailable.Any(n => n?.ToString() == "screenshot")) unavailable.Add("screenshot");
            copy["captureUnavailable"] = unavailable.DeepClone();
        }
        return new JsonObject { ["request"] = copy, ["clientMedia"] = media };
    }

    public static JsonObject Lookup(string text, int maxResults, int scanLength, JsonObject options) =>
        new() { ["text"] = text, ["maxResults"] = maxResults, ["scanLength"] = scanLength, ["options"] = options.DeepClone() };

    public static JsonObject LookupOptions(bool personal, JsonObject hostOptions)
    {
        var options = new JsonObject { ["personalDictionary"] = personal };
        if (hostOptions["frequencyDictionary"] is JsonValue fd) options["frequencyDictionary"] = fd.DeepClone();
        if (hostOptions["frequencyOrder"] is JsonValue fo) options["frequencyOrder"] = fo.DeepClone();
        return options;
    }

    public static JsonObject Kanji(string character) => new() { ["character"] = character };

    public static LookupReply LookupReply(JsonNode? reply, string text) => new()
    {
        Query = text,
        Results = (reply?["results"] as JsonArray)?.OfType<JsonObject>().Select(r => LookupResult.Parse((JsonObject)r.DeepClone())).ToList() ?? [],
        Generation = JsonUtil.Long(reply?["generation"]),
    };

    public static LookupReply KanjiReply(JsonNode? reply, string character) => new()
    {
        Query = character,
        Results = (reply?["kanji"]?["entries"] as JsonArray)?.OfType<JsonObject>().Select(e => LookupResult.Parse(KanjiEntryResult(character, e))).ToList() ?? [],
        IsKanji = true,
    };

    public static JsonObject KanjiEntryResult(string character, JsonObject entry)
    {
        static IEnumerable<string> Tokens(JsonNode? node) => node switch
        {
            JsonArray a => a.Select(LookupResult.Str).Where(s => s.Length > 0),
            JsonValue v => LookupResult.Str(v).Split(' ', StringSplitOptions.RemoveEmptyEntries),
            _ => [],
        };
        static JsonObject El(string tag, JsonNode? content, JsonObject? data = null)
        {
            var o = new JsonObject { ["tag"] = tag };
            if (data is not null) o["data"] = data;
            o["content"] = content;
            return o;
        }

        var content = new JsonArray();
        var tags = Tokens(entry["tags"]).ToList();
        if (tags.Count > 0) content.Add(El("div", string.Join(" ", tags), new JsonObject { ["content"] = "tags" }));
        foreach (var (label, key) in new[] { ("On", "onyomi"), ("Kun", "kunyomi") })
            if (Tokens(entry[key]).ToList() is { Count: > 0 } vals)
                content.Add(El("div", new JsonArray(El("strong", label), $" {string.Join(" · ", vals)}")));
        if (entry["definitions"] is JsonArray defs && defs.Count > 0)
            content.Add(El("ol", new JsonArray(defs.Select(d => (JsonNode)El("li", d?.DeepClone())).ToArray())));
        if (entry["stats"] is JsonArray stats && stats.Count > 0)
            content.Add(El("table", new JsonArray(stats.OfType<JsonObject>().Select(s =>
                (JsonNode)El("tr", new JsonArray(El("th", LookupResult.Str(s["name"])), El("td", LookupResult.Str(s["value"]))))).ToArray())));

        var glossary = new JsonArray(new JsonObject { ["type"] = "structured-content", ["content"] = content });
        return new JsonObject
        {
            ["matched"] = character, ["deinflected"] = character, ["trace"] = new JsonArray(), ["preprocessorSteps"] = 0,
            ["term"] = new JsonObject
            {
                ["expression"] = character, ["reading"] = "", ["rules"] = "", ["score"] = 0,
                ["frequencies"] = entry["frequencies"]?.DeepClone() ?? new JsonArray(), ["pitches"] = new JsonArray(),
                ["glossaries"] = new JsonArray(new JsonObject
                {
                    ["dictionary"] = LookupResult.Str(entry["dictionary"]), ["glossary"] = glossary.ToJsonString(),
                    ["definitionTags"] = "", ["termTags"] = "",
                }),
            },
        };
    }

    public static JsonObject Segment(string text, int scanLength, bool personal) => new()
    {
        ["chunks"] = new JsonArray(new JsonObject { ["id"] = 0, ["text"] = text }),
        ["scanLength"] = scanLength,
        ["options"] = new JsonObject { ["personalDictionary"] = personal },
    };

    public static byte[]? Media(JsonNode? response)
    {
        var url = response?["dataUrl"]?.ToString();
        if (string.IsNullOrEmpty(url)) return null;
        var comma = url.IndexOf(',');
        if (!url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || comma < 0
            || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || url.Length > 24 * 1024 * 1024)
            throw new HachidoriException("The host returned an unsupported dictionary image payload.");
        return Convert.FromBase64String(url[(comma + 1)..]);
    }

    public static byte[]? Audio(JsonNode? json, string expression, string reading)
    {
        if (json?["error"] is { } error) throw new HachidoriException(error.ToString());
        var media = (json?["audioMedia"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var best = media.FirstOrDefault(m => LookupResult.Str(m["term"]) == expression && LookupResult.Str(m["reading"]) == reading)
            ?? media.FirstOrDefault(m => LookupResult.Str(m["term"]) == expression);
        var data = best?["content"]?.ToString();
        return string.IsNullOrEmpty(data) ? null : Convert.FromBase64String(data);
    }
}
