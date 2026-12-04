namespace HachidoriFfxiv.Anki;

public sealed class YomitanSettingsImport
{
    public string ProfileName { get; init; } = "Default";
    public int SelectedProfileIndex { get; init; }
    public IReadOnlyList<string> ProfileNames { get; init; } = [];
    public string AnkiConnectUrl { get; init; } = "";
    public string AnkiConnectApiKey { get; init; } = "";
    public string Deck { get; init; } = "";
    public string Model { get; init; } = "";
    public string DuplicateBehavior { get; init; } = "";
    public string DuplicateScope { get; init; } = "";
    public string Tags { get; init; } = "";
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.Ordinal);
    public string? SentenceAudioField { get; init; }
    public string? GifField { get; init; }
    public string? TranslationField { get; init; }
    public IReadOnlyList<string> SkippedMarkers { get; init; } = [];
    public List<YomitanDictionaryHint> Dictionaries { get; init; } = [];
    public int? ScanLength { get; init; }
    public int? MaxResults { get; init; }
    public int? MaxPopupDepth { get; init; }
    public string? ScanModifierName { get; init; }
    public bool HasAnkiMapping => !string.IsNullOrWhiteSpace(Deck) || !string.IsNullOrWhiteSpace(Model) || Fields.Count > 0;
}

/// <summary>Dalamud-free parser for Yomitan Settings JSON backups.</summary>
public static partial class YomitanSettingsImporter
{
    public const long MaxSettingsFileBytes = 20L * 1024 * 1024;

    private static readonly Dictionary<string, string> MarkerTranslations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["selection-text"] = "popup-selection-text", ["clipboard-image"] = "screenshot", ["clipboard-text"] = "popup-selection-text",
        ["pitch-accent-position"] = "pitch-position", ["pitch-accent-positions-list"] = "pitch-position",
        ["glossary-first-no-dictionary-brief"] = "glossary-first-brief", ["glossary-no-dictionary-brief"] = "glossary-brief",
        ["furigana-plain-no-kana"] = "furigana-plain", ["sentence-furigana-plain-no-kana"] = "sentence-furigana-plain",
        ["cloze-body-kana"] = "cloze-body", ["reading-hiragana"] = "reading", ["frequency-harmonic-rank-list"] = "frequency-harmonic-rank",
        ["jpmn-word-reading-hiragana"] = "reading", ["jpmn-sentence-bolded-furigana"] = "sentence-furigana-plain",
        ["jpmn-sentence-furigana"] = "sentence-furigana-plain", ["jpmn-sentence-bolded"] = "sentence", ["jpmn-example-sentence"] = "sentence",
        ["jpmn-frequencies"] = "frequencies", ["jpmn-frequency-sort"] = "frequency-harmonic-rank", ["jpmn-pitch-accent-positions"] = "pitch-position",
        ["jpmn-pitch-accent-categories"] = "pitch-accent-categories", ["jpmn-pitch-accent-graphs"] = "pitch-accent-graphs",
        ["jpmn-secondary-definition"] = "glossary", ["jpmn-extra-definitions"] = "glossary", ["jpmn-notes"] = "document-title", ["jpmn-misc-info"] = "document-title",
    };

    [GeneratedRegex(@"\{([^{}]+)\}")] private static partial Regex MarkerPattern();
    [GeneratedRegex(@"^(?:\s*<br\s*/?>\s*)+|(?:\s*<br\s*/?>\s*)+$", RegexOptions.IgnoreCase)] private static partial Regex EdgeBreaksPattern();

    public static YomitanSettingsImport ParseFile(string path, int? profileIndex = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("Yomitan settings file was not found.", path);
        if (new FileInfo(path).Length > MaxSettingsFileBytes)
            throw new InvalidDataException("This file is too large for a Yomitan settings export (it looks like a Dictionary Collection database dump). Export Settings JSON from Yomitan → Settings → Backup → Export Settings, and import dictionary .zip files with Import Yomitan .zip…");
        return Parse(File.ReadAllText(path), profileIndex);
    }

    public static YomitanSettingsImport Parse(string json, int? profileIndex = null)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("The selected file is empty.");
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(json); } catch (Exception ex) { throw new InvalidDataException($"Could not parse JSON: {ex.Message}", ex); }
        if (rootNode is not JsonObject root) throw new InvalidDataException("Expected a JSON object in the Yomitan settings export.");
        if (JsonUtil.Str(root["formatName"]).Equals("dexie", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This is a Yomitan dictionary collection database export (Dexie format), not a Settings JSON file. Use Yomitan → Settings → Backup → Export Settings for settings, and import dictionary .zip files with Import Yomitan .zip…");

        var optionsRoot = root["options"] is JsonObject wrapped && wrapped["profiles"] is JsonArray ? wrapped : root;
        var profiles = (optionsRoot["profiles"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (profiles.Count == 0) throw new InvalidDataException("No Yomitan profiles found in this JSON file. Export your settings from Yomitan → Settings → Backup → Export Settings.");

        var profileNames = profiles.Select((p, i) => JsonUtil.Str(p["name"]) is { Length: > 0 } n ? n : $"Profile {i + 1}").ToList();
        var selectedIdx = ResolveProfileIndex(optionsRoot, profiles, profileIndex);
        var options = profiles[selectedIdx]["options"] as JsonObject ?? new JsonObject();
        var anki = options["anki"] as JsonObject;
        var (deck, model, rawFields) = ExtractTermCardFormat(anki);

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = new List<string>();
        string? audioField = null, gifField = null, tlField = null;
        foreach (var (name, rawValue) in rawFields)
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0) continue;
            var translated = TranslateFieldTemplate(rawValue, skipped);
            var markers = AnkiFields.MarkerNames(translated);
            if (markers.Contains("sentence-audio")) audioField ??= trimmed;
            if (markers.Contains("gif")) gifField ??= trimmed;
            var lower = trimmed.ToLowerInvariant();
            if (audioField is null && AnkiInternal.SentenceAudioFieldRegex().IsMatch(lower)) audioField = trimmed;
            else if (gifField is null && AnkiInternal.GifFieldRegex().IsMatch(lower)) gifField = trimmed;
            else if (tlField is null && AnkiInternal.TranslationFieldRegex().IsMatch(lower)) tlField = trimmed;
            fields[trimmed] = translated;
        }

        var scanning = options["scanning"] as JsonObject;
        int? OptClamp(JsonNode? n, int lo, int hi) => n is JsonValue v && v.TryGetValue<int>(out var x) && x > 0 ? Math.Clamp(x, lo, hi) : null;

        return new YomitanSettingsImport
        {
            ProfileName = profileNames[selectedIdx], SelectedProfileIndex = selectedIdx, ProfileNames = profileNames,
            AnkiConnectUrl = AnkiInternal.NormalizeAnkiUrl(JsonUtil.Str(anki?["server"])),
            AnkiConnectApiKey = JsonUtil.Str(anki?["apiKey"]).Trim(),
            Deck = deck, Model = model,
            DuplicateBehavior = JsonUtil.Str(anki?["duplicateBehavior"]).Trim().ToLowerInvariant() is ("prevent" or "overwrite" or "new") and var b ? b : "",
            DuplicateScope = JsonUtil.Str(anki?["duplicateScope"]).Trim().ToLowerInvariant() is ("collection" or "deck" or "deck-root") and var s ? s : "",
            Tags = anki?["tags"] is JsonArray ta ? string.Join(" ", ta.Select(JsonUtil.Str).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase)) : "",
            Fields = fields, SentenceAudioField = audioField, GifField = gifField, TranslationField = tlField,
            SkippedMarkers = skipped.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Dictionaries = ParseDictionaries(options["dictionaries"]),
            ScanLength = OptClamp(scanning?["length"], 4, 32),
            MaxResults = OptClamp((options["general"] as JsonObject)?["maxResults"], 1, 32),
            MaxPopupDepth = OptClamp(scanning?["popupNestingMaxDepth"], 1, 8),
            ScanModifierName = ParseScanModifierName(scanning?["inputs"]),
        };
    }

    public static bool ApplyToStandalone(YomitanSettingsImport import, StandaloneAnkiConfig target)
    {
        if (!import.HasAnkiMapping) return false;
        if (import.Fields.Count > 0 && string.IsNullOrWhiteSpace(import.Model) && !string.IsNullOrWhiteSpace(target.Model)) target.Model = "";
        if (!string.IsNullOrWhiteSpace(import.Deck)) target.Deck = import.Deck;
        if (!string.IsNullOrWhiteSpace(import.Model)) target.Model = import.Model;
        if (!string.IsNullOrWhiteSpace(import.DuplicateBehavior)) target.DuplicateBehavior = import.DuplicateBehavior;
        if (!string.IsNullOrWhiteSpace(import.DuplicateScope)) target.DuplicateScope = import.DuplicateScope;
        if (!string.IsNullOrWhiteSpace(import.Tags)) target.Tags = import.Tags;
        if (import.Fields.Count > 0) target.Fields = new Dictionary<string, string>(import.Fields, StringComparer.Ordinal);
        var complete = !string.IsNullOrWhiteSpace(target.Deck) && !string.IsNullOrWhiteSpace(target.Model) && target.Fields.Count > 0;
        if (complete) target.PreferStandalone = true;
        return complete;
    }

    public static string FormatSummary(YomitanSettingsImport import, StandaloneAnkiConfig standalone, int reorderedLocalCount = 0)
    {
        var parts = new List<string>();
        if (import.HasAnkiMapping)
        {
            var mapped = standalone.Fields.Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
            var label = !string.IsNullOrWhiteSpace(standalone.Model) ? $"note type “{standalone.Model}”" : "Anki fields";
            parts.Add(!string.IsNullOrWhiteSpace(standalone.Deck) ? $"deck “{standalone.Deck}”, {label} ({mapped} mapped)" : $"{label} ({mapped} mapped)");
        }
        if (import.Dictionaries.Count > 0)
        {
            var enabled = import.Dictionaries.Count(d => d.Enabled);
            parts.Add($"{enabled} enabled dict{(enabled == 1 ? "" : "s")} in priority order{(reorderedLocalCount > 0 ? $" ({reorderedLocalCount} installed matched)" : "")}");
        }
        var summary = $"Imported Yomitan profile “{import.ProfileName}”: {(parts.Count > 0 ? string.Join("; ", parts) : "no Anki fields or dictionaries found in profile")}.";
        if (import.SkippedMarkers.Count > 0)
            summary += $" Skipped custom markers: {string.Join(", ", import.SkippedMarkers.Take(4))}{(import.SkippedMarkers.Count > 4 ? $" +{import.SkippedMarkers.Count - 4} more" : "")}.";
        return summary;
    }

    internal static string TranslateFieldTemplate(string raw, List<string> skipped)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var replaced = MarkerPattern().Replace(raw, m =>
        {
            var orig = m.Groups[1].Value.Trim();
            if (orig.Length == 0) return "";
            var fmt = "{" + MarkerTranslations.GetValueOrDefault(orig, orig) + "}";
            if (AnkiFields.TemplateErrors(fmt).Count == 0) return fmt;
            skipped.Add(m.Value);
            return "";
        });
        return EdgeBreaksPattern().Replace(replaced, "").Trim();
    }

    private static int ResolveProfileIndex(JsonObject optionsRoot, List<JsonObject> profiles, int? requested)
    {
        if (requested is { } idx && idx >= 0 && idx < profiles.Count) return idx;
        var cur = optionsRoot["profileCurrent"] is JsonValue v && v.TryGetValue<int>(out var c) && c >= 0 && c < profiles.Count ? c : 0;
        if (ProfileHasUsefulData(profiles[cur])) return cur;
        var found = profiles.FindIndex(ProfileHasUsefulData);
        return found >= 0 ? found : cur;
    }

    private static bool ProfileHasUsefulData(JsonObject profile)
    {
        if (profile["options"] is not JsonObject opts) return false;
        var (deck, model, fields) = ExtractTermCardFormat(opts["anki"] as JsonObject);
        return !string.IsNullOrWhiteSpace(deck) || !string.IsNullOrWhiteSpace(model) || fields.Count > 0 || ParseDictionaries(opts["dictionaries"]).Count > 0;
    }

    private static (string Deck, string Model, Dictionary<string, string> Fields) ExtractTermCardFormat(JsonObject? anki)
    {
        if (anki is null) return ("", "", new(StringComparer.Ordinal));
        JsonObject? chosen = null;
        if (anki["cardFormats"] is JsonArray { Count: > 0 } formats)
        {
            var all = formats.OfType<JsonObject>().ToList();
            var terms = all.Where(f => !JsonUtil.Str(f["type"]).Equals("kanji", StringComparison.OrdinalIgnoreCase)).ToList();
            if (terms.Count == 0) terms = all;
            chosen = terms.FirstOrDefault(f => !string.IsNullOrWhiteSpace(JsonUtil.Str(f["deck"])) || !string.IsNullOrWhiteSpace(JsonUtil.Str(f["model"]))
                || (f["fields"] as JsonObject)?.Any(kv => !string.IsNullOrWhiteSpace(ReadFieldValue(kv.Value))) == true) ?? terms[0];
        }
        else chosen = anki["terms"] as JsonObject;
        if (chosen is null) return ("", "", new(StringComparer.Ordinal));
        var map = (chosen["fields"] as JsonObject ?? new JsonObject())
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key)).ToDictionary(kv => kv.Key.Trim(), kv => ReadFieldValue(kv.Value), StringComparer.Ordinal);
        return (JsonUtil.Str(chosen["deck"]).Trim(), JsonUtil.Str(chosen["model"]).Trim(), map);
    }

    private static string ReadFieldValue(JsonNode? node) => node is JsonObject obj ? JsonUtil.Str(obj["value"]) : JsonUtil.Str(node);

    private static List<YomitanDictionaryHint> ParseDictionaries(JsonNode? node)
    {
        static YomitanDictionaryHint Make(string name, JsonObject obj)
        {
            var alias = JsonUtil.Str(obj["alias"]).Trim();
            return new YomitanDictionaryHint { Name = name, Alias = alias.Length > 0 ? alias : name, Enabled = JsonUtil.Bool(obj["enabled"], true) };
        }
        if (node is JsonArray arr)
            return arr.OfType<JsonObject>().Select(o => (Name: JsonUtil.Str(o["name"]).Trim(), Obj: o))
                .Where(x => x.Name.Length > 0).Select(x => Make(x.Name, x.Obj)).ToList();
        if (node is JsonObject map)
            return map.Select((kv, idx) => (Name: kv.Key.Trim(), Obj: kv.Value as JsonObject, Idx: idx))
                .Where(x => x.Name.Length > 0 && x.Obj is not null)
                .OrderByDescending(x => JsonUtil.Int(x.Obj!["priority"])).ThenBy(x => x.Idx)
                .Select(x => Make(x.Name, x.Obj!)).ToList();
        return [];
    }

    private static string? ParseScanModifierName(JsonNode? inputsNode)
    {
        if (inputsNode is not JsonArray arr) return null;
        var primary = arr.OfType<JsonObject>().FirstOrDefault(i => JsonUtil.Str(i["include"]).Length > 0) ?? arr.OfType<JsonObject>().FirstOrDefault();
        if (primary is null) return null;
        var tokens = JsonUtil.Str(primary["include"]).Split([',', '+', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant()).Where(t => !t.StartsWith("mouse", StringComparison.Ordinal)).ToList();
        return tokens.Count == 0 ? "None" : tokens.Contains("shift") ? "Shift" : tokens.Contains("ctrl") || tokens.Contains("control") ? "Ctrl" : tokens.Contains("alt") ? "Alt" : null;
    }
}
