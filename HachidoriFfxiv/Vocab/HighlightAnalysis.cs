using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Vocab;

public enum VocabHighlightSource
{
    Jiten = 0,
    Anki = 1,
    JitenAndAnki = 2,
}

public enum VocabHighlightMode
{
    IPlusOneAndUnknown = 0,
    IPlusOneOnly = 1,
    AllUnknown = 2,
}

public enum ParsedWordState : byte
{
    Known = 0,
    Unknown = 1,
    Learning = 2,
    Due = 3,
    Ignored = 4,
}

public sealed record ParsedWord(
    int Start,
    int End,
    string Key,
    string Surface,
    string Spelling,
    string Reading,
    ParsedWordState State,
    int FrequencyRank,
    bool IsLeech,
    bool IsProperNoun,
    bool IsTrivial);

public readonly record struct HighlightOptions(
    VocabHighlightMode Mode,
    HighlightDrawStyle DrawStyle,
    uint IPlusOneColor,
    uint UnknownColor,
    uint DueColor,
    uint LearningColor,
    bool HighlightDueAndLeeches,
    bool HighlightLearning,
    bool IgnoreProperNouns,
    int MaxFrequencyRank,
    bool IgnoreKatakana = false);

public readonly record struct HighlightResult(
    IReadOnlyList<TextHighlightSpan> Spans,
    int IPlusOneCount,
    int UnknownCount);

public readonly record struct AutoFocusStopCandidate(
    int StopIndex,
    string Addon,
    bool IsBody,
    int TargetIndex,
    int CharStart,
    int CharEnd);

/// <summary>Pure sentence-level i+1 analyzer, Jiten state classifier, and controller auto-focus target selector.</summary>
public static class HighlightAnalysis
{
    private static readonly HashSet<string> BasicFunctionSurfaces = new(
        "の は が を に へ で と も や か な ね よ わ さ ぞ ぜ て だ た ぬ ん ず から まで より ほど だけ ばかり ながら ので のに けど です ます ない なく いる いた ある あった する して した なる なった れる られる せる させる たい よう そう これ それ あれ どれ この その あの どの ここ そこ あそこ どこ こう どう って とは には では じゃ なら"
            .Split(' ', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.Ordinal);

    public static ParsedWordState ClassifyJitenStates(IReadOnlyList<JitenKnownState>? states)
    {
        if (states is null || states.Count == 0) return ParsedWordState.Unknown;
        bool hasKnown = false, hasIgnored = false, hasDue = false, hasYoung = false, hasNew = false;
        for (var i = 0; i < states.Count; i++)
        {
            switch (states[i])
            {
                case JitenKnownState.Blacklisted:
                case JitenKnownState.Suspended:
                    hasIgnored = true;
                    break;
                case JitenKnownState.Mature:
                case JitenKnownState.Mastered:
                case JitenKnownState.Redundant:
                    hasKnown = true;
                    break;
                case JitenKnownState.Due:
                    hasDue = true;
                    break;
                case JitenKnownState.Young:
                    hasYoung = true;
                    break;
                case JitenKnownState.New:
                    hasNew = true;
                    break;
            }
        }
        if (hasIgnored) return ParsedWordState.Ignored;
        if (hasKnown) return ParsedWordState.Known;
        if (hasDue) return ParsedWordState.Due;
        if (hasYoung) return ParsedWordState.Learning;
        return hasNew ? ParsedWordState.Unknown : ParsedWordState.Known;
    }

    public static bool IsProperNounPos(IReadOnlyList<string>? partsOfSpeech)
    {
        if (partsOfSpeech is null || partsOfSpeech.Count == 0) return false;
        var sawProper = false;
        for (var i = 0; i < partsOfSpeech.Count; i++)
        {
            var p = partsOfSpeech[i];
            if (p.Contains("proper", StringComparison.OrdinalIgnoreCase)
                || p.Contains("person", StringComparison.OrdinalIgnoreCase)
                || p.Contains("place", StringComparison.OrdinalIgnoreCase)
                || p.Contains("character", StringComparison.OrdinalIgnoreCase)
                || p.Contains("surname", StringComparison.OrdinalIgnoreCase)
                || p.Contains("given name", StringComparison.OrdinalIgnoreCase)
                || p.Contains("organization", StringComparison.OrdinalIgnoreCase)
                || p.Contains("company", StringComparison.OrdinalIgnoreCase))
            {
                sawProper = true;
            }
            else if (p.Length > 0)
            {
                return false;
            }
        }
        return sawProper;
    }

    public static bool IsKatakanaChar(int cp) =>
        cp is >= 0x30A0 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F;

    public static bool IsKatakanaOnly(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var hasKatakanaLetter = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp is >= 0x30A1 and <= 0x30FA or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F)
                hasKatakanaLetter = true;
            else if (cp is 0x30A0 or 0x30FB or 0x30FC or 0x30FD or 0x30FE or 0x30FF)
                continue;
            else if (Japanese.IsJapanese(cp))
                return false;
        }
        return hasKatakanaLetter;
    }

    public static bool HasHighlightableJapanese(string? text, bool ignoreKatakana)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (!ignoreKatakana)
            {
                if (Japanese.IsJapanese(cp)) return true;
            }
            else if (Japanese.IsKanji(cp) || cp is >= 0x3041 and <= 0x309F)
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsTrivialJitenToken(string surface, IReadOnlyList<string>? partsOfSpeech)
    {
        if (string.IsNullOrWhiteSpace(surface)) return true;
        var hasJapanese = false;
        foreach (var rune in surface.EnumerateRunes())
            if (Japanese.IsJapanese(rune.Value)) { hasJapanese = true; break; }
        if (!hasJapanese) return true;

        if (partsOfSpeech is { Count: > 0 })
        {
            var allPunctOrSymbol = true;
            var allBasicPos = true;
            for (var i = 0; i < partsOfSpeech.Count; i++)
            {
                var p = partsOfSpeech[i];
                var isPunct = p.Contains("punct", StringComparison.OrdinalIgnoreCase) || p.Contains("symbol", StringComparison.OrdinalIgnoreCase);
                var isFunc = isPunct || p.Contains("particle", StringComparison.OrdinalIgnoreCase)
                    || p.Contains("auxiliary", StringComparison.OrdinalIgnoreCase)
                    || p.Contains("copula", StringComparison.OrdinalIgnoreCase);
                if (!isPunct) allPunctOrSymbol = false;
                if (!isFunc) allBasicPos = false;
            }
            if (allPunctOrSymbol) return true;
            if (allBasicPos && BasicFunctionSurfaces.Contains(surface)) return true;
        }
        return BasicFunctionSurfaces.Contains(surface);
    }

    /// <summary>Splits text into sentence intervals [Start, End) on Japanese/ASCII sentence terminators and paragraph breaks (\n\n), keeping single soft wraps inside the same sentence.</summary>
    public static List<(int Start, int End)> SplitSentences(string text)
    {
        var result = new List<(int Start, int End)>();
        if (string.IsNullOrEmpty(text)) return result;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '。' or '！' or '？' or '!' or '?')
            {
                while (i + 1 < text.Length && text[i + 1] is '。' or '！' or '？' or '!' or '?' or '」' or '』' or '）' or ')' or '"' or '\r' or '\n')
                    i++;
                var end = i + 1;
                if (end > start) result.Add((start, end));
                start = end;
            }
            else if (c is '\r' or '\n')
            {
                var next = i + 1 + (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 1 : 0);
                if (next < text.Length && text[next] is '\r' or '\n')
                {
                    while (next < text.Length && text[next] is '\r' or '\n') next++;
                    if (next > start) result.Add((start, next));
                    start = next;
                    i = next - 1;
                }
            }
        }
        if (start < text.Length) result.Add((start, text.Length));
        return result;
    }

    public static HighlightResult Analyze(string text, IReadOnlyList<ParsedWord> words, HighlightOptions options)
    {
        if (string.IsNullOrEmpty(text) || words.Count == 0) return new([], 0, 0);
        var sentences = SplitSentences(text);
        if (sentences.Count == 0) return new([], 0, 0);

        var spans = new List<TextHighlightSpan>();
        var iPlusOneKeys = new HashSet<string>(StringComparer.Ordinal);
        var unknownKeys = new HashSet<string>(StringComparer.Ordinal);
        var sentenceUnknownKeys = new HashSet<string>(StringComparer.Ordinal);
        var sentenceWords = new List<ParsedWord>();

        for (var s = 0; s < sentences.Count; s++)
        {
            var (sStart, sEnd) = sentences[s];
            sentenceWords.Clear();
            sentenceUnknownKeys.Clear();

            for (var i = 0; i < words.Count; i++)
            {
                var w = words[i];
                if (w.Start < sStart || w.Start >= sEnd || w.End <= w.Start) continue;
                sentenceWords.Add(w);
                if (IsCountedUnknown(w, options)) sentenceUnknownKeys.Add(w.Key);
            }

            var isIPlusOneSentence = sentenceUnknownKeys.Count == 1;
            for (var i = 0; i < sentenceWords.Count; i++)
            {
                var w = sentenceWords[i];
                if (w.IsTrivial || w.State == ParsedWordState.Ignored) continue;
                if (options.IgnoreProperNouns && w.IsProperNoun) continue;
                if (options.IgnoreKatakana && IsKatakanaOnly(w.Surface)) continue;

                if (w.State == ParsedWordState.Unknown)
                {
                    if (!PassesFrequencyFilter(w, options)) continue;
                    unknownKeys.Add(w.Key);
                    if (isIPlusOneSentence) iPlusOneKeys.Add(w.Key);

                    switch (options.Mode)
                    {
                        case VocabHighlightMode.IPlusOneOnly:
                            if (isIPlusOneSentence)
                                spans.Add(new TextHighlightSpan(w.Start, w.End, WordHighlightKind.IPlusOne, options.IPlusOneColor, options.DrawStyle));
                            break;
                        case VocabHighlightMode.AllUnknown:
                            spans.Add(new TextHighlightSpan(w.Start, w.End, WordHighlightKind.Unknown, options.UnknownColor, options.DrawStyle));
                            break;
                        default:
                            spans.Add(isIPlusOneSentence
                                ? new TextHighlightSpan(w.Start, w.End, WordHighlightKind.IPlusOne, options.IPlusOneColor, options.DrawStyle)
                                : new TextHighlightSpan(w.Start, w.End, WordHighlightKind.Unknown, options.UnknownColor, options.DrawStyle));
                            break;
                    }
                }
                else if (options.HighlightDueAndLeeches && (w.State == ParsedWordState.Due || w.IsLeech))
                {
                    spans.Add(new TextHighlightSpan(w.Start, w.End, WordHighlightKind.DueOrLeech, options.DueColor, options.DrawStyle));
                }
                else if (options.HighlightLearning && w.State == ParsedWordState.Learning)
                {
                    spans.Add(new TextHighlightSpan(w.Start, w.End, WordHighlightKind.Learning, options.LearningColor, options.DrawStyle));
                }
            }
        }

        if (spans.Count > 1) spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return new(spans, iPlusOneKeys.Count, unknownKeys.Count);
    }

    private static bool IsCountedUnknown(ParsedWord w, HighlightOptions options) =>
        w.State == ParsedWordState.Unknown
        && !w.IsTrivial
        && !(options.IgnoreProperNouns && w.IsProperNoun)
        && !(options.IgnoreKatakana && IsKatakanaOnly(w.Surface));

    private static bool PassesFrequencyFilter(ParsedWord w, HighlightOptions options) =>
        options.MaxFrequencyRank <= 0 || w.FrequencyRank <= 0 || w.FrequencyRank <= options.MaxFrequencyRank;

    /// <summary>
    /// Finds the best highlighted mining target to auto-focus on entering controller mode.
    /// Restricts focus strictly to text/dialogue containers (Backlog, Talk body, TalkSubtitle, _BattleTalk, speech bubbles)
    /// and ignores random UI menus and HUD elements.
    /// </summary>
    public static int? FindAutoFocusStop(
        IReadOnlyList<AutoFocusStopCandidate> stops,
        Func<int, IReadOnlyList<TextHighlightSpan>> highlightsForTarget)
    {
        if (stops.Count == 0) return null;

        // Track which addons have an explicit Body block (e.g. Talk has speaker + body; skip speaker name for auto-focus).
        var addonsWithBody = new HashSet<string>(StringComparer.Ordinal);
        var bestTier = int.MaxValue;
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            var tier = GameUiHeuristics.TextFocusPriority(s.Addon);
            if (tier < 0) continue;
            if (tier < bestTier) bestTier = tier;
            if (s.IsBody) addonsWithBody.Add(s.Addon);
        }
        if (bestTier == int.MaxValue) return null;

        // Evaluate only stops belonging to the highest-priority eligible text container tier on screen.
        int? bestStop = null;
        var bestKindRank = int.MaxValue;
        var targetSpanCache = new Dictionary<int, IReadOnlyList<TextHighlightSpan>>();

        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            if (GameUiHeuristics.TextFocusPriority(s.Addon) != bestTier) continue;
            if (addonsWithBody.Contains(s.Addon) && !s.IsBody) continue;

            if (!targetSpanCache.TryGetValue(s.TargetIndex, out var spans))
                targetSpanCache[s.TargetIndex] = spans = highlightsForTarget(s.TargetIndex);
            if (spans.Count == 0) continue;

            for (var k = 0; k < spans.Count; k++)
            {
                var sp = spans[k];
                // Match the stop containing span.Start, or first overlapping stop if tokenizer boundaries differ slightly.
                if (s.CharEnd <= sp.Start || s.CharStart >= sp.End) continue;
                var rank = FocusKindRank(sp.Kind);
                if (rank < bestKindRank)
                {
                    bestKindRank = rank;
                    bestStop = s.StopIndex;
                    if (rank == 0) return bestStop; // First i+1 target in reading order!
                }
                break;
            }
        }

        return bestStop;
    }

    private static int FocusKindRank(WordHighlightKind kind) => kind switch
    {
        WordHighlightKind.IPlusOne => 0,
        WordHighlightKind.Unknown => 1,
        WordHighlightKind.DueOrLeech => 2,
        WordHighlightKind.Learning => 3,
        _ => 4,
    };
}
