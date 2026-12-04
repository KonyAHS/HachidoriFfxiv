namespace HachidoriFfxiv.Hachidori;

public sealed record ScreenshotMedia(string Token, string Filename, string Base64);
public sealed record InstalledFfxivDictionary(string Title, string Revision, bool Enabled);
public sealed record AnkiStatus(bool Available, string? ConfigKey, string? Error);
public readonly record struct FuriganaSegment(string Text, string Reading);
public readonly record struct TagInfo(string Name, string Category, string Notes);
public readonly record struct PitchInfo(int Position, string Pattern, int[] Nasal, int[] Devoice);

public sealed class LookupReply
{
    public required string Query { get; init; }
    public required IReadOnlyList<LookupResult> Results { get; init; }
    public long Generation { get; init; }
    public bool IsKanji { get; init; }
}

public sealed class LookupResult
{
    public required JsonObject Raw { get; init; }
    public string Matched { get; init; } = string.Empty;
    public string Deinflected { get; init; } = string.Empty;
    public IReadOnlyList<string> Trace { get; init; } = [];
    public required TermInfo Term { get; init; }

    public static LookupResult Parse(JsonObject raw) => new()
    {
        Raw = raw, Matched = Str(raw["matched"]), Deinflected = Str(raw["deinflected"]),
        Trace = raw["trace"] is JsonArray t ? t.OfType<JsonObject>().Select(s => Str(s["name"])).Where(n => n.Length > 0).ToList() : [],
        Term = TermInfo.Parse(raw["term"] as JsonObject ?? new JsonObject()),
    };

    internal static string Str(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToString(),
    };
}

public sealed class TermInfo
{
    public string Expression { get; init; } = string.Empty;
    public string Reading { get; init; } = string.Empty;
    public string Rules { get; init; } = string.Empty;
    public IReadOnlyList<FuriganaSegment>? Furigana { get; init; }
    public IReadOnlyList<GlossaryInfo> Glossaries { get; init; } = [];
    public IReadOnlyList<FrequencyGroup> Frequencies { get; init; } = [];
    public IReadOnlyList<PitchGroup> Pitches { get; init; } = [];

    public static TermInfo Parse(JsonObject term) => new()
    {
        Expression = LookupResult.Str(term["expression"]), Reading = LookupResult.Str(term["reading"]), Rules = LookupResult.Str(term["rules"]),
        Furigana = term["furigana"] is JsonArray f ? f.OfType<JsonObject>().Select(s => new FuriganaSegment(LookupResult.Str(s["text"]), LookupResult.Str(s["reading"]))).ToList() : null,
        Glossaries = term["glossaries"] is JsonArray g ? g.OfType<JsonObject>().Select(GlossaryInfo.Parse).ToList() : [],
        Frequencies = term["frequencies"] is JsonArray fr ? fr.OfType<JsonObject>().Select(FrequencyGroup.Parse).ToList() : [],
        Pitches = term["pitches"] is JsonArray p ? p.OfType<JsonObject>().Select(PitchGroup.Parse).ToList() : [],
    };
}

public sealed class GlossaryInfo
{
    public string Dictionary { get; init; } = string.Empty;
    public string DefinitionTags { get; init; } = string.Empty;
    public string TermTags { get; init; } = string.Empty;
    public IReadOnlyList<TagInfo> Tags { get; init; } = [];
    public JsonNode? Content { get; init; }

    public static GlossaryInfo Parse(JsonObject glossary)
    {
        JsonNode? content;
        if (glossary["glossary"] is JsonValue v && v.TryGetValue<string>(out var text))
            try { content = JsonNode.Parse(text); } catch (JsonException) { content = JsonValue.Create(text); }
        else content = glossary["glossary"]?.DeepClone();
        return new()
        {
            Dictionary = LookupResult.Str(glossary["dictionary"]), DefinitionTags = LookupResult.Str(glossary["definitionTags"]), TermTags = LookupResult.Str(glossary["termTags"]),
            Tags = glossary["tags"] is JsonArray tags ? tags.OfType<JsonObject>().Select(t => new TagInfo(LookupResult.Str(t["name"]), LookupResult.Str(t["category"]), LookupResult.Str(t["notes"]))).ToList() : [],
            Content = content,
        };
    }
}

public sealed class FrequencyGroup
{
    public string Dictionary { get; init; } = string.Empty;
    public IReadOnlyList<(double Value, string Display)> Values { get; init; } = [];

    public static FrequencyGroup Parse(JsonObject group) => new()
    {
        Dictionary = LookupResult.Str(group["dictionary"]),
        Values = group["frequencies"] is JsonArray vals ? vals.OfType<JsonObject>().Select(f =>
        {
            var n = JsonUtil.Double(f["value"]);
            var d = LookupResult.Str(f["displayValue"]).Trim();
            return (n, d.Length > 0 ? d : n.ToString("0.##"));
        }).ToList() : [],
    };
}

public sealed class PitchGroup
{
    public string Dictionary { get; init; } = string.Empty;
    public IReadOnlyList<PitchInfo> Pitches { get; init; } = [];

    public static PitchGroup Parse(JsonObject group) => new()
    {
        Dictionary = LookupResult.Str(group["dictionary"]),
        Pitches = group["pitches"] is JsonArray p ? p.OfType<JsonObject>().Select(x =>
            new PitchInfo(JsonUtil.Int(x["position"], -1), LookupResult.Str(x["pattern"]), Ints(x["nasal"]), Ints(x["devoice"]))).ToList() : [],
    };

    private static int[] Ints(JsonNode? node) => node is JsonArray a ? a.Select(n => JsonUtil.Int(n, -1)).Where(i => i >= 0).ToArray() : [];
}

public sealed class AnkiDecision
{
    public string State { get; init; } = string.Empty;
    public bool CanAdd { get; init; }
    public string? Error { get; init; }
    public long[] NoteIds { get; init; } = [];
    public JsonNode? ClientSpeech { get; init; }
    public bool Screenshot { get; init; }
    public string[] Warnings { get; init; } = [];

    public static AnkiDecision FromJson(JsonNode? reply)
    {
        var ids = (reply?["noteIds"] as JsonArray ?? []).Select(n => JsonUtil.Long(n)).Where(l => l != 0).ToList();
        if (reply?["noteId"] is JsonValue s && s.TryGetValue<long>(out var nid)) ids.Add(nid);
        DiagnosticLog.Write("anki", $"state={reply?["state"]}, canAdd={reply?["canAdd"]}, error={reply?["error"]}");
        return new()
        {
            State = reply?["state"]?.ToString() ?? string.Empty, CanAdd = JsonUtil.Bool(reply?["canAdd"]),
            Error = reply?["error"]?.ToString(), NoteIds = ids.ToArray(),
            ClientSpeech = reply?["clientSpeech"]?.DeepClone(), Screenshot = JsonUtil.Bool(reply?["screenshot"]),
        };
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["state"] = State, ["canAdd"] = CanAdd, ["screenshot"] = Screenshot, ["noteIds"] = new JsonArray(NoteIds.Select(id => (JsonNode?)id).ToArray()) };
        if (NoteIds.Length > 0) obj["noteId"] = NoteIds[0];
        if (!string.IsNullOrEmpty(Error)) obj["error"] = Error;
        if (ClientSpeech is not null) obj["clientSpeech"] = ClientSpeech.DeepClone();
        if (Warnings.Length > 0) obj["warnings"] = new JsonArray(Warnings.Select(w => (JsonNode?)w).ToArray());
        return obj;
    }
}

public readonly record struct WordSpan(int Start, int Length)
{
    public int End => Start + Length;

    /// <summary>Parses <c>hd_segment</c> spans, exposing post-particle inner spans from alternative splits for hover lookup.</summary>
    public static IReadOnlyList<WordSpan> Parse(JsonNode? reply, string text)
    {
        var spans = reply?["segments"]?[0]?["spans"] as JsonArray ?? throw new HachidoriException("The host did not return word segments.");
        List<WordSpan> result = [], inner = [];
        var prevEnd = 0;
        foreach (var span in spans.OfType<JsonObject>())
        {
            if (!TryRange(span, text, out var start, out var len) || start < prevEnd) continue;
            result.Add(new(start, len));
            prevEnd = start + len;
            if (span["alternative"] is not JsonArray { Count: > 1 } alt) continue;
            var sawFunc = false;
            foreach (var word in alt.OfType<JsonObject>())
            {
                if (word["functionWord"] is JsonValue fw && fw.GetValueKind() == JsonValueKind.True) { sawFunc = true; continue; }
                if (sawFunc && TryRange(word, text, out var ws, out var wl) && ws > start && ws + wl <= start + len) inner.Add(new(ws, wl));
            }
        }
        result.AddRange(inner);
        return result;
    }

    private static bool TryRange(JsonObject span, string text, out int start, out int length)
    {
        start = length = 0;
        if (span["start"] is not JsonValue s || !s.TryGetValue(out start) || span["length"] is not JsonValue l || !l.TryGetValue(out length)
            || start < 0 || length < 1 || start > text.Length || length > text.Length - start) return false;
        var end = start + length;
        return !((start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) || (end < text.Length && char.IsLowSurrogate(text[end])));
    }

    public static WordSpan? At(IReadOnlyList<WordSpan> spans, int index)
    {
        WordSpan? best = null;
        for (var i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            if (index >= s.Start && index < s.End && (best is null || s.Start > best.Value.Start)) best = s;
        }
        return best;
    }
}

/// <summary>Links, detection, and safe external URL launch for the custom FFXIV JP–EN dictionary.</summary>
public static class FfxivDictionary
{
    public const string Title = "FFXIV Hachidori JP–EN", ArchiveFileName = "FFXIV-Hachidori-JP-EN.zip";
    public const string DownloadUrl = "https://github.com/KonyAHS/HachidoriFfxiv/releases/latest/download/FFXIV-Hachidori-JP-EN.zip";
    public const string GuideUrl = "https://github.com/KonyAHS/HachidoriFfxiv/tree/main/dictionaries/ffxiv";

    public static bool IsCustomDictionaryTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && title.Trim() is var t
        && (t.Equals(Title, StringComparison.OrdinalIgnoreCase) || t.Equals("FFXIV Hachidori JP-EN", StringComparison.OrdinalIgnoreCase));

    public static InstalledFfxivDictionary? FindInstalled(IEnumerable<JsonObject> dictionaries)
    {
        foreach (var d in dictionaries)
            if (LookupResult.Str(d["title"]) is var t && IsCustomDictionaryTitle(t))
                return new(t, LookupResult.Str(d["revision"]), d["enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var en) || en);
        return null;
    }

    public static InstalledFfxivDictionary? FindInstalledOffline(IEnumerable<(string Title, string Revision)> dictionaries) =>
        dictionaries.FirstOrDefault(d => IsCustomDictionaryTitle(d.Title)) is { Title: not null } found ? new(found.Title, found.Revision, true) : null;

    public static bool IsAllowedExternalUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    public static bool TryOpenUrl(string url, out string? error)
    {
        if (!IsAllowedExternalUrl(url)) { error = "Refused to open an unsupported URL scheme."; return false; }
        if (PlatformInfo.Current.IsGamescope) { error = "Steam Deck Gaming Mode cannot open a desktop browser"; return false; }
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); error = null; return true; }
        catch (Exception ex) { error = ex.Message; return false; }
    }
}
