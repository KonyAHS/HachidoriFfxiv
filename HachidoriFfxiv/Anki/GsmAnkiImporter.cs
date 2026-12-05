namespace HachidoriFfxiv.Anki;

public sealed class GsmAnkiMapping
{
    public bool HasAiSection { get; init; }
    public bool HasAnkiSection { get; init; }
    public string AnkiConnectUrl { get; init; } = "";
    public string Model { get; init; } = "";
    public string Deck { get; init; } = "";
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.Ordinal);
    public string? SentenceAudioField { get; init; }
    public string? GifField { get; init; }
    public bool SeparateGifField { get; init; }
    public string? TranslationField { get; init; }
    public int MappedFields => Fields.Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
}

/// <summary>Dalamud-free parser for GameSentenceMiner's config.json Anki section.</summary>
public static class GsmAnkiImporter
{
    public static GsmAnkiMapping ParseFile(string path) =>
        string.IsNullOrWhiteSpace(path) || !File.Exists(path)
            ? throw new FileNotFoundException("GSM's config.json was not found.", path ?? "config.json")
            : Parse(File.ReadAllText(path));

    public static GsmAnkiMapping Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("GSM's config.json is not a valid JSON object.");
        var profileName = root["current_profile"]?.ToString() ?? "Default";
        var profile = (root["configs"]?[profileName] ?? root["configs"]?["Default"]) as JsonObject
            ?? throw new InvalidDataException("GSM's config.json has no active profile.");
        var ai = profile["ai"] as JsonObject;
        var anki = profile["anki"] as JsonObject;
        if (ai is null && anki is null) throw new InvalidDataException("GSM's config has neither AI nor Anki settings.");
        if (anki is null) return new GsmAnkiMapping { HasAiSection = true, HasAnkiSection = false };

        var temp = new StandaloneAnkiConfig();
        string? audioField = null, gifField = null, tlField = null;
        var available = (anki["available_fields"] as JsonArray ?? []).Select(JsonUtil.Str).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (available.Count > 0)
        {
            var auto = StandaloneAnkiTemplates.AutoMapFields(temp, available);
            if (!string.IsNullOrWhiteSpace(auto.SentenceAudioField)) audioField = auto.SentenceAudioField;
            if (!string.IsNullOrWhiteSpace(auto.GifField)) gifField = auto.GifField;
            if (!string.IsNullOrWhiteSpace(auto.TranslationField)) tlField = auto.TranslationField;
        }

        void SetMapped(string field, string? marker)
        {
            if (field.Length == 0) return;
            var existing = temp.Fields.Keys.FirstOrDefault(k => k.Equals(field, StringComparison.OrdinalIgnoreCase));
            if (existing is not null && (marker is null || existing != field)) temp.Fields.Remove(existing);
            if (marker is not null) temp.Fields[field] = marker;
        }

        string pictureField = ReadField(anki, "picture", "picture_field"),
               explicitAudio = ReadField(anki, "sentence_audio", "sentence_audio_field"),
               videoField = ReadField(anki, "video", "animated_field"),
               explicitTl = FirstNonEmpty(JsonUtil.Str(ai?["anki_field"]), ReadField(anki, "sentence_translation", "sentence_translation_field"));

        SetMapped(ReadField(anki, "word", "word_field"), "{expression}");
        SetMapped(ReadField(anki, "sentence", "sentence_field"), "{sentence}");
        SetMapped(ReadField(anki, "sentence_furigana", "sentence_furigana_field"), "{sentence-furigana-plain}");
        SetMapped(pictureField, "{screenshot}");
        SetMapped(ReadField(anki, "game_name", "game_name_field"), "{document-title}");

        if (explicitAudio.Length > 0) { audioField = explicitAudio; SetMapped(explicitAudio, null); }
        var separateGif = false;
        if (videoField.Length > 0) { gifField = videoField; separateGif = pictureField.Length > 0 && !videoField.Equals(pictureField, StringComparison.OrdinalIgnoreCase); SetMapped(videoField, null); }
        else if (pictureField.Length > 0) gifField = pictureField;
        if (explicitTl.Length > 0) { tlField = explicitTl; SetMapped(explicitTl, null); }

        return new GsmAnkiMapping
        {
            HasAiSection = ai is not null, HasAnkiSection = true,
            AnkiConnectUrl = AnkiInternal.NormalizeAnkiUrl(JsonUtil.Str(anki["url"])),
            Model = JsonUtil.Str(anki["note_type"]).Trim(),
            Deck = FirstNonEmpty(JsonUtil.Str(anki["deck"]), JsonUtil.Str(anki["deck_name"])),
            Fields = temp.Fields, SentenceAudioField = audioField, GifField = gifField, SeparateGifField = separateGif, TranslationField = tlField,
        };
    }

    public static (string Summary, bool MissingDeck) ApplyToStandalone(GsmAnkiMapping mapping, StandaloneAnkiConfig target, string? fallbackDeck = null)
    {
        if (mapping.Fields.Count > 0 && string.IsNullOrWhiteSpace(mapping.Model) && !string.IsNullOrWhiteSpace(target.Model)) target.Model = "";
        if (!string.IsNullOrWhiteSpace(mapping.Model)) target.Model = mapping.Model;
        if (!string.IsNullOrWhiteSpace(mapping.Deck)) target.Deck = mapping.Deck;
        else if (string.IsNullOrWhiteSpace(target.Deck) && !string.IsNullOrWhiteSpace(fallbackDeck)) target.Deck = fallbackDeck.Trim();
        if (mapping.Fields.Count > 0) target.Fields = new Dictionary<string, string>(mapping.Fields, StringComparer.Ordinal);

        var mappedCount = target.Fields.Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
        var missingDeck = string.IsNullOrWhiteSpace(target.Deck);
        var details = new List<string>(2);
        if (mappedCount > 0 && !string.IsNullOrWhiteSpace(target.Model))
        {
            details.Add($"Card Mapping: note type “{target.Model}” ({mappedCount} fields)");
            if (missingDeck) details.Add("pick your Deck in Mining → Anki Card Mapping");
        }
        else if (mappedCount > 0) details.Add($"Card Mapping: {mappedCount} fields");
        return (string.Join(", ", details), missingDeck);
    }

    private static string ReadField(JsonObject anki, string modernKey, string legacyKey)
    {
        if (anki[modernKey] is JsonObject obj && JsonUtil.Bool(obj["enabled"], true) && JsonUtil.Str(obj["name"]).Trim() is { Length: > 0 } n) return n;
        if (anki[modernKey] is JsonValue sv && JsonUtil.Str(sv).Trim() is { Length: > 0 } s) return s;
        return JsonUtil.Str(anki[legacyKey]).Trim();
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
}
