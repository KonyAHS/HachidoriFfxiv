using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HachidoriFfxiv.Offline;

namespace HachidoriFfxiv.Anki;

/// <summary>Parsed data from one profile inside a Yomitan Settings JSON backup export.</summary>
public sealed class YomitanSettingsImport
{
    public string ProfileName { get; init; } = "Default";
    public int SelectedProfileIndex { get; init; }
    public IReadOnlyList<string> ProfileNames { get; init; } = [];

    // Anki mapping
    public string AnkiConnectUrl { get; init; } = string.Empty;
    public string AnkiConnectApiKey { get; init; } = string.Empty;
    public string Deck { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string DuplicateBehavior { get; init; } = string.Empty;
    public string DuplicateScope { get; init; } = string.Empty;
    public string Tags { get; init; } = string.Empty;
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.Ordinal);
    public string? SentenceAudioField { get; init; }
    public string? GifField { get; init; }
    public string? TranslationField { get; init; }
    public IReadOnlyList<string> SkippedMarkers { get; init; } = [];

    // Dictionary priority order (index 0 = highest priority)
    public List<YomitanDictionaryHint> Dictionaries { get; init; } = [];

    // Optional scan settings (ScanModifierName is "None", "Shift", "Ctrl", or "Alt")
    public int? ScanLength { get; init; }
    public int? MaxResults { get; init; }
    public int? MaxPopupDepth { get; init; }
    public string? ScanModifierName { get; init; }

    public bool HasAnkiMapping =>
        !string.IsNullOrWhiteSpace(Deck)
        || !string.IsNullOrWhiteSpace(Model)
        || Fields.Count > 0;
}

/// <summary>
/// Pure, Dalamud-free parser for Yomitan Settings JSON exports
/// (<c>Settings → Backup → Export Settings</c>). Maps Anki deck, note type,
/// field templates, scan preferences, and dictionary priority order onto
/// <see cref="StandaloneAnkiConfig"/> and <see cref="YomitanDictionaryHint"/>.
/// </summary>
public static partial class YomitanSettingsImporter
{
    /// <summary>Settings exports are typically 10–300 KB; anything over 20 MB is almost certainly a dictionary database dump.</summary>
    public const long MaxSettingsFileBytes = 20L * 1024 * 1024;

    private static readonly Dictionary<string, string> MarkerTranslations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["selection-text"] = "popup-selection-text",
        ["clipboard-image"] = "screenshot",
        ["clipboard-text"] = "popup-selection-text",
        ["pitch-accent-position"] = "pitch-position",
        ["pitch-accent-positions-list"] = "pitch-position",
        ["glossary-first-no-dictionary-brief"] = "glossary-first-brief",
        ["glossary-no-dictionary-brief"] = "glossary-brief",
        ["furigana-plain-no-kana"] = "furigana-plain",
        ["sentence-furigana-plain-no-kana"] = "sentence-furigana-plain",
        ["cloze-body-kana"] = "cloze-body",
        ["reading-hiragana"] = "reading",
        ["frequency-harmonic-rank-list"] = "frequency-harmonic-rank",
        // Popular JP Mining Note (JPMN) / Lapis Handlebars markers
        ["jpmn-word-reading-hiragana"] = "reading",
        ["jpmn-sentence-bolded-furigana"] = "sentence-furigana-plain",
        ["jpmn-sentence-furigana"] = "sentence-furigana-plain",
        ["jpmn-sentence-bolded"] = "sentence",
        ["jpmn-example-sentence"] = "sentence",
        ["jpmn-frequencies"] = "frequencies",
        ["jpmn-frequency-sort"] = "frequency-harmonic-rank",
        ["jpmn-pitch-accent-positions"] = "pitch-position",
        ["jpmn-pitch-accent-categories"] = "pitch-accent-categories",
        ["jpmn-pitch-accent-graphs"] = "pitch-accent-graphs",
        ["jpmn-secondary-definition"] = "glossary",
        ["jpmn-extra-definitions"] = "glossary",
        ["jpmn-notes"] = "document-title",
        ["jpmn-misc-info"] = "document-title",
    };

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex MarkerPattern();

    [GeneratedRegex(@"^(?:\s*<br\s*/?>\s*)+|(?:\s*<br\s*/?>\s*)+$", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeBreaksPattern();

    public static YomitanSettingsImport ParseFile(string path, int? profileIndex = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("Yomitan settings file was not found.", path);

        var info = new FileInfo(path);
        if (info.Length > MaxSettingsFileBytes)
            throw new InvalidDataException(
                "This file is too large for a Yomitan settings export (it looks like a Dictionary Collection database dump). "
                + "Export Settings JSON from Yomitan → Settings → Backup → Export Settings, and import dictionary .zip files with Import Yomitan .zip…");

        var json = File.ReadAllText(path);
        return Parse(json, profileIndex);
    }

    public static YomitanSettingsImport Parse(string json, int? profileIndex = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("The selected file is empty.");

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Could not parse JSON: {ex.Message}", ex);
        }

        if (rootNode is not JsonObject root)
            throw new InvalidDataException("Expected a JSON object in the Yomitan settings export.");

        if (string.Equals(Str(root["formatName"]), "dexie", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "This is a Yomitan dictionary collection database export (Dexie format), not a Settings JSON file. "
                + "Use Yomitan → Settings → Backup → Export Settings for settings, and import dictionary .zip files with Import Yomitan .zip…");

        // Standard Yomitan backup wraps optionsFull under root["options"]; raw optionsFull puts profiles at root.
        var optionsRoot = root["options"] is JsonObject wrapped && wrapped["profiles"] is JsonArray
            ? wrapped
            : root;

        if (optionsRoot["profiles"] is not JsonArray profilesArray || profilesArray.Count == 0)
            throw new InvalidDataException(
                "No Yomitan profiles found in this JSON file. Export your settings from Yomitan → Settings → Backup → Export Settings.");

        var profiles = profilesArray.OfType<JsonObject>().ToList();
        if (profiles.Count == 0)
            throw new InvalidDataException("Yomitan settings file contains no valid profile entries.");

        var profileNames = profiles
            .Select((p, idx) => Str(p["name"]) is { Length: > 0 } n ? n : $"Profile {idx + 1}")
            .ToList();

        var selectedIdx = ResolveProfileIndex(optionsRoot, profiles, profileIndex);
        var profile = profiles[selectedIdx];
        var options = profile["options"] as JsonObject ?? new JsonObject();

        // Dictionaries (priority order)
        var dictionaries = ParseDictionaries(options["dictionaries"]);

        // Anki settings & field mapping
        var anki = options["anki"] as JsonObject;
        var ankiUrl = NormalizeUrl(Str(anki?["server"]));
        var ankiApiKey = Str(anki?["apiKey"]).Trim();
        var duplicateBehavior = NormalizeDuplicateBehavior(Str(anki?["duplicateBehavior"]));
        var duplicateScope = NormalizeDuplicateScope(Str(anki?["duplicateScope"]));
        var tags = anki?["tags"] is JsonArray tagsArr
            ? string.Join(" ", tagsArr.Select(Str).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
            : string.Empty;

        var (deck, model, rawFields) = ExtractTermCardFormat(anki);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var skippedMarkers = new List<string>();
        string? audioField = null;
        string? gifField = null;
        string? tlField = null;

        foreach (var (fieldName, rawValue) in rawFields)
        {
            var trimmedName = fieldName.Trim();
            if (trimmedName.Length == 0)
                continue;

            var translated = TranslateFieldTemplate(rawValue, skippedMarkers);
            var markers = AnkiFields.MarkerNames(translated);

            if (markers.Contains("sentence-audio"))
                audioField ??= trimmedName;
            if (markers.Contains("gif"))
                gifField ??= trimmedName;

            var lower = trimmedName.ToLowerInvariant();
            if (audioField is null && Regex.IsMatch(lower, @"sent(ence)?[\s_-]*audio|voice"))
                audioField = trimmedName;
            else if (gifField is null && Regex.IsMatch(lower, @"\bgif\b|anim"))
                gifField = trimmedName;
            else if (tlField is null && Regex.IsMatch(lower, @"sent(ence)?[\s_-]*(translation|meaning|eng)"))
                tlField = trimmedName;

            fields[trimmedName] = translated;
        }

        // Scan settings
        int? scanLength = null;
        int? maxResults = null;
        int? maxDepth = null;
        string? scanModifier = null;

        if (options["scanning"] is JsonObject scanning)
        {
            if (TryInt(scanning["length"], out var len) && len > 0)
                scanLength = Math.Clamp(len, 4, 32);
            if (TryInt(scanning["popupNestingMaxDepth"], out var depth) && depth > 0)
                maxDepth = Math.Clamp(depth, 1, 8);
            scanModifier = ParseScanModifierName(scanning["inputs"]);
        }
        if (options["general"] is JsonObject general && TryInt(general["maxResults"], out var mr) && mr > 0)
            maxResults = Math.Clamp(mr, 1, 32);

        return new YomitanSettingsImport
        {
            ProfileName = profileNames[selectedIdx],
            SelectedProfileIndex = selectedIdx,
            ProfileNames = profileNames,
            AnkiConnectUrl = ankiUrl,
            AnkiConnectApiKey = ankiApiKey,
            Deck = deck,
            Model = model,
            DuplicateBehavior = duplicateBehavior,
            DuplicateScope = duplicateScope,
            Tags = tags,
            Fields = fields,
            SentenceAudioField = audioField,
            GifField = gifField,
            TranslationField = tlField,
            SkippedMarkers = skippedMarkers.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Dictionaries = dictionaries,
            ScanLength = scanLength,
            MaxResults = maxResults,
            MaxPopupDepth = maxDepth,
            ScanModifierName = scanModifier,
        };
    }

    /// <summary>Copies the imported Anki mapping onto <paramref name="target"/> and returns whether a complete standalone template is ready.</summary>
    public static bool ApplyToStandalone(YomitanSettingsImport import, StandaloneAnkiConfig target)
    {
        if (!import.HasAnkiMapping)
            return false;

        // Avoid pairing imported fields with a different previously configured note type.
        if (import.Fields.Count > 0 && string.IsNullOrWhiteSpace(import.Model) && !string.IsNullOrWhiteSpace(target.Model))
            target.Model = string.Empty;

        if (!string.IsNullOrWhiteSpace(import.Deck))
            target.Deck = import.Deck;
        if (!string.IsNullOrWhiteSpace(import.Model))
            target.Model = import.Model;
        if (!string.IsNullOrWhiteSpace(import.DuplicateBehavior))
            target.DuplicateBehavior = import.DuplicateBehavior;
        if (!string.IsNullOrWhiteSpace(import.DuplicateScope))
            target.DuplicateScope = import.DuplicateScope;
        if (!string.IsNullOrWhiteSpace(import.Tags))
            target.Tags = import.Tags;
        if (import.Fields.Count > 0)
            target.Fields = new Dictionary<string, string>(import.Fields, StringComparer.Ordinal);

        var complete = !string.IsNullOrWhiteSpace(target.Deck)
            && !string.IsNullOrWhiteSpace(target.Model)
            && target.Fields.Count > 0;
        if (complete)
            target.PreferStandalone = true;
        return complete;
    }

    public static string FormatSummary(YomitanSettingsImport import, StandaloneAnkiConfig standalone, int reorderedLocalCount = 0)
    {
        var parts = new List<string>();
        if (import.HasAnkiMapping)
        {
            var mappedCount = standalone.Fields.Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
            var label = !string.IsNullOrWhiteSpace(standalone.Model) ? $"note type “{standalone.Model}”" : "Anki fields";
            parts.Add(!string.IsNullOrWhiteSpace(standalone.Deck)
                ? $"deck “{standalone.Deck}”, {label} ({mappedCount} mapped)"
                : $"{label} ({mappedCount} mapped)");
        }

        if (import.Dictionaries.Count > 0)
        {
            var enabledCount = import.Dictionaries.Count(d => d.Enabled);
            var dictPart = $"{enabledCount} enabled dict{(enabledCount == 1 ? "" : "s")} in priority order";
            if (reorderedLocalCount > 0)
                dictPart += $" ({reorderedLocalCount} installed matched)";
            parts.Add(dictPart);
        }

        var detail = parts.Count > 0 ? string.Join("; ", parts) : "no Anki fields or dictionaries found in profile";
        var summary = $"Imported Yomitan profile “{import.ProfileName}”: {detail}.";
        if (import.SkippedMarkers.Count > 0)
        {
            var preview = string.Join(", ", import.SkippedMarkers.Take(4));
            var more = import.SkippedMarkers.Count > 4 ? $" +{import.SkippedMarkers.Count - 4} more" : string.Empty;
            summary += $" Skipped custom markers: {preview}{more}.";
        }
        return summary;
    }

    internal static string TranslateFieldTemplate(string raw, List<string> skippedMarkers)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var replaced = MarkerPattern().Replace(raw, match =>
        {
            var original = match.Groups[1].Value.Trim();
            if (original.Length == 0)
                return string.Empty;

            var candidate = MarkerTranslations.TryGetValue(original, out var mapped) ? mapped : original;
            var formatted = "{" + candidate + "}";
            if (AnkiFields.TemplateErrors(formatted).Count == 0)
                return formatted;

            skippedMarkers.Add(match.Value);
            return string.Empty;
        });

        replaced = EdgeBreaksPattern().Replace(replaced, string.Empty).Trim();
        return replaced;
    }

    private static int ResolveProfileIndex(JsonObject optionsRoot, List<JsonObject> profiles, int? requestedIndex)
    {
        if (requestedIndex is { } idx && idx >= 0 && idx < profiles.Count)
            return idx;

        var current = TryInt(optionsRoot["profileCurrent"], out var cur) && cur >= 0 && cur < profiles.Count ? cur : 0;
        if (ProfileHasUsefulData(profiles[current]))
            return current;

        for (var i = 0; i < profiles.Count; i++)
        {
            if (ProfileHasUsefulData(profiles[i]))
                return i;
        }
        return current;
    }

    private static bool ProfileHasUsefulData(JsonObject profile)
    {
        var opts = profile["options"] as JsonObject;
        if (opts is null)
            return false;
        var (deck, model, fields) = ExtractTermCardFormat(opts["anki"] as JsonObject);
        if (!string.IsNullOrWhiteSpace(deck) || !string.IsNullOrWhiteSpace(model) || fields.Count > 0)
            return true;
        return ParseDictionaries(opts["dictionaries"]).Count > 0;
    }

    private static (string Deck, string Model, Dictionary<string, string> Fields) ExtractTermCardFormat(JsonObject? anki)
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        if (anki is null)
            return (string.Empty, string.Empty, empty);

        // Modern Yomitan: anki.cardFormats array
        if (anki["cardFormats"] is JsonArray formats && formats.Count > 0)
        {
            var candidates = formats.OfType<JsonObject>().ToList();
            var termFormats = candidates
                .Where(f => !string.Equals(Str(f["type"]), "kanji", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (termFormats.Count == 0)
                termFormats = candidates;

            var chosen = termFormats.FirstOrDefault(HasCardFormatContent) ?? termFormats[0];
            return ReadCardFormat(chosen);
        }

        // Legacy Yomitan / Yomichan: anki.terms object
        if (anki["terms"] is JsonObject terms)
            return ReadCardFormat(terms);

        return (string.Empty, string.Empty, empty);
    }

    private static bool HasCardFormatContent(JsonObject format)
    {
        if (!string.IsNullOrWhiteSpace(Str(format["deck"])) || !string.IsNullOrWhiteSpace(Str(format["model"])))
            return true;
        if (format["fields"] is JsonObject fields)
        {
            foreach (var (_, val) in fields)
            {
                if (!string.IsNullOrWhiteSpace(ReadFieldValue(val)))
                    return true;
            }
        }
        return false;
    }

    private static (string Deck, string Model, Dictionary<string, string> Fields) ReadCardFormat(JsonObject format)
    {
        var deck = Str(format["deck"]).Trim();
        var model = Str(format["model"]).Trim();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (format["fields"] is JsonObject fields)
        {
            foreach (var (name, node) in fields)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                result[name.Trim()] = ReadFieldValue(node);
            }
        }
        return (deck, model, result);
    }

    private static string ReadFieldValue(JsonNode? node) => node switch
    {
        JsonValue v => Str(v),
        JsonObject obj => Str(obj["value"]),
        _ => string.Empty,
    };

    private static List<YomitanDictionaryHint> ParseDictionaries(JsonNode? node)
    {
        var list = new List<YomitanDictionaryHint>();
        if (node is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var name = Str(item["name"]).Trim();
                if (name.Length == 0)
                    continue;
                var alias = Str(item["alias"]).Trim();
                var enabled = TryBool(item["enabled"], out var b) ? b : true;
                list.Add(new YomitanDictionaryHint
                {
                    Name = name,
                    Alias = alias.Length > 0 ? alias : name,
                    Enabled = enabled,
                });
            }
            return list;
        }

        // Legacy Yomitan/Yomichan: object keyed by dictionary title with numeric priority (higher = earlier).
        if (node is JsonObject map)
        {
            var indexed = new List<(YomitanDictionaryHint Hint, int Priority, int Order)>();
            var order = 0;
            foreach (var (name, val) in map)
            {
                var trimmed = name.Trim();
                if (trimmed.Length == 0 || val is not JsonObject obj)
                    continue;
                var alias = Str(obj["alias"]).Trim();
                var enabled = TryBool(obj["enabled"], out var b) ? b : true;
                var priority = TryInt(obj["priority"], out var p) ? p : 0;
                indexed.Add((
                    new YomitanDictionaryHint
                    {
                        Name = trimmed,
                        Alias = alias.Length > 0 ? alias : trimmed,
                        Enabled = enabled,
                    },
                    priority,
                    order++));
            }
            list.AddRange(indexed
                .OrderByDescending(x => x.Priority)
                .ThenBy(x => x.Order)
                .Select(x => x.Hint));
        }

        return list;
    }

    private static string? ParseScanModifierName(JsonNode? inputsNode)
    {
        if (inputsNode is not JsonArray arr)
            return null;
        var primary = arr.OfType<JsonObject>().FirstOrDefault(i => Str(i["include"]).Length > 0)
            ?? arr.OfType<JsonObject>().FirstOrDefault();
        if (primary is null)
            return null;

        var tokens = Str(primary["include"])
            .Split([',', '+', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Where(t => !t.StartsWith("mouse", StringComparison.Ordinal))
            .ToList();

        if (tokens.Count == 0)
            return "None";
        if (tokens.Contains("shift"))
            return "Shift";
        if (tokens.Contains("ctrl") || tokens.Contains("control"))
            return "Ctrl";
        if (tokens.Contains("alt"))
            return "Alt";
        return null;
    }

    private static string NormalizeUrl(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Any(c => c < 0x20 || c == 0x7f))
            return string.Empty;
        var candidate = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed.Contains("://", StringComparison.Ordinal)
                ? string.Empty
                : "http://" + trimmed;
        if (candidate.Length == 0 || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return string.Empty;
        return uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? candidate : string.Empty;
    }

    private static string NormalizeDuplicateBehavior(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "prevent" => "prevent",
        "overwrite" => "overwrite",
        "new" => "new",
        _ => string.Empty,
    };

    private static string NormalizeDuplicateScope(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "collection" => "collection",
        "deck" => "deck",
        "deck-root" => "deck-root",
        _ => string.Empty,
    };

    private static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    private static bool TryBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue v && v.TryGetValue<bool>(out value))
            return true;
        value = false;
        return false;
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        if (node is JsonValue v && v.TryGetValue<int>(out value))
            return true;
        value = 0;
        return false;
    }
}
