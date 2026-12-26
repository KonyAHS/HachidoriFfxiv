using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Offline;

public sealed record LocalDictionary(string Id, string Title, string Path, bool Enabled,
    long TermCount, long FrequencyCount, long PitchCount, long KanjiCount)
{
    public IReadOnlyList<NativeEngine.Kind> Kinds
    {
        get
        {
            var kinds = new List<NativeEngine.Kind>(4);
            if (TermCount > 0) kinds.Add(NativeEngine.Kind.Term);
            if (FrequencyCount > 0) kinds.Add(NativeEngine.Kind.Frequency);
            if (PitchCount > 0) kinds.Add(NativeEngine.Kind.Pitch);
            if (KanjiCount > 0) kinds.Add(NativeEngine.Kind.Kanji);
            return kinds.Count == 0 ? [NativeEngine.Kind.Term] : kinds;
        }
    }
}

/// <summary>Hachidori's engine service over <see cref="NativeEngine"/> with full JS post-processing parity.</summary>
public sealed class LocalEngine(NativeEngine native, Func<KanjiFurigana>? furigana = null) : IDisposable
{
    public const string PersonalDictionaryTitle = "Hachidori Custom Dictionary";
    private const string KanjiWordFrequencyDictionary = "Bee's Ultimate Kanji Dictionary";
    private const int MaxLookupTextBytes = 4 * 1024;
    private static readonly string[] FrequencyOrders = ["auto", "ascending", "descending", "disabled"];
    private static readonly CompareInfo EnUsCompare = CultureInfo.GetCultureInfo("en-US").CompareInfo;

    private Dictionary<string, Dictionary<string, JsonObject>>? tagBanks;

    public NativeVersion Version => native.Version;
    public long Generation { get; private set; } = DictionaryGeneration.FirstLocal;
    public int DictionaryCount { get; private set; }
    public IReadOnlyList<LocalDictionary> Loaded { get; private set; } = [];
    public IReadOnlyList<(LocalDictionary Dictionary, string Error)> Failures { get; private set; } = [];

    public void Load(IEnumerable<LocalDictionary> dictionaries)
    {
        lock (native.Gate)
        {
            var candidates = dictionaries.Where(d => d.Enabled).ToList();
            var failures = new List<(LocalDictionary, string)>();
            while (true)
            {
                native.Reset();
                var count = 0;
                (LocalDictionary, string)? failure = null;
                foreach (var dict in candidates)
                {
                    foreach (var kind in dict.Kinds)
                    {
                        if (native.AddDictionary(dict.Path, kind) is { } err) { failure = (dict, $"could not load as {kind}: {err}"); break; }
                        count++;
                    }
                    if (failure is not null) break;
                }
                if (failure is { } failed) { failures.Add(failed); candidates.Remove(failed.Item1); continue; }
                DictionaryCount = count;
                Loaded = candidates;
                Failures = failures;
                Generation++;
                tagBanks = null;
                return;
            }
        }
    }

    public void Unload() => Load([]);

    /// <summary>Pre-populates tag banks and bundled furigana tables so the first lookup has no cold-start stall.</summary>
    public void Warmup()
    {
        _ = TagBanks();
        _ = furigana?.Invoke();
    }

    public JsonObject Lookup(JsonObject message)
    {
        var text = BoundedText(message["text"], "lookup text", MaxLookupTextBytes);
        var maxResults = ClampInt(message["maxResults"], 1, 256, 32);
        var scanLength = ClampInt(message["scanLength"], 1, 64, 16);
        var options = message["options"] as JsonObject;
        string json;
        long generation;
        lock (native.Gate) { json = native.Lookup(text, maxResults, scanLength, LookupOptionsJson(options, null)); generation = Generation; }
        var reply = JsonNode.Parse(json) as JsonObject;
        if (reply?["results"] is not JsonArray results || reply["dictionaryCount"] is not JsonValue)
            throw new OfflineEngineException("hdw_lookup returned a malformed lookup response");
        WithoutKanjiWordFrequencies(results);
        WithoutPersonalDictionary(results, options);
        if (JsonUtil.TryDouble(message["firstResults"], out var first) && first >= 1 && first == Math.Truncate(first) && results.Count > first)
        {
            // The reader draws these at once and asks for the rest of the same lookup next.
            while (results.Count > first) results.RemoveAt(results.Count - 1);
            reply["partial"] = true;
        }
        WithDefinitionTags(results);
        WithFurigana(results);
        reply["generation"] = generation;
        return reply;
    }

    private static string LookupOptionsJson(JsonObject? options, string? excludedDictionary)
    {
        var order = JsonUtil.Str(options?["frequencyOrder"]);
        var json = new JsonObject
        {
            ["frequencyDictionary"] = BoundedText(options?["frequencyDictionary"], "frequency dictionary", MaxLookupTextBytes),
            ["frequencyOrder"] = FrequencyOrders.Contains(order) ? order : "auto",
            ["primaryReading"] = BoundedText(options?["primaryReading"], "primary reading", MaxLookupTextBytes),
            ["metadataOnlyTerms"] = JsonUtil.Bool(options?["metadataOnlyTerms"]),
        };
        if (excludedDictionary is not null) json["excludedDictionary"] = excludedDictionary;
        return json.ToJsonString();
    }

    private static void WithoutKanjiWordFrequencies(JsonArray results)
    {
        for (var r = 0; r < results.Count; r++)
            if (results[r]?["term"]?["frequencies"] is JsonArray freqs)
                for (var i = 0; i < freqs.Count; i++)
                    if (JsonUtil.Str(freqs[i]?["dictionary"]) == KanjiWordFrequencyDictionary) { freqs.RemoveAt(i); break; }
    }

    private static void WithoutPersonalDictionary(JsonArray results, JsonObject? options)
    {
        if (JsonUtil.Bool(options?["personalDictionary"], true)) return;
        for (var i = results.Count - 1; i >= 0; i--)
        {
            if (results[i]?["term"]?["glossaries"] is not JsonArray glossaries) continue;
            var kept = 0;
            for (var g = glossaries.Count - 1; g >= 0; g--)
                if (JsonUtil.Str(glossaries[g]?["dictionary"]) == PersonalDictionaryTitle) glossaries.RemoveAt(g);
                else kept++;
            if (kept == 0) results.RemoveAt(i);
        }
    }

    private void WithDefinitionTags(JsonArray results)
    {
        var banks = TagBanks();
        foreach (var glossary in results.SelectMany(r => r?["term"]?["glossaries"] as JsonArray ?? []).OfType<JsonObject>())
        {
            banks.TryGetValue(JsonUtil.Str(glossary["dictionary"]), out var bank);
            glossary["tags"] = ExpandDefinitionTags(JsonUtil.Str(glossary["definitionTags"]), bank);
        }
    }

    public static JsonArray ExpandDefinitionTags(string definitionTags, IReadOnlyDictionary<string, JsonObject>? bank)
    {
        if (string.IsNullOrEmpty(definitionTags)) return new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tags = new List<(string Name, string Category, double Order, double Score, string Notes)>(4);
        foreach (var name in ParseTagList(definitionTags))
        {
            if (!seen.Add(name)) continue;
            var colon = name.IndexOf(':');
            JsonObject? entry = null;
            bank?.TryGetValue(colon < 0 ? name : name[..colon], out entry);
            var cat = JsonUtil.Str(entry?["category"]);
            tags.Add((name, cat.Length > 0 ? cat : "default", JsonUtil.Double(entry?["order"]), JsonUtil.Double(entry?["score"]), JsonUtil.Str(entry?["notes"])));
        }
        if (tags.Count > 1)
            tags.Sort(static (l, r) => l.Order != r.Order ? l.Order.CompareTo(r.Order) : EnUsCompare.Compare(l.Name, r.Name, CompareOptions.None));
        return new JsonArray(tags.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name, ["category"] = t.Category, ["order"] = t.Order, ["score"] = t.Score, ["notes"] = t.Notes,
        }).ToArray());
    }

    public static IEnumerable<string> ParseTagList(string value) => value.Split(' ').Where(s => s.Length > 0);

    private Dictionary<string, Dictionary<string, JsonObject>> TagBanks()
    {
        lock (native.Gate)
        {
            if (tagBanks is not null) return tagBanks;
            var banks = new Dictionary<string, Dictionary<string, JsonObject>>(StringComparer.Ordinal);
            foreach (var dict in (JsonNode.Parse(native.Tags()) as JsonArray ?? []).OfType<JsonObject>())
            {
                var bank = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                foreach (var tag in (dict["tags"] as JsonArray ?? []).OfType<JsonObject>())
                    bank.TryAdd(JsonUtil.Str(tag["name"]), tag);
                banks[JsonUtil.Str(dict["dictionary"])] = bank;
            }
            return tagBanks = banks;
        }
    }

    private void WithFurigana(JsonArray results)
    {
        if (furigana?.Invoke() is not { } tables) return;
        foreach (var term in results.Select(r => r?["term"]).OfType<JsonObject>())
            if (tables.For(JsonUtil.Str(term["expression"]), JsonUtil.Str(term["reading"])) is { } split)
                term["furigana"] = new JsonArray(split.Select(s => (JsonNode)new JsonObject { ["text"] = s.Text, ["reading"] = s.Reading }).ToArray());
    }

    public JsonObject Segment(JsonObject message)
    {
        var scanLength = ClampInt(message["scanLength"], 1, 64, 16);
        var options = message["options"] as JsonObject;
        var optionsJson = LookupOptionsJson(options, JsonUtil.Bool(options?["personalDictionary"], true) ? null : PersonalDictionaryTitle);
        var segments = new JsonArray();
        foreach (var chunk in (message["chunks"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var text = ToWellFormed(BoundedText(chunk["text"], "segment text", MaxLookupTextBytes));
            JsonNode spans = new JsonArray();
            if (text.Length > 0)
            {
                var parsed = JsonNode.Parse(native.Segment(text, scanLength, optionsJson));
                spans = parsed?["spans"] as JsonArray ?? throw new OfflineEngineException("hdw_segment returned a malformed response");
                parsed!.AsObject().Remove("spans");
            }
            segments.Add(new JsonObject { ["id"] = chunk["id"]?.DeepClone(), ["spans"] = spans });
        }
        return new JsonObject { ["segments"] = segments };
    }

    public JsonObject Kanji(JsonObject message)
    {
        var character = BoundedText(message["character"], "kanji text", MaxLookupTextBytes);
        if (character.Length == 0) return new JsonObject { ["kanji"] = null };
        var kanji = JsonNode.Parse(native.Kanji(character)) as JsonObject;
        if (kanji?["character"] is not JsonValue c || !c.TryGetValue<string>(out var found) || kanji["entries"] is not JsonArray)
            throw new OfflineEngineException("hdw_kanji returned a malformed lookup response");
        return new JsonObject { ["kanji"] = found.Length == 0 ? null : kanji };
    }

    public IReadOnlyList<(string Dictionary, string Styles)> Styles() =>
        (JsonNode.Parse(native.Styles()) as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => (JsonUtil.Str(s["dictionary"]), JsonUtil.Str(s["styles"]))).ToList();

    public byte[]? Media(string dictionary, string path)
    {
        if (dictionary.Length == 0 || path.Length == 0) return null;
        foreach (var candidate in MediaPathCandidates(path))
            if (native.Media(dictionary, candidate) is { Length: > 0 } bytes) return bytes;
        return null;
    }

    public static IReadOnlyList<string> MediaPathCandidates(string path)
    {
        var candidates = new List<string> { path };
        var decoded = path;
        if (path.Contains('%'))
            try { decoded = Uri.UnescapeDataString(path); candidates.Add(decoded); } catch (UriFormatException) { }
        foreach (var src in new[] { path, decoded }.Distinct())
        {
            candidates.Add(src.Normalize(NormalizationForm.FormC));
            candidates.Add(src.Normalize(NormalizationForm.FormD));
        }
        return candidates.Distinct().ToList();
    }

    private static int ClampInt(JsonNode? node, int min, int max, int fallback) =>
        JsonUtil.TryDouble(node, out var n) ? (int)Math.Clamp(Math.Truncate(n), min, max) : fallback;

    private static string BoundedText(JsonNode? value, string label, int maxBytes)
    {
        var text = JsonUtil.Str(value);
        if (text.Contains('\0')) throw new OfflineEngineException($"{label} contains NUL");
        if (text.Length * 3 > maxBytes && Encoding.UTF8.GetByteCount(text) > maxBytes)
            throw new OfflineEngineException($"{label} exceeds the {maxBytes}-byte limit");
        return text;
    }

    private static string ToWellFormed(string text)
    {
        char[]? copy = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
            if (!char.IsSurrogate(text[i])) continue;
            copy ??= text.ToCharArray();
            copy[i] = '\uFFFD';
        }
        return copy is null ? text : new string(copy);
    }

    public void Dispose() => native.Dispose();
}
