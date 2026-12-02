using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace HachidoriFfxiv.Anki;

/// <summary>Parsed Anki Card Mapping &amp; media field targets from GameSentenceMiner's <c>config.json</c>.</summary>
public sealed class GsmAnkiMapping
{
    public bool HasAiSection { get; init; }
    public bool HasAnkiSection { get; init; }
    public string AnkiConnectUrl { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string Deck { get; init; } = string.Empty;
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.Ordinal);
    public string? SentenceAudioField { get; init; }
    public string? GifField { get; init; }
    public bool SeparateGifField { get; init; }
    public string? TranslationField { get; init; }
    public int MappedFields => Fields.Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
}

/// <summary>
/// Pure, Dalamud-free parser for GameSentenceMiner's <c>config.json</c> Anki section.
/// Maps GSM's note type, <c>available_fields</c>, and explicit field bindings onto
/// <see cref="StandaloneAnkiConfig"/> and media/translation field targets.
/// Supports both modern nested field objects (<c>anki.word.name</c>) and legacy flat keys
/// (<c>anki.sentence_audio_field</c>).
/// </summary>
public static class GsmAnkiImporter
{
    public static GsmAnkiMapping ParseFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("GSM's config.json was not found.", path ?? "config.json");
        return Parse(File.ReadAllText(path));
    }

    public static GsmAnkiMapping Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject
            ?? throw new InvalidDataException("GSM's config.json is not a valid JSON object.");
        var profileName = root["current_profile"]?.ToString() ?? "Default";
        var profileNode = (root["configs"]?[profileName] ?? root["configs"]?["Default"]) as JsonObject
            ?? throw new InvalidDataException("GSM's config.json has no active profile.");

        var ai = profileNode["ai"] as JsonObject;
        var anki = profileNode["anki"] as JsonObject;
        if (ai is null && anki is null)
            throw new InvalidDataException("GSM's config has neither AI nor Anki settings.");

        if (anki is null)
            return new GsmAnkiMapping { HasAiSection = true, HasAnkiSection = false };

        var url = NormalizeHttpUrl(Str(anki["url"]));

        var model = Str(anki["note_type"]).Trim();
        var deck = FirstNonEmpty(Str(anki["deck"]), Str(anki["deck_name"]));

        var temp = new StandaloneAnkiConfig();
        string? audioField = null;
        string? gifField = null;
        string? tlField = null;

        // Seed from GSM's cached available_fields first so fields GSM doesn't configure explicitly
        // (reading, furigana, word audio, main definition, glossary, pitch, frequency) get mapped too.
        var availableFields = (anki["available_fields"] as JsonArray ?? [])
            .Select(Str)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (availableFields.Count > 0)
        {
            var auto = StandaloneAnkiTemplates.AutoMapFields(temp, availableFields);
            if (!string.IsNullOrWhiteSpace(auto.SentenceAudioField))
                audioField = auto.SentenceAudioField;
            if (!string.IsNullOrWhiteSpace(auto.GifField))
                gifField = auto.GifField;
            if (!string.IsNullOrWhiteSpace(auto.TranslationField))
                tlField = auto.TranslationField;
        }

        // Overlay GSM's explicit field bindings.
        var wordField = ReadGsmField(anki, "word", "word_field");
        var sentenceField = ReadGsmField(anki, "sentence", "sentence_field");
        var sentenceFuriganaField = ReadGsmField(anki, "sentence_furigana", "sentence_furigana_field");
        var pictureField = ReadGsmField(anki, "picture", "picture_field");
        var explicitAudio = ReadGsmField(anki, "sentence_audio", "sentence_audio_field");
        var videoField = ReadGsmField(anki, "video", "animated_field");
        var gameNameField = ReadGsmField(anki, "game_name", "game_name_field");
        var explicitTl = FirstNonEmpty(Str(ai?["anki_field"]), ReadGsmField(anki, "sentence_translation", "sentence_translation_field"));

        void SetMapped(string field, string marker)
        {
            if (field.Length == 0)
                return;
            var existingKey = temp.Fields.Keys.FirstOrDefault(k => string.Equals(k, field, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null && existingKey != field)
                temp.Fields.Remove(existingKey);
            temp.Fields[field] = marker;
        }

        void RemoveMapped(string field)
        {
            if (field.Length == 0)
                return;
            var existingKey = temp.Fields.Keys.FirstOrDefault(k => string.Equals(k, field, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null)
                temp.Fields.Remove(existingKey);
        }

        SetMapped(wordField, "{expression}");
        SetMapped(sentenceField, "{sentence}");
        SetMapped(sentenceFuriganaField, "{sentence-furigana-plain}");
        SetMapped(pictureField, "{screenshot}");
        SetMapped(gameNameField, "{document-title}");

        if (explicitAudio.Length > 0)
        {
            audioField = explicitAudio;
            RemoveMapped(explicitAudio);
        }

        var separateGif = false;
        if (videoField.Length > 0)
        {
            gifField = videoField;
            separateGif = pictureField.Length > 0 && !string.Equals(videoField, pictureField, StringComparison.OrdinalIgnoreCase);
            RemoveMapped(videoField);
        }
        else if (pictureField.Length > 0)
        {
            gifField = pictureField;
        }

        if (explicitTl.Length > 0)
        {
            tlField = explicitTl;
            RemoveMapped(explicitTl);
        }

        return new GsmAnkiMapping
        {
            HasAiSection = ai is not null,
            HasAnkiSection = true,
            AnkiConnectUrl = url,
            Model = model,
            Deck = deck,
            Fields = temp.Fields,
            SentenceAudioField = audioField,
            GifField = gifField,
            SeparateGifField = separateGif,
            TranslationField = tlField,
        };
    }

    /// <summary>Applies parsed GSM Anki fields onto <paramref name="target"/> and returns a concise summary.</summary>
    public static (string Summary, bool MissingDeck) ApplyToStandalone(
        GsmAnkiMapping mapping,
        StandaloneAnkiConfig target,
        string? fallbackDeck = null)
    {
        if (mapping.Fields.Count > 0 && string.IsNullOrWhiteSpace(mapping.Model) && !string.IsNullOrWhiteSpace(target.Model))
            target.Model = string.Empty;
        if (!string.IsNullOrWhiteSpace(mapping.Model))
            target.Model = mapping.Model;
        if (!string.IsNullOrWhiteSpace(mapping.Deck))
            target.Deck = mapping.Deck;
        else if (string.IsNullOrWhiteSpace(target.Deck) && !string.IsNullOrWhiteSpace(fallbackDeck))
            target.Deck = fallbackDeck.Trim();

        if (mapping.Fields.Count > 0)
            target.Fields = new Dictionary<string, string>(mapping.Fields, StringComparer.Ordinal);

        var mappedCount = target.Fields.Count(kv => !string.IsNullOrWhiteSpace(kv.Value));
        var missingDeck = string.IsNullOrWhiteSpace(target.Deck);

        var details = new List<string>();
        if (mappedCount > 0 && !string.IsNullOrWhiteSpace(target.Model))
        {
            details.Add($"Card Mapping: note type “{target.Model}” ({mappedCount} fields)");
            if (missingDeck)
                details.Add("pick your Deck in Mining → Anki Card Mapping");
        }
        else if (mappedCount > 0)
        {
            details.Add($"Card Mapping: {mappedCount} fields");
        }

        return (string.Join(", ", details), missingDeck);
    }

    private static string ReadGsmField(JsonObject anki, string modernKey, string legacyKey)
    {
        if (anki[modernKey] is JsonObject obj)
        {
            var enabled = obj["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var b) || b;
            if (enabled)
            {
                var name = Str(obj["name"]).Trim();
                if (name.Length > 0)
                    return name;
            }
        }
        else if (anki[modernKey] is JsonValue sv)
        {
            var name = Str(sv).Trim();
            if (name.Length > 0)
                return name;
        }

        return Str(anki[legacyKey]).Trim();
    }

    private static string NormalizeHttpUrl(string raw)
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

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;

    private static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
}
