namespace HachidoriFfxiv.Anki;

/// <summary>Built-in field mapping presets (Lapis, JPMN, Senren, Kaishi), auto-mapping, and dry-run card preview.</summary>
public static partial class StandaloneAnkiTemplates
{
    public sealed record PresetDefinition(
        string Id, string Name, string Description, IReadOnlyDictionary<string, string> CoreFields,
        string SentenceAudioField, string GifField, string TranslationField);

    public readonly record struct MappingResult(int MappedCount, string? SentenceAudioField, string? GifField, string? TranslationField);

    private static Dictionary<string, string> Map(params (string Field, string Marker)[] pairs) =>
        pairs.ToDictionary(p => p.Field, p => p.Marker, StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlyList<PresetDefinition> Presets =
    [
        new("lapis", "Lapis", "Popular modern JP mining note type (Expression, Sentence, MainDefinition, Picture, SentenceAudio)", Map(
            ("Expression", "{expression}"), ("ExpressionFurigana", "{furigana-plain}"), ("ExpressionReading", "{reading}"),
            ("ExpressionAudio", "{audio}"), ("SelectionText", "{popup-selection-text}"), ("MainDefinition", "{glossary-first}"),
            ("Sentence", "{sentence}"), ("SentenceFurigana", "{sentence-furigana-plain}"), ("Picture", "{screenshot}"),
            ("Glossary", "{glossary}"), ("PitchPosition", "{pitch-position}"), ("PitchCategories", "{pitch-accent-categories}"),
            ("Frequency", "{frequencies}"), ("FreqSort", "{frequency-harmonic-rank}"), ("MiscInfo", "{document-title}")),
            "SentenceAudio", "Picture", "SentenceTranslation"),
        new("jpmn", "JP Mining Note (JPMN)", "Classic JPMN layout (Word, WordReading, PrimaryDefinition, Sentence, Picture, SentenceAudio)", Map(
            ("Word", "{expression}"), ("WordReading", "{reading}"), ("WordReadingHiragana", "{reading}"), ("WordFurigana", "{furigana-plain}"),
            ("WordAudio", "{audio}"), ("Sentence", "{sentence}"), ("SentenceFurigana", "{sentence-furigana-plain}"),
            ("PrimaryDefinition", "{jpmn-primary-definition}"), ("ExtraDefinitions", "{glossary}"), ("Picture", "{screenshot}"),
            ("PAOverride", "{pitch-position}"), ("PADict", "{pitch-accent-graphs}"), ("FrequencySort", "{frequency-harmonic-rank}"),
            ("Frequencies", "{frequencies}"), ("AdditionalNotes", "{document-title}")),
            "SentenceAudio", "Picture", "SentenceTranslation"),
        new("senren", "Senren", "Senren note type (word, wordReading, sentence, definition, picture, sentenceAudio)", Map(
            ("word", "{expression}"), ("wordReading", "{reading}"), ("wordFurigana", "{furigana-plain}"), ("wordAudio", "{audio}"),
            ("sentence", "{sentence}"), ("sentenceFurigana", "{sentence-furigana-plain}"), ("definition", "{glossary-first}"),
            ("glossary", "{glossary}"), ("picture", "{screenshot}"), ("pitchPosition", "{pitch-position}"), ("pitch", "{pitch-accent-graphs}"),
            ("freqSort", "{frequency-harmonic-rank}"), ("frequencies", "{frequencies}"), ("miscInfo", "{document-title}")),
            "sentenceAudio", "picture", "sentenceTranslation"),
        new("kaishi", "Kaishi 1.5k", "Kaishi deck note type (Word, Word Reading, Word Meaning, Sentence, Word Audio, Sentence Audio, Picture)", Map(
            ("Word", "{expression}"), ("Word Reading", "{reading}"), ("Word Furigana", "{furigana-plain}"), ("Word Meaning", "{glossary-first}"),
            ("Word Audio", "{audio}"), ("Sentence", "{sentence}"), ("Sentence Furigana", "{sentence-furigana-plain}"),
            ("Picture", "{screenshot}"), ("Pitch Accent", "{pitch-position}"), ("Notes", "{document-title}")),
            "Sentence Audio", "Picture", "Sentence Meaning"),
    ];

    private static readonly (Regex Pattern, string? Marker)[] AutoMapRules =
    [
        (new(@"^is[\s_-]?(audio|sentence|word|click|vocab|targeted|card)", RegexOptions.Compiled), null),
        (new(@"^(expression|word|vocab(ulary)?|front|kanji|target[\s_-]*word)$", RegexOptions.Compiled), "{expression}"),
        (new(@"sentence[\s_-]*furigana", RegexOptions.Compiled), "{sentence-furigana-plain}"),
        (new(@"furigana", RegexOptions.Compiled), "{furigana-plain}"),
        (new(@"reading|kana", RegexOptions.Compiled), "{reading}"),
        (AnkiInternal.SentenceAudioFieldRegex(), "@audio"),
        (new(@"^audio$|^(expression|word|vocab|term)[\s_-]*audio$|pronunciation", RegexOptions.Compiled), "{audio}"),
        (AnkiInternal.TranslationFieldRegex(), "@tl"),
        (new(@"^(sentence|example|context)$", RegexOptions.Compiled), "{sentence}"),
        (AnkiInternal.GifFieldRegex(), "@gif"),
        (new(@"def(inition)?[\s_-]*(pic(ture)?|img|image)", RegexOptions.Compiled), null),
        (new(@"picture|image|screenshot|^pic$|^img$", RegexOptions.Compiled), "{screenshot}"),
        (new(@"primary[\s_-]*def|main[\s_-]*def|meaning|back", RegexOptions.Compiled), "{glossary-first}"),
        (new(@"glossary|def(inition)?", RegexOptions.Compiled), "{glossary}"),
        (new(@"pitch[\s_-]*(graph|svg|diagram)", RegexOptions.Compiled), "{pitch-accent-graphs}"),
        (new(@"pitch[\s_-]*cat", RegexOptions.Compiled), "{pitch-accent-categories}"),
        (new(@"pitch", RegexOptions.Compiled), "{pitch-position}"),
        (new(@"freq[\s_-]*sort|harmonic", RegexOptions.Compiled), "{frequency-harmonic-rank}"),
        (new(@"freq", RegexOptions.Compiled), "{frequencies}"),
        (new(@"misc|notes|source|title", RegexOptions.Compiled), "{document-title}"),
    ];

    public static MappingResult ApplyPreset(StandaloneAnkiConfig target, PresetDefinition preset, IReadOnlyList<string>? modelFields = null)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? audioField, gifField, tlField;
        if (modelFields is { Count: > 0 })
        {
            foreach (var f in modelFields) if (preset.CoreFields.TryGetValue(f, out var m)) map[f] = m;
            string Match(string wanted) => modelFields.FirstOrDefault(f => f.Equals(wanted, StringComparison.OrdinalIgnoreCase)) ?? "";
            audioField = Match(preset.SentenceAudioField);
            gifField = Match(preset.GifField);
            tlField = Match(preset.TranslationField) is { Length: > 0 } tl ? tl : null;
        }
        else
        {
            foreach (var (k, v) in preset.CoreFields) map[k] = v;
            (audioField, gifField, tlField) = (preset.SentenceAudioField, preset.GifField, preset.TranslationField);
        }
        target.Fields = map;
        return new MappingResult(map.Count, audioField, gifField, tlField);
    }

    public static MappingResult AutoMapFields(StandaloneAnkiConfig target, IReadOnlyList<string> modelFields)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedFirst = false;
        string? audioField = null, gifField = null, tlField = null;
        foreach (var field in modelFields)
        {
            var lower = field.Trim().ToLowerInvariant();
            foreach (var (pat, marker) in AutoMapRules)
            {
                if (!pat.IsMatch(lower)) continue;
                if (marker == "@audio") audioField = field;
                else if (marker == "@gif") gifField = field;
                else if (marker == "@tl") tlField = field;
                else if (marker is not null) { map[field] = marker; if (marker == "{expression}") usedFirst = true; }
                break;
            }
        }
        if (!usedFirst && modelFields.Count > 0 && !map.ContainsKey(modelFields[0])) map[modelFields[0]] = "{expression}";
        target.Fields = map;
        return new MappingResult(map.Count, audioField, gifField, tlField);
    }

    public static bool SeedFromTemplateJson(StandaloneAnkiConfig target, JsonObject? tpl)
    {
        if (tpl is null) return false;
        string deck = JsonUtil.Str(tpl["deck"]).Trim(), model = JsonUtil.Str(tpl["model"]).Trim();
        if (deck.Length == 0 || model.Length == 0 || tpl["fieldTemplates"] is not JsonObject ft) return false;
        var fields = ft.Where(kv => !string.IsNullOrWhiteSpace(kv.Key)).ToDictionary(kv => kv.Key, kv => JsonUtil.Str(kv.Value?["value"]), StringComparer.Ordinal);
        if (fields.Count == 0) return false;
        target.Deck = deck; target.Model = model; target.Fields = fields;
        if (JsonUtil.Str(tpl["duplicateBehavior"]).Trim() is { Length: > 0 } b) target.DuplicateBehavior = b;
        if (JsonUtil.Str(tpl["duplicateScope"]).Trim() is { Length: > 0 } s) target.DuplicateScope = s;
        if (tpl["tags"] is JsonArray tags) target.Tags = string.Join(" ", tags.Select(JsonUtil.Str).Where(x => x.Length > 0));
        return true;
    }

    public static JsonObject SamplePreviewRequest(string documentTitle) => JsonNode.Parse($$"""
    {
      "matched": "冒険者", "deinflected": "冒険者", "trace": [],
      "term": {
        "expression": "冒険者", "reading": "ぼうけんしゃ", "rules": "n", "score": 0,
        "furigana": [{"text": "冒", "reading": "ぼう"}, {"text": "険", "reading": "けん"}, {"text": "者", "reading": "しゃ"}],
        "glossaries": [{"dictionary": "JMdict", "glossary": "[\"adventurer\"]", "definitionTags": "n", "termTags": "",
          "tags": [{"name": "n", "category": "partOfSpeech", "order": 0, "score": 0, "notes": "noun"}]}],
        "frequencies": [{"dictionary": "JPDB", "frequencyMode": "rank-based", "frequencies": [{"value": 2400, "displayValue": "2400"}]}],
        "pitches": [{"dictionary": "Kanjium", "pitches": [{"position": 3, "pattern": "", "nasal": [], "devoice": []}], "transcriptions": []}]
      },
      "generation": 1, "sentence": "冒険者さん、お待たせしました！", "matchOffset": 0,
      "searchQuery": "冒険者", "popupSelectionText": "",
      "documentTitle": {{JsonValue.Create(string.IsNullOrWhiteSpace(documentTitle) ? "FINAL FANTASY XIV" : documentTitle).ToJsonString()}},
      "pageUrl": "", "dictionaryAliases": {}, "dictionaryIds": {}, "frequencyDictionaries": ["JPDB"],
      "captureUnavailable": ["sentence-audio", "gif"], "screenshot": {"token": "preview", "filename": "hachidori-preview.jpg"}
    }
    """)!.AsObject();
}
