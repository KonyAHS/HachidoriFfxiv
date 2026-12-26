using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Offline;

/// <summary>Kanji furigana splitting ported from Hachidori's render/glossary.js (preserving JS UTF-16 semantics).</summary>
public sealed class KanjiFurigana
{
    private const string DakutenKana = "かきくけこさしすせそたちつてとはひふへほ", HandakutenKana = "はひふへほ";
    private const string URowKana = "うくぐすつぬぶむる", IRowKana = "いきぎしちにびみり", SokuonKana = "つちくきり";
    private static readonly IReadOnlySet<string> NoKanjiReadings = new HashSet<string>();
    private static readonly Lazy<KanjiFurigana> Bundled = new(LoadBundled);

    private readonly Func<string, IReadOnlySet<string>> kanjiReadings;
    private readonly Kanwa kanwa;

    public KanjiFurigana(IReadOnlyDictionary<string, string> kanjidic, IReadOnlyDictionary<string, string> kanwaReadings,
        IReadOnlyDictionary<string, string> kanwaCompounds)
    {
        kanjiReadings = CreateKanjiReadings(kanjidic, null);
        kanwa = new Kanwa(kanwaReadings, kanwaCompounds, kanjiReadings);
    }

    public static KanjiFurigana Shared => Bundled.Value;

    private static KanjiFurigana LoadBundled()
    {
        Stream Res(string name) => typeof(KanjiFurigana).Assembly.GetManifestResourceStream($"HachidoriFfxiv.Offline.{name}.json")
            ?? throw new InvalidOperationException($"The bundled {name}.json is missing.");
        static Dictionary<string, string> Table(JsonElement el) =>
            el.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);
        using var kanjidic = JsonDocument.Parse(Res("kanji-readings"));
        using var kanwaDoc = JsonDocument.Parse(Res("kanwa-readings"));
        return new KanjiFurigana(Table(kanjidic.RootElement.GetProperty("readings")),
            Table(kanwaDoc.RootElement.GetProperty("readings")), Table(kanwaDoc.RootElement.GetProperty("compounds")));
    }

    public IReadOnlyList<FuriganaSegment>? For(string expression, string reading)
    {
        var local = DistributeFurigana(expression, reading, null);
        var segments = local ?? DistributeFurigana(expression, reading, kanjiReadings);
        if (segments is null) return null;
        var furigana = SplitKanjiRuns(segments, kanjiReadings, kanwa);
        return ReferenceEquals(furigana, local) ? null : furigana;
    }

    public static IReadOnlyList<FuriganaSegment>? Distribute(string expression, string reading) => DistributeFurigana(expression, reading, null);

    private sealed class Group(bool isKana, string text)
    {
        public bool IsKana { get; } = isKana;
        public string Text { get; } = text;
        public string? NormalizedText { get; set; }
        public List<string>? CodePointList { get; set; }
    }

    private static List<FuriganaSegment>? DistributeFurigana(string expression, string reading, Func<string, IReadOnlySet<string>>? readings)
    {
        if (reading.Length == 0 || reading == expression) return [new FuriganaSegment(expression, "")];
        var groups = new List<Group>(4);
        int start = 0;
        var currentKana = false;
        for (var i = 0; i < expression.Length;)
        {
            var step = char.IsHighSurrogate(expression[i]) && i + 1 < expression.Length && char.IsLowSurrogate(expression[i + 1]) ? 2 : 1;
            var isKana = step == 1 && expression[i] is >= '぀' and <= 'ヿ';
            if (i == 0) currentKana = isKana;
            else if (isKana != currentKana) { groups.Add(new Group(currentKana, expression[start..i])); start = i; currentKana = isKana; }
            i += step;
        }
        if (start < expression.Length) groups.Add(new Group(currentKana, expression[start..]));
        foreach (var g in groups) if (g.IsKana) g.NormalizedText = ToHiragana(g.Text);
        return SegmentizeFurigana(reading, ToHiragana(reading), groups, 0, readings);
    }

    private static List<FuriganaSegment>? SegmentizeFurigana(string reading, string normalizedReading, List<Group> groups,
        int groupStart, Func<string, IReadOnlySet<string>>? readings)
    {
        var groupCount = groups.Count - groupStart;
        if (groupCount <= 0) return reading.Length == 0 ? [] : null;
        var group = groups[groupStart];
        if (group.IsKana)
        {
            if (group.NormalizedText is not null && normalizedReading.StartsWith(group.NormalizedText, StringComparison.Ordinal))
            {
                var segments = SegmentizeFurigana(Substring(reading, group.Text.Length), Substring(normalizedReading, group.Text.Length), groups, groupStart + 1, readings);
                if (segments is not null)
                {
                    if (reading.StartsWith(group.Text, StringComparison.Ordinal)) segments.Insert(0, new FuriganaSegment(group.Text, ""));
                    else segments.InsertRange(0, KanaSegments(group.Text, reading));
                    return segments;
                }
            }
            return null;
        }

        var groupCodePoints = readings is not null ? group.CodePointList ??= SplitCodePoints(group.Text) : null;
        List<FuriganaSegment>? result = null;
        for (var index = reading.Length; index >= group.Text.Length; index--)
        {
            var segments = readings is null || ReadKanjiRun(groupCodePoints!, Substring(normalizedReading, 0, index), readings) is not null
                ? SegmentizeFurigana(Substring(reading, index), Substring(normalizedReading, index), groups, groupStart + 1, readings)
                : null;
            if (segments is not null)
            {
                if (result is not null) return null;
                segments.Insert(0, new FuriganaSegment(group.Text, Substring(reading, 0, index)));
                result = segments;
            }
            if (groupCount == 1) break;
        }
        return result;
    }

    private static List<FuriganaSegment> KanaSegments(string text, string reading)
    {
        static char? At(string s, int i) => i < s.Length ? s[i] : null;
        var segments = new List<FuriganaSegment>();
        int start = 0;
        var state = At(reading, 0) == At(text, 0);
        for (var i = 1; i < text.Length; i++)
        {
            var next = At(reading, i) == At(text, i);
            if (state == next) continue;
            segments.Add(new FuriganaSegment(Substring(text, start, i), state ? "" : Substring(reading, start, i)));
            state = next; start = i;
        }
        segments.Add(new FuriganaSegment(Substring(text, start), state ? "" : Substring(reading, start, text.Length)));
        return segments;
    }

    private static IReadOnlyList<FuriganaSegment> SplitKanjiRuns(List<FuriganaSegment> segments, Func<string, IReadOnlySet<string>> readings, Kanwa kanwa)
    {
        var split = new List<FuriganaSegment>(segments.Count);
        foreach (var seg in segments)
        {
            if (seg.Reading.Length == 0 || seg.Text.Length < 2) { split.Add(seg); continue; }
            var chars = SplitCodePoints(seg.Text);
            if (chars.Count < 2) { split.Add(seg); continue; }
            var reading = ToHiragana(seg.Reading);
            var bounds = ReadKanjiRun(chars, reading, readings)?.Select(b => (int?)b).ToList();
            if (bounds is null)
            {
                bounds = ReadKanwaRun(chars, reading, kanwa);
                // A run of kanji that kanwa reads only as a whole, or not at all, splits with one block taking the rest (景色 けしき is 景(け)色(しき)).
                if ((bounds is null || (bounds.Count > 0 && bounds.Skip(1).Take(bounds.Count - 2).All(b => b is null))) && chars.All(IsHan))
                    bounds = ReadRemainderRun(chars, reading, kanwa.RemainderReadings) ?? bounds;
            }
            if (bounds is not { Count: > 0 }) { split.Add(seg); continue; }
            for (int start = 0, end = 1; end <= chars.Count; end++)
            {
                if (end < bounds.Count && bounds[end] is null) continue;
                split.Add(new FuriganaSegment(
                    end - start == 1 ? chars[start] : string.Concat(chars.Skip(start).Take(end - start)),
                    Slice(seg.Reading, start < bounds.Count ? bounds[start] ?? 0 : 0, end < bounds.Count ? bounds[end] : null)));
                start = end;
            }
        }
        return split.Count == segments.Count ? segments : split;
    }

    private static List<int>? ReadKanjiRun(IReadOnlyList<string> text, string reading, Func<string, IReadOnlySet<string>> readings)
    {
        var ends = new Dictionary<int, int> { [0] = 0 };
        var steps = new List<Dictionary<int, int>>();
        var forms = NoKanjiReadings;
        foreach (var ch in text)
        {
            if (ch != "々") forms = readings(ch);
            var next = new Dictionary<int, int>();
            foreach (var (end, start) in ends)
                foreach (var form in forms)
                    if (StartsWithAt(reading, form, end))
                    {
                        var shareEnd = end + form.Length;
                        next[shareEnd] = next.ContainsKey(shareEnd) || start < 0 ? -1 : end;
                    }
            if (next.Count == 0) return null;
            steps.Add(next);
            ends = next;
        }
        if (!ends.TryGetValue(reading.Length, out var last)) return null;
        if (last < 0) return [];
        var bounds = new int[steps.Count + 1];
        bounds[steps.Count] = reading.Length;
        for (var i = steps.Count - 1; i >= 0; i--) bounds[i] = steps[i][bounds[i + 1]];
        return bounds.ToList();
    }

    private sealed record Split(int Count, List<int?>? Shares);

    private static List<int?>? ReadKanwaRun(IReadOnlyList<string> chars, string reading, Kanwa kanwa)
    {
        if (!chars.Any(kanwa.Adds)) return null;
        var starting = chars.Select((_, i) => kanwa.Compounds(chars, i)).ToList();
        var forms = NoKanjiReadings;
        var charForms = chars.Select(ch => ch == "々" ? forms : forms = kanwa.KanjiReadings(ch)).ToList();
        var best = new Dictionary<int, Split?>();

        Split? Read(int idx, int end)
        {
            if (idx == chars.Count) return end == reading.Length ? new Split(0, []) : null;
            var key = idx * (reading.Length + 1) + end;
            if (best.TryGetValue(key, out var cached)) return cached;
            Split? found = null;
            foreach (var comp in starting[idx])
                foreach (var (whole, shares) in comp.Readings)
                    if (StartsWithAt(reading, whole, end))
                        found = BetterSplit(found, comp.Characters.Count, shares.Select(s => s is null ? null : end + s).ToList(),
                            Read(idx + comp.Characters.Count, end + whole.Length));
            foreach (var form in charForms[idx])
                if (StartsWithAt(reading, form, end))
                    found = BetterSplit(found, 0, [end], Read(idx + 1, end + form.Length));
            return best[key] = found;
        }

        var split = Read(0, 0);
        return split is null ? null : split.Shares is null ? [] : [.. split.Shares, reading.Length];
    }

    /// <summary>Reads each kanji by a complete reading except one block, the shortest that works, which takes the rest; null where none or several do.</summary>
    private static List<int?>? ReadRemainderRun(List<string> chars, string reading, Func<string, IReadOnlySet<string>> readings)
    {
        for (var length = 1; length < chars.Count; length++)
        {
            List<int?>? found = null;
            for (var start = 0; start + length <= chars.Count; start++)
            {
                List<string> before = chars.GetRange(0, start), after = chars.GetRange(start + length, chars.Count - start - length);
                for (var blockStart = 0; blockStart < reading.Length; blockStart++)
                {
                    if (ReadKanjiRun(before, reading[..blockStart], readings) is not { } head) continue;
                    for (var blockEnd = blockStart + 1; blockEnd <= reading.Length; blockEnd++)
                    {
                        if (ReadKanjiRun(after, reading[blockEnd..], readings) is not { } tail) continue;
                        if (found is not null || head.Count == 0 || tail.Count == 0) return null;
                        found = [.. head.SkipLast(1).Select(b => (int?)b), blockStart, .. Enumerable.Repeat((int?)null, length - 1), .. tail.Select(b => (int?)(blockEnd + b))];
                    }
                }
            }
            if (found is not null) return found;
        }
        return null;
    }

    private static Split? BetterSplit(Split? found, int count, List<int?> shares, Split? rest)
    {
        if (rest is null) return found;
        var split = new Split(count + rest.Count, rest.Shares is null ? null : [.. shares, .. rest.Shares]);
        if (found is null || split.Count > found.Count) return split;
        if (split.Count < found.Count || (split.Shares is not null && found.Shares is not null && split.Shares.SequenceEqual(found.Shares))) return found;
        return found with { Shares = null };
    }

    private static Func<string, IReadOnlySet<string>> CreateKanjiReadings(IReadOnlyDictionary<string, string> table, Func<string, IReadOnlySet<string>>? baseReadings)
    {
        var cache = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var gate = new object();
        return ch =>
        {
            lock (gate)
            {
                if (cache.TryGetValue(ch, out var forms)) return forms;
                forms = !table.TryGetValue(ch, out var raw) ? (baseReadings is null ? NoKanjiReadings : baseReadings(ch))
                    : baseReadings is null ? KanjiReadingForms(raw)
                    : new HashSet<string>(baseReadings(ch).Concat(KanjiReadingForms(raw)), StringComparer.Ordinal);
                return cache[ch] = forms;
            }
        };
    }

    private static HashSet<string> KanjiReadingForms(string readings)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in readings.Split(' '))
        {
            var parts = r.Split('.');
            string stem = parts[0], okuri = parts.Length > 1 ? parts[1] : "";
            forms.Add(stem);
            forms.Add(stem + okuri);
            for (var len = 1; len < okuri.Length; len++) forms.Add(stem + okuri[..len]);
            var row = okuri.Length == 0 ? -1 : URowKana.IndexOf(okuri[^1]);
            if (row >= 0) forms.Add(stem + okuri[..^1] + IRowKana[row]);
        }
        foreach (var f in forms.ToList()) forms.UnionWith(RendakuForms(f));
        foreach (var f in forms.ToList())
            if (f.Length > 0 && SokuonKana.Contains(f[^1])) forms.Add(f[..^1] + "っ");
        return forms;
    }

    /// <summary>A reading with its first kana voiced (か が, は ば ぱ, ち ぢ じ).</summary>
    private static IEnumerable<string> RendakuForms(string reading)
    {
        if (reading.Length == 0) yield break;
        var (first, rest) = (reading[0], reading[1..]);
        if (DakutenKana.Contains(first)) yield return (char)(first + 1) + rest;
        if (HandakutenKana.Contains(first)) yield return (char)(first + 2) + rest;
        if (first == 'ち') yield return "じ" + rest;
        if (first == 'つ') yield return "ず" + rest;
    }

    private static bool IsHan(string character) => char.ConvertToUtf32(character, 0) is
        (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x2FA1F);

    private sealed record Compound(IReadOnlyList<string> Characters, IReadOnlyList<(string Reading, IReadOnlyList<int?> Shares)> Readings);

    private sealed class Kanwa
    {
        private readonly IReadOnlyDictionary<string, string> readings, table;
        private readonly Dictionary<string, List<string>> byFirst = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Compound>> parsed = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, IReadOnlySet<string>> remainder = new(StringComparer.Ordinal);

        public Kanwa(IReadOnlyDictionary<string, string> readings, IReadOnlyDictionary<string, string> compounds, Func<string, IReadOnlySet<string>> kanjiReadings)
        {
            (this.readings, table) = (readings, compounds);
            foreach (var c in compounds.Keys)
            {
                var first = SplitCodePoints(c)[0];
                if (!byFirst.TryGetValue(first, out var group)) byFirst[first] = group = [];
                group.Add(c);
            }
            KanjiReadings = CreateKanjiReadings(readings, kanjiReadings);
        }

        public Func<string, IReadOnlySet<string>> KanjiReadings { get; }

        /// <summary>A kanji's forms without those that only start a longer one (明 あ of あ.かり); an ichidan stem stays (見 み of み.る).</summary>
        public IReadOnlySet<string> RemainderReadings(string ch) => remainder.GetOrAdd(ch, c =>
        {
            var forms = KanjiReadings(c);
            return forms.Where(f => forms.Contains(f + "る") || !forms.Any(o => o.Length > f.Length && o.StartsWith(f, StringComparison.Ordinal))).ToHashSet(StringComparer.Ordinal);
        });

        public bool Adds(string ch) => readings.ContainsKey(ch) || byFirst.ContainsKey(ch);

        public List<Compound> Compounds(IReadOnlyList<string> chars, int start)
        {
            List<Compound> compounds;
            lock (parsed)
                if (!parsed.TryGetValue(chars[start], out compounds!))
                    parsed[chars[start]] = compounds = (byFirst.TryGetValue(chars[start], out var names) ? names : [])
                        .Select(n => Parse(n, table[n])).ToList();
            return compounds.Where(c => c.Characters.Select((ch, i) => start + i < chars.Count && chars[start + i] == ch).All(x => x)).ToList();
        }

        private static Compound Parse(string compound, string readings)
        {
            var chars = SplitCodePoints(compound);
            return new Compound(chars, readings.Split(' ').SelectMany(r => RendakuForms(r).Prepend(r)).Select(r =>
            {
                var parts = r.Split('|');
                var start = 0;
                IReadOnlyList<int?> shares = parts.Length == 1
                    ? chars.Select((_, i) => i == 0 ? (int?)0 : null).ToList()
                    : parts.Select(p => (int?)((start += p.Length) - p.Length)).ToList();
                return (string.Concat(parts), shares);
            }).ToList());
        }
    }

    internal static string ToHiragana(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (text[i] is >= 'ァ' and <= 'ヶ')
                return string.Create(text.Length, text, static (dst, src) =>
                {
                    for (var k = 0; k < src.Length; k++) dst[k] = src[k] is >= 'ァ' and <= 'ヶ' ? (char)(src[k] - 0x60) : src[k];
                });
        return text;
    }

    private static List<string> SplitCodePoints(string text)
    {
        var list = new List<string>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var len = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            list.Add(text.Substring(i, len));
            if (len == 2) i++;
        }
        return list;
    }

    private static bool StartsWithAt(string text, string search, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        return text.Length - pos >= search.Length && string.CompareOrdinal(text, pos, search, 0, search.Length) == 0;
    }

    private static string Substring(string text, int start, int? end = null)
    {
        int a = Math.Clamp(start, 0, text.Length), b = Math.Clamp(end ?? text.Length, 0, text.Length);
        return a > b ? text[b..a] : text[a..b];
    }

    private static string Slice(string text, int start, int? end)
    {
        int a = Math.Clamp(start, 0, text.Length), b = Math.Clamp(end ?? text.Length, 0, text.Length);
        return a >= b ? "" : text[a..b];
    }
}
