using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Offline;

namespace HachidoriFfxiv.Anki;

public sealed record FieldTemplate(string Value, string OverwriteMode = "coalesce");

/// <summary>Hachidori's Anki Template markers and field value renderer (anki-templates.js / anki-values.js parity).</summary>
public static partial class AnkiFields
{
    public static readonly string[] CoreMarkers =
    [
        "expression", "reading", "character", "onyomi", "kunyomi", "stroke-count", "furigana", "furigana-plain", "dictionary", "dictionary-alias",
        "definition", "glossary", "glossary-brief", "glossary-no-dictionary", "glossary-plain", "glossary-plain-no-dictionary",
        "glossary-first", "glossary-first-brief", "glossary-first-no-dictionary", "main-definition", "jpmn-primary-definition",
        "conjugation", "part-of-speech", "phonetic-transcriptions", "tags", "popup-selection-text", "search-query", "document-title",
        "url", "url-plain", "miscInfo",
        "sentence", "sentence-furigana", "sentence-furigana-plain", "cloze-prefix", "cloze-body", "cloze-suffix",
        "frequency", "frequencies", "frequency-harmonic-rank", "frequency-harmonic-occurrence", "frequency-average-rank",
        "frequency-average-occurrence", "pitch", "pitch-position", "pitch-accent-positions", "pitch-categories",
        "pitch-accent-categories", "pitch-accent-graphs", "pitch-accent-graphs-jj",
        "audio", "screenshot", "sentence-audio", "gif",
    ];

    public static readonly HashSet<string> UnsupportedOffline = [];

    private const string GlossaryMarkerPrefix = "single-glossary-";
    private static readonly Dictionary<string, string> MarkerAliases = new() { ["pitch-accent"] = "pitch", ["pitch-accents"] = "pitch" };
    private static readonly HashSet<string> Markers = CoreMarkers.Select(m => m.ToLowerInvariant()).Concat(MarkerAliases.Keys).ToHashSet();
    private static readonly string[] DynamicPrefixes = [GlossaryMarkerPrefix, "single-frequency-"];
    private static readonly string[] AnkiFieldSlots = ["expression", "reading", "definition", "sentence", "frequency", "pitch", "audio", "screenshot"];

    private static readonly Dictionary<string, DefinitionOptions> StaticGlossaryOptions = new()
    {
        ["glossary"] = new(), ["glossary-brief"] = new(Brief: true), ["glossary-no-dictionary"] = new(NoDictionary: true),
        ["glossary-plain"] = new(Plain: true), ["glossary-plain-no-dictionary"] = new(Plain: true, NoDictionary: true),
        ["glossary-first"] = new(FirstOnly: true), ["glossary-first-brief"] = new(FirstOnly: true, Brief: true),
        ["glossary-first-no-dictionary"] = new(FirstOnly: true, NoDictionary: true),
    };
    private static readonly Dictionary<string, string> ValueAliases = new()
    {
        ["definition"] = "glossary", ["main-definition"] = "glossary-first", ["jpmn-primary-definition"] = "glossary-first",
        ["frequency"] = "frequencies", ["pitch-accent-positions"] = "pitch-position", ["pitch-categories"] = "pitch-accent-categories",
    };
    private static readonly Dictionary<string, string> PartsOfSpeech = new()
    {
        ["v1"] = "Ichidan verb", ["v5"] = "Godan verb", ["vk"] = "Kuru verb", ["vs"] = "Suru verb", ["vz"] = "Zuru verb", ["adj-i"] = "I-adjective", ["n"] = "Noun",
    };
    private static readonly (string Ending, DefinitionOptions Options)[] GlossaryVariants =
    [
        ("-brief", new(Brief: true)), ("-no-dictionary", new(NoDictionary: true)),
        ("-plain", new(Plain: true)), ("-plain-no-dictionary", new(Plain: true, NoDictionary: true)),
    ];

    [GeneratedRegex(@"\{([^{}]+)\}")] private static partial Regex MarkerPattern();
    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)] private static partial Regex BreakPattern();
    [GeneratedRegex(@"(<style\b[^>]*>[\s\S]*?</style\s*>)", RegexOptions.IgnoreCase)] private static partial Regex StyleElement();
    [GeneratedRegex("[ ,]+")] private static partial Regex TokenSplitRegex();
    [GeneratedRegex(@"^\d+")] private static partial Regex LeadingDigitsRegex();
    [GeneratedRegex("[うくぐすずつづぬふぶむゆるウクグスズツヅヌフブムユル]$")] private static partial Regex VerbEndingRegex();
    [GeneratedRegex(@"(?:する|為る|ずる|(?:[㐀-䶿一-鿿豈-﫿]|[\uD840-\uD87E][\uDC00-\uDFFF])[すず])$")] private static partial Regex SuruEndingRegex();
    [GeneratedRegex("[いイ]$")] private static partial Regex AdjIEndingRegex();
    [GeneratedRegex(@"[_\s]")] private static partial Regex SpaceOrUnderscoreRegex();
    [GeneratedRegex(@"[^\p{L}\p{N}-]")] private static partial Regex NonMarkerCharRegex();
    [GeneratedRegex("-+")] private static partial Regex MultiDashRegex();
    [GeneratedRegex("^id--[0-9a-f]{32}$")] private static partial Regex IdMarkerRegex();
    [GeneratedRegex("^[0-9a-f]{32}$")] private static partial Regex Hex32Regex();

    internal static bool IsGlossaryMarker(string marker) =>
        StaticGlossaryOptions.ContainsKey(marker)
        || (ValueAliases.TryGetValue(marker, out var target) && StaticGlossaryOptions.ContainsKey(target))
        || marker.StartsWith(GlossaryMarkerPrefix, StringComparison.OrdinalIgnoreCase);

    public static List<string> MarkerNames(string template) => MarkerPattern().Matches(template)
        .Select(m => { var n = m.Groups[1].Value.ToLowerInvariant(); return MarkerAliases.GetValueOrDefault(n, n); }).ToList();

    private static bool KnownMarker(string value) =>
        Markers.Contains(value) || DynamicPrefixes.Any(p => value.StartsWith(p, StringComparison.Ordinal) && value.Length > p.Length);

    public static List<string> TemplateErrors(string template) => MarkerPattern().Matches(template)
        .Where(m => !KnownMarker(m.Groups[1].Value.ToLowerInvariant()))
        .Select(m => $"Unknown marker: {m.Value}").Distinct().ToList();

    public static string EscapeHtml(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#x27;");

    public static string EncodeClozeBraces(string value) => string.Concat(StyleElement().Split(value)
        .Select((part, i) => i % 2 == 1 ? part : part.Replace("{", "&#123;").Replace("}", "&#125;")));

    public static string Render(string template, IReadOnlyDictionary<string, string> values)
    {
        var errors = TemplateErrors(template);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
        return string.Join("<br>", BreakPattern().Split(template).SelectMany(segment =>
        {
            var hasMarkers = MarkerPattern().IsMatch(segment);
            var rendered = MarkerPattern().Replace(segment, m =>
            {
                var k = m.Groups[1].Value.ToLowerInvariant();
                return EncodeClozeBraces(values.GetValueOrDefault(k) ?? values.GetValueOrDefault(MarkerAliases.GetValueOrDefault(k, k)) ?? "");
            });
            return hasMarkers && rendered.Trim().Length == 0 ? Array.Empty<string>() : [rendered];
        }));
    }

    public static (Dictionary<string, FieldTemplate> Templates, List<string> Errors) Resolve(JsonObject config, IReadOnlyList<string> fields)
    {
        var model = Str(config["model"]);
        var errors = new List<string>();
        string Available() => fields.Count == 0 ? "" : $" Its fields are {string.Join(", ", fields.Select(f => $"“{f}”"))}.";
        if (config["fieldTemplates"] is not JsonObject saved)
        {
            var rows = fields.ToDictionary(f => f, _ => new StringBuilder(), StringComparer.Ordinal);
            var canonical = fields.GroupBy(f => f.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
            foreach (var sem in AnkiFieldSlots)
            {
                var name = Str(config["fields"]?[sem]);
                if (name.Length == 0) continue;
                if (!canonical.TryGetValue(name.ToLowerInvariant(), out var field))
                {
                    errors.Add($"The {sem} mapping points at field “{name}”, which is unavailable in note type “{model}”.{Available()}");
                    continue;
                }
                var marker = sem == "pitch" && field.Equals("pitchposition", StringComparison.OrdinalIgnoreCase) ? "pitch-position" : sem;
                if (rows[field].Length > 0) rows[field].Append("<br>");
                rows[field].Append('{').Append(marker).Append('}');
            }
            return (rows.ToDictionary(r => r.Key, r => new FieldTemplate(r.Value.ToString())), errors);
        }
        var folded = new Dictionary<string, string>();
        foreach (var (k, _) in saved) folded.TryAdd(k.ToLowerInvariant(), k);
        var used = new HashSet<string>();
        var templates = new Dictionary<string, FieldTemplate>();
        foreach (var field in fields)
        {
            var name = saved.ContainsKey(field) ? field : folded.GetValueOrDefault(field.ToLowerInvariant());
            if (name is null) { templates[field] = new FieldTemplate(""); continue; }
            used.Add(name);
            templates[field] = new FieldTemplate(Str(saved[name]?["value"]), Str(saved[name]?["overwriteMode"]) is { Length: > 0 } m ? m : "coalesce");
        }
        errors.AddRange(saved.Select(p => p.Key).Where(f => !used.Contains(f)).Select(f => $"Template field “{f}” is unavailable in note type “{model}”.{Available()}"));
        foreach (var (field, tpl) in templates) errors.AddRange(TemplateErrors(tpl.Value).Select(e => $"Field “{field}”: {e}"));
        return (templates, errors);
    }

    public static Dictionary<string, string> Build(JsonObject request, IReadOnlyDictionary<string, FieldTemplate> templates,
        Func<DefinitionOptions, string> definition, string audio = "", IReadOnlyList<IReadOnlyList<JsonObject>>? sentenceSegments = null)
    {
        var term = request["term"] as JsonObject ?? new JsonObject();
        string expression = Str(term["expression"]), reading = Str(term["reading"]), sentence = Str(request["sentence"]), matched = Str(request["matched"]);
        var matchOffset = (int)Math.Clamp(JsonUtil.Number(request["matchOffset"], 0), 0, sentence.Length);
        var glossaries = (term["glossaries"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var frequencies = (term["frequencies"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var pitches = (term["pitches"] as JsonArray ?? []).OfType<JsonObject>().ToList();

        string[]? sentenceParts = null;
        string[] Parts() => sentenceParts ??= [EscapeHtml(Slice(sentence, 0, matchOffset)), EscapeHtml(Slice(sentence, matchOffset, matchOffset + matched.Length)), EscapeHtml(Slice(sentence, matchOffset + matched.Length, null))];
        string Sentence() { var p = Parts(); return $"{p[0]}<b>{p[1]}</b>{p[2]}"; }
        string SentenceFurigana(bool plain)
        {
            if (sentenceSegments is null) return Sentence();
            var end = matchOffset + matched.Length;
            return $"{FuriganaHtml(SpanFurigana(Slice(sentence, 0, matchOffset), sentenceSegments[0]), plain)}<b>{FuriganaHtml(MatchedFurigana(expression, reading, term["furigana"], Slice(sentence, matchOffset, end)), plain)}</b>{FuriganaHtml(SpanFurigana(Slice(sentence, end, null), sentenceSegments[1]), plain)}";
        }
        string FirstDict() => glossaries.Count > 0 ? Str(glossaries[0]["dictionary"]) : "";
        string Alias(string d) => request["dictionaryAliases"] is JsonObject a && a.ContainsKey(d) ? Str(a[d]) : d;
        string RawPageUrl() => request["pageUrl"] is JsonValue u && u.GetValueKind() == JsonValueKind.String ? u.GetValue<string>().Trim() : "";
        string PageUrlLink()
        {
            var raw = RawPageUrl();
            if (raw.Length == 0 || raw.Any(c => c < 0x20 || c == 0x7f) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0) return "";
            var esc = EscapeHtml(raw);
            return $"<a href=\"{esc}\">{esc}</a>";
        }

        var table = new Dictionary<string, Func<string>>
        {
            ["expression"] = () => EscapeHtml(expression), ["reading"] = () => EscapeHtml(reading),
            ["character"] = () => "", ["onyomi"] = () => "", ["kunyomi"] = () => "", ["stroke-count"] = () => "",
            ["furigana"] = () => FuriganaHtml(TermFurigana(expression, reading, term["furigana"]), false),
            ["furigana-plain"] = () => FuriganaHtml(TermFurigana(expression, reading, term["furigana"]), true),
            ["dictionary"] = () => EscapeHtml(FirstDict()), ["dictionary-alias"] = () => EscapeHtml(Alias(FirstDict())),
            ["conjugation"] = () => (request["trace"] as JsonArray ?? []).Select(s => EscapeHtml(Str(s?["name"]))).ToList() is { Count: > 0 } st ? string.Join(" « ", st) : EscapeHtml(Str(term["rules"])),
            ["part-of-speech"] = () => UniqueTokens(glossaries.Select(g => Str(g["termTags"])).Prepend(Str(term["rules"]))).Select(t => EscapeHtml(PartsOfSpeech.GetValueOrDefault(t, t))).ToList() is { Count: > 0 } lb ? string.Join(", ", lb) : "Unknown",
            ["tags"] = () => string.Join(", ", UniqueTokens(glossaries.SelectMany(g => DefinitionTagNames(g).Append(Str(g["termTags"])))).Select(t => $"<span class=\"tag\" data-details=\"{EscapeHtml(t)}\">{EscapeHtml(t)}</span>")),
            ["phonetic-transcriptions"] = () => pitches.SelectMany(g => (g["transcriptions"] as JsonArray ?? []).Select(Str)).Where(t => t.Length > 0).Select(t => $"<li class=\"pronunciation\" data-pronunciation-type=\"phonetic-transcription\">{EscapeHtml(t)}</li>").ToList() is { Count: > 0 } items ? $"<ul>{string.Concat(items)}</ul>" : "",
            ["popup-selection-text"] = () => EscapeHtml(Str(request["popupSelectionText"])).Replace("\n", "<br>\n"),
            ["search-query"] = () => EscapeHtml(Str(request["searchQuery"])), ["document-title"] = () => EscapeHtml(Str(request["documentTitle"])),
            ["miscinfo"] = () => EscapeHtml(Str(request["miscInfo"]) is { Length: > 0 } misc ? misc : Str(request["documentTitle"])),
            ["url"] = PageUrlLink, ["url-plain"] = () => EscapeHtml(RawPageUrl()),
            ["sentence"] = Sentence, ["sentence-furigana"] = () => SentenceFurigana(false), ["sentence-furigana-plain"] = () => SentenceFurigana(true),
            ["cloze-prefix"] = () => Parts()[0], ["cloze-body"] = () => Parts()[1], ["cloze-suffix"] = () => Parts()[2],
            ["frequencies"] = () => FrequencyHtml(frequencies, Alias),
            ["frequency-harmonic-rank"] = () => FrequencyAggregate(frequencies, "rank-based", true),
            ["frequency-harmonic-occurrence"] = () => FrequencyAggregate(frequencies, "occurrence-based", true),
            ["frequency-average-rank"] = () => FrequencyAggregate(frequencies, "rank-based", false),
            ["frequency-average-occurrence"] = () => FrequencyAggregate(frequencies, "occurrence-based", false),
            ["pitch"] = () => PitchHtml(pitches),
            ["pitch-position"] = () => string.Join(", ", pitches.SelectMany(g => (g["pitches"] as JsonArray ?? []).OfType<JsonObject>()).Select(PitchDownstep).Distinct()),
            ["pitch-accent-categories"] = () => PitchCategories(expression, reading, Str(term["rules"]), pitches),
            ["pitch-accent-graphs"] = () => PitchAccentGraph.Render(reading.Length > 0 ? reading : expression, pitches, false),
            ["pitch-accent-graphs-jj"] = () => PitchAccentGraph.Render(reading.Length > 0 ? reading : expression, pitches, true),
            ["audio"] = () => audio, ["screenshot"] = () => Screenshot(request),
            ["sentence-audio"] = () => request["sentenceAudio"]?["filename"] is JsonValue f && Str(f).Length > 0 && !Unavailable(request, "sentence-audio") ? $"[sound:{EscapeHtml(Str(f))}]" : "",
            ["gif"] = () => request["gif"]?["filename"] is JsonValue g && Str(g).Length > 0 ? Unavailable(request, "gif") ? "" : $"<img src=\"{EscapeHtml(Str(g))}\">" : Screenshot(request),
        };

        var values = new Dictionary<string, string>();
        var glossaryMarkers = templates.Values.SelectMany(t => MarkerNames(t.Value)).Where(n => n.StartsWith(GlossaryMarkerPrefix, StringComparison.Ordinal)).ToHashSet();
        Dictionary<string, DefinitionOptions>? dynGloss = null;
        Dictionary<string, (string Dictionary, bool Numeric)>? dynFreq = null;

        string ValueFor(string name)
        {
            if (ValueAliases.TryGetValue(name, out var alias)) return ValueFor(alias);
            if (values.TryGetValue(name, out var cached)) return cached;
            var val = "";
            if (StaticGlossaryOptions.TryGetValue(name, out var glossOpt)) val = definition(glossOpt);
            else if (table.TryGetValue(name, out var fn)) val = fn();
            else if (name.StartsWith(GlossaryMarkerPrefix, StringComparison.Ordinal))
            {
                dynGloss ??= DynamicGlossaries(request, glossaries, glossaryMarkers);
                if (dynGloss.TryGetValue(name, out var opt)) val = definition(opt);
            }
            else if (name.StartsWith("single-frequency-", StringComparison.Ordinal))
            {
                dynFreq ??= DynamicFrequencies(request);
                if (dynFreq.TryGetValue(name, out var v)) val = SingleFrequency(frequencies, v.Dictionary, v.Numeric, Alias);
            }
            return values[name] = val;
        }

        var fields = new Dictionary<string, string>();
        foreach (var (field, tpl) in templates)
            fields[field] = Render(tpl.Value, MarkerNames(tpl.Value).Distinct().ToDictionary(n => n, ValueFor));
        return fields;
    }

    private static bool Unavailable(JsonObject req, string kind) => (req["captureUnavailable"] as JsonArray ?? []).Any(n => Str(n) == kind);
    private static string Screenshot(JsonObject req) => req["screenshot"]?["filename"] is JsonValue f && Str(f).Length > 0 && !Unavailable(req, "screenshot") ? $"<img src=\"{EscapeHtml(Str(f))}\">" : "";
    private static IEnumerable<string> DefinitionTagNames(JsonObject g) => g["tags"] is JsonArray t ? t.Select(x => Str(x?["name"])) : AnkiGlossary.ParseTagList(Str(g["definitionTags"]));
    private static List<string> UniqueTokens(IEnumerable<string> vals) => vals.SelectMany(v => TokenSplitRegex().Split(v).Where(t => t.Length > 0)).Distinct().ToList();

    private static string FrequencyHtml(List<JsonObject> groups, Func<string, string> alias)
    {
        var items = groups.SelectMany(g =>
        {
            var name = alias(Str(g["dictionary"]));
            return (g["frequencies"] as JsonArray ?? []).OfType<JsonObject>().Select(v =>
                $"<li>{EscapeHtml(name)}: {EscapeHtml(v["displayValue"] is JsonValue d && d.GetValueKind() == JsonValueKind.String ? d.GetValue<string>() : JsNumber.Format(JsonUtil.Number(v["value"], 0)))}</li>");
        }).ToList();
        return items.Count == 0 ? "" : $"<ul style=\"text-align: left;\">{string.Concat(items)}</ul>";
    }

    public static double FrequencyNumber(JsonObject frequency)
    {
        var m = frequency["displayValue"] is JsonValue d && d.GetValueKind() == JsonValueKind.String ? LeadingDigitsRegex().Match(d.GetValue<string>()) : null;
        return m is { Success: true } && double.TryParse(m.Value, out var n) && n > 0 ? n : JsonUtil.Number(frequency["value"], double.NaN);
    }

    private static string FrequencyAggregate(List<JsonObject> groups, string mode, bool harmonic)
    {
        var nums = new List<double>();
        var seen = new HashSet<string>();
        foreach (var g in groups)
        {
            var gm = g["frequencyMode"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : null;
            if (gm is "rank-based" or "occurrence-based" && gm != mode) continue;
            if (!seen.Add(Str(g["dictionary"]))) continue;
            var first = (g["frequencies"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault();
            var val = first is null ? double.NaN : FrequencyNumber(first);
            if (double.IsFinite(val) && val > 0) nums.Add(val);
        }
        if (nums.Count == 0) return mode == "rank-based" ? "9999999" : "0";
        var total = nums.Sum(v => harmonic ? 1 / v : v);
        return JsNumber.Format(Math.Floor(harmonic ? nums.Count / total : total / nums.Count));
    }

    private static Dictionary<string, (string, bool)> DynamicFrequencies(JsonObject request)
    {
        var v = new Dictionary<string, (string, bool)>();
        foreach (var d in (request["frequencyDictionaries"] as JsonArray ?? []).Select(Str))
            if (DictionaryMarker(d) is { Length: > 0 } k) { v[$"single-frequency-number-{k}"] = (d, true); v[$"single-frequency-{k}"] = (d, false); }
        return v;
    }

    private static string SingleFrequency(List<JsonObject> freqs, string dict, bool numeric, Func<string, string> alias)
    {
        var g = freqs.Where(x => Str(x["dictionary"]) == dict && (x["frequencies"] as JsonArray)?.Count > 0).ToList();
        if (!numeric) return FrequencyHtml(g, alias);
        var val = g.Count > 0 ? FrequencyNumber((JsonObject)g[0]["frequencies"]![0]!) : 0;
        return val > 0 ? JsNumber.Format(val) : "";
    }

    private static string PitchHtml(List<JsonObject> groups) => string.Join("<br>", groups.Select(g =>
    {
        var desc = (g["pitches"] as JsonArray ?? []).OfType<JsonObject>().Select(p =>
        {
            var details = new List<string>(2);
            var nasal = (p["nasal"] as JsonArray ?? []).Select(n => JsNumber.Format(JsonUtil.Number(n, 0))).ToList();
            var devoice = (p["devoice"] as JsonArray ?? []).Select(n => JsNumber.Format(JsonUtil.Number(n, 0))).ToList();
            if (nasal.Count > 0) details.Add($"nasal {string.Join(",", nasal)}");
            if (devoice.Count > 0) details.Add($"devoice {string.Join(",", devoice)}");
            var pat = Str(p["pattern"]);
            return (pat.Length > 0 ? pat : $"position {JsNumber.Format(JsonUtil.Number(p["position"], 0))}") + (details.Count > 0 ? $" ({string.Join("; ", details)})" : "");
        }).Concat((g["transcriptions"] as JsonArray ?? []).Select(Str)).ToList();
        return desc.Count > 0 ? $"<b>{EscapeHtml(Str(g["dictionary"]))}</b>: {string.Join(", ", desc.Select(EscapeHtml))}" : "";
    }).Where(s => s.Length > 0));

    private static object PitchPositions(JsonObject pitch) => Str(pitch["pattern"]) is { Length: > 0 } pat ? pat : JsonUtil.Number(pitch["position"], double.NaN);

    public static string PitchDownstep(JsonObject pitch)
    {
        if (PitchPositions(pitch) is string pat)
        {
            var ds = new List<int>();
            for (var i = 1; i < pat.Length; i++) if (pat[i - 1] == 'H' && pat[i] == 'L') ds.Add(i);
            if (ds.Count == 0) ds.Add(pat.StartsWith('L') ? 0 : -1);
            return string.Join(",", ds);
        }
        return JsNumber.Format((double)PitchPositions(pitch));
    }

    public static string? PitchCategory(string reading, JsonObject pitch, IReadOnlyCollection<string> wordClasses, string expression)
    {
        var first = PitchDownstep(pitch).Split(',')[0];
        var pos = double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : double.NaN;
        if (pos == 0) return "heiban";
        if (double.IsNaN(pos) || pos < 0) return null;
        if (PitchPositions(pitch) is string pat && pat.IndexOf('H', (int)pos) >= 0) return null;
        var cls = wordClasses.ToHashSet();
        bool isKifuku = !(cls.Contains("vs") && cls.Contains("n"))
            && (((cls.Contains("v1") || cls.Contains("v5") || cls.Contains("vk")) && VerbEndingRegex().IsMatch(expression))
             || ((cls.Contains("vs") || cls.Contains("vz")) && SuruEndingRegex().IsMatch(expression))
             || (cls.Contains("adj-i") && AdjIEndingRegex().IsMatch(expression)));
        return isKifuku ? "kifuku" : pos == 1 ? "atamadaka" : pos >= PitchAccentGraph.SplitMorae(reading).Count ? "odaka" : "nakadaka";
    }

    private static string PitchCategories(string expr, string reading, string rules, List<JsonObject> groups)
    {
        var word = reading.Length > 0 ? reading : expr;
        var classes = UniqueTokens([rules]);
        return string.Join(",", groups.SelectMany(g => (g["pitches"] as JsonArray ?? []).OfType<JsonObject>())
            .Select(p => PitchCategory(word, p, classes, expr)).Where(c => c is not null).Distinct());
    }

    private static string FuriganaHtml(IEnumerable<FuriganaSegment> segs, bool plain) => string.Concat(segs.Select((s, i) =>
        s.Reading.Length == 0 ? EscapeHtml(s.Text)
        : plain ? $"{(i > 0 ? " " : "")}{EscapeHtml(s.Text)}[{EscapeHtml(s.Reading)}]" : $"<ruby>{EscapeHtml(s.Text)}<rt>{EscapeHtml(s.Reading)}</rt></ruby>"));

    public static IReadOnlyList<FuriganaSegment> TermFurigana(string expression, string reading, JsonNode? furigana)
    {
        if (furigana is JsonArray { Count: > 0 } arr && arr.All(s => s?["text"] is JsonValue t && t.GetValueKind() == JsonValueKind.String && s["reading"] is JsonValue r && r.GetValueKind() == JsonValueKind.String))
        {
            var segs = arr.Select(s => new FuriganaSegment(Str(s!["text"]), Str(s["reading"]))).ToList();
            if (string.Concat(segs.Select(s => s.Text)) == expression) return segs;
        }
        return SegmentFurigana(expression, reading);
    }

    public static IReadOnlyList<FuriganaSegment> SegmentFurigana(string expression, string reading) =>
        KanjiFurigana.Distribute(expression, reading) ?? [new FuriganaSegment(expression, reading)];

    public static IReadOnlyList<FuriganaSegment> MatchedFurigana(string expression, string reading, JsonNode? furigana, string matched)
    {
        if (matched == expression) return TermFurigana(expression, reading, furigana);
        int Stem(string text)
        {
            var len = 0;
            while (len < text.Length && len < matched.Length && KanjiFurigana.ToHiragana(text[len].ToString()) == KanjiFurigana.ToHiragana(matched[len].ToString())) len++;
            return len;
        }
        int stem = Stem(expression), rStem = Stem(reading);
        if (rStem > 0 && rStem >= stem) return [new FuriganaSegment(matched, "")];
        var ending = expression[stem..];
        if (stem == 0 || !reading.EndsWith(ending, StringComparison.Ordinal)) return [new FuriganaSegment(matched, reading)];
        return [.. SegmentFurigana(expression[..stem], reading[..(reading.Length - ending.Length)]), new FuriganaSegment(matched[stem..], "")];
    }

    private static List<FuriganaSegment> SpanFurigana(string text, IReadOnlyList<JsonObject> spans)
    {
        var segs = new List<FuriganaSegment>();
        var pos = 0;
        foreach (var span in spans)
        {
            int start = (int)JsonUtil.Number(span["start"], 0), len = (int)JsonUtil.Number(span["length"], 0);
            if (start > pos) segs.Add(new FuriganaSegment(Slice(text, pos, start), ""));
            var cand = (span["candidates"] as JsonArray)?.FirstOrDefault();
            segs.AddRange(MatchedFurigana(Str(cand?["expression"]), Str(cand?["reading"]), null, Slice(text, start, start + len)));
            pos = start + len;
        }
        if (pos < text.Length) segs.Add(new FuriganaSegment(Slice(text, pos, null), ""));
        return segs;
    }

    public static string DictionaryMarker(string name) =>
        MultiDashRegex().Replace(NonMarkerCharRegex().Replace(SpaceOrUnderscoreRegex().Replace(name, "-"), ""), "-").Trim('-').ToLowerInvariant();

    private static Dictionary<string, DefinitionOptions> DynamicGlossaries(JsonObject request, List<JsonObject> glossaries, HashSet<string> requested)
    {
        var exact = new Dictionary<string, string>();
        var variants = new Dictionary<string, List<(string Name, DefinitionOptions Options)>>();
        var bases = new HashSet<string>();
        foreach (var name in requested)
        {
            var key = name[GlossaryMarkerPrefix.Length..];
            exact[key] = name; bases.Add(key);
            foreach (var (ending, opt) in GlossaryVariants)
                if (key.EndsWith(ending, StringComparison.Ordinal))
                {
                    var bk = key[..^ending.Length]; bases.Add(bk);
                    (variants.TryGetValue(bk, out var l) ? l : variants[bk] = []).Add((name, opt));
                }
        }
        var aliases = request["dictionaryAliases"] as JsonObject;
        var ids = request["dictionaryIds"] as JsonObject;
        var wantsId = bases.Any(k => IdMarkerRegex().IsMatch(k));
        var descriptors = glossaries.Select(g => Str(g["dictionary"])).Distinct().Select(d => (
            Dictionary: d, Legacy: DictionaryMarker(d),
            Alias: aliases is not null && aliases.ContainsKey(d) ? DictionaryMarker(Str(aliases[d]).Normalize(NormalizationForm.FormKC)) : "",
            Id: wantsId && Hex32Regex().IsMatch(Str(ids?[d])) ? $"id--{Str(ids![d])}" : "")).ToList();

        var owners = new Dictionary<string, string?>();
        void Claim(string k, string d) { if (k.Length > 0 && bases.Contains(k)) owners[k] = owners.TryGetValue(k, out var cur) ? (cur == d ? d : null) : d; }
        foreach (var d in descriptors) { Claim(d.Legacy, d.Dictionary); if (d.Alias != d.Legacy) Claim(d.Alias, d.Dictionary); }

        var resolved = new Dictionary<string, DefinitionOptions>();
        for (var phase = 0; phase < 3; phase++)
        {
            string Key((string Dictionary, string Legacy, string Alias, string Id) d)
            {
                var k = phase == 0 ? d.Legacy : phase == 1 ? d.Alias : d.Id;
                return phase != 1 || (owners.TryGetValue(k, out var owner) && owner == d.Dictionary) ? k : "";
            }
            foreach (var d in descriptors)
                if (Key(d) is { Length: > 0 } k && exact.TryGetValue(k, out var n)) resolved.TryAdd(n, new DefinitionOptions(Dictionary: d.Dictionary));
            foreach (var d in descriptors)
                if (Key(d) is { Length: > 0 } k && variants.TryGetValue(k, out var ms))
                    foreach (var (n, opt) in ms) resolved.TryAdd(n, opt with { Dictionary = d.Dictionary });
        }
        return resolved;
    }

    private static string Slice(string text, int start, int? end)
    {
        int a = Math.Clamp(start, 0, text.Length), b = Math.Clamp(end ?? text.Length, 0, text.Length);
        return a >= b ? "" : text[a..b];
    }

    internal static string Str(JsonNode? node) => JsonUtil.Str(node);
}
