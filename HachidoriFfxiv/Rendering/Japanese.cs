using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Rendering;

public static class Japanese
{
    private const string SmallKana = "ぁぃぅぇぉゃゅょゎゕゖァィゥェォャュョヮヵヶ";

    public static bool IsKana(int cp) => cp is >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F;
    public static bool IsKanji(int cp) => cp is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0x20000 and <= 0x2FA1F or 0x3005 or 0x3006 or 0x3007 or 0x303B;
    public static bool IsJapanese(int cp) => IsKana(cp) || IsKanji(cp) || cp is >= 0xFF10 and <= 0xFF5A;

    public static int CodePointAt(string text, int index) =>
        char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? char.ConvertToUtf32(text[index], text[index + 1]) : text[index];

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

    public static IReadOnlyList<FuriganaSegment> DistributeFurigana(string expression, string reading)
    {
        if (string.IsNullOrEmpty(reading) || reading == expression) return [new FuriganaSegment(expression, "")];
        var groups = new List<(bool Kana, string Text, string? Hiragana)>(4);
        int start = 0;
        bool currentKana = false, anyNonKana = false;
        for (var i = 0; i < expression.Length;)
        {
            var cp = CodePointAt(expression, i);
            var kana = IsKana(cp);
            if (!kana) anyNonKana = true;
            if (i == 0) currentKana = kana;
            else if (kana != currentKana)
            {
                var sub = expression[start..i];
                groups.Add((currentKana, sub, currentKana ? ToHiragana(sub) : null));
                start = i; currentKana = kana;
            }
            i += cp > 0xFFFF ? 2 : 1;
        }
        if (start < expression.Length)
        {
            var sub = start == 0 ? expression : expression[start..];
            groups.Add((currentKana, sub, currentKana ? ToHiragana(sub) : null));
        }
        if (!anyNonKana) return [new FuriganaSegment(expression, "")];
        if (groups.Count == 1) return [new FuriganaSegment(expression, reading)];

        var readingHira = ToHiragana(reading);
        Span<(int Start, int Length)> captures = groups.Count <= 16 ? stackalloc (int, int)[groups.Count] : new (int, int)[groups.Count];
        if (!MatchFuriganaGroups(groups, 0, readingHira, 0, captures)) return [new FuriganaSegment(expression, reading)];

        var result = new List<FuriganaSegment>(groups.Count);
        for (var g = 0; g < groups.Count; g++)
            result.Add(groups[g].Kana
                ? new FuriganaSegment(groups[g].Text, "")
                : new FuriganaSegment(groups[g].Text, reading.Substring(captures[g].Start, captures[g].Length)));
        return result;
    }

    private static bool MatchFuriganaGroups(List<(bool Kana, string Text, string? Hiragana)> groups, int idx, string hira, int pos, Span<(int Start, int Length)> captures)
    {
        if (idx == groups.Count) return pos == hira.Length;
        var grp = groups[idx];
        if (grp.Kana)
        {
            var lit = grp.Hiragana!;
            return pos + lit.Length <= hira.Length && string.CompareOrdinal(hira, pos, lit, 0, lit.Length) == 0
                && MatchFuriganaGroups(groups, idx + 1, hira, pos + lit.Length, captures);
        }
        if (idx == groups.Count - 1)
        {
            var rem = hira.Length - pos;
            if (rem < 1) return false;
            captures[idx] = (pos, rem);
            return true;
        }
        var nextLit = groups[idx + 1].Hiragana!;
        for (var from = pos + 1; from + nextLit.Length <= hira.Length;)
        {
            var found = hira.IndexOf(nextLit, from, StringComparison.Ordinal);
            if (found < 0) return false;
            captures[idx] = (pos, found - pos);
            if (MatchFuriganaGroups(groups, idx + 2, hira, found + nextLit.Length, captures)) return true;
            from = found + 1;
        }
        return false;
    }

    public static List<string> Morae(string reading)
    {
        var morae = new List<string>();
        foreach (var c in reading)
            if (morae.Count > 0 && SmallKana.Contains(c)) morae[^1] += c;
            else morae.Add(c.ToString());
        return morae;
    }

    public static bool IsMoraHigh(int moraIndex, PitchInfo pitch) =>
        !string.IsNullOrEmpty(pitch.Pattern)
            ? moraIndex < pitch.Pattern.Length && pitch.Pattern[moraIndex] == 'H'
            : pitch.Position switch { 0 => moraIndex > 0, 1 => moraIndex < 1, _ => moraIndex > 0 && moraIndex < pitch.Position };

    public static string DownstepLabel(PitchInfo pitch)
    {
        if (string.IsNullOrEmpty(pitch.Pattern)) return pitch.Position.ToString();
        var ds = new List<int>();
        for (var i = 1; i < pitch.Pattern.Length; i++)
            if (pitch.Pattern[i - 1] == 'H' && pitch.Pattern[i] == 'L') ds.Add(i);
        if (ds.Count == 0) ds.Add(pitch.Pattern.StartsWith('L') ? 0 : -1);
        return string.Join(",", ds);
    }

    public static string NormaliseGameText(string text, bool joinLines)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\u00AD", "");
        if (joinLines) text = string.Join("\n", text.Split("\n\n").Select(p => p.Replace("\n", "")));
        return text.Trim();
    }

    /// <summary>Strips single line wraps while keeping paragraph breaks (\n\n) as <paramref name="paragraphSeparator"/>, returning collapsed text and a char-to-source index map.</summary>
    public static (string Collapsed, int[] ToSource) CollapseSingleWraps(string text, char paragraphSeparator)
    {
        var sb = new StringBuilder(text.Length);
        var toSource = new int[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n')
            {
                var next = i + 1 + (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 1 : 0);
                if (next < text.Length && text[next] is '\r' or '\n')
                {
                    toSource[sb.Length] = i; sb.Append(paragraphSeparator);
                    while (next < text.Length && text[next] is '\r' or '\n') next++;
                }
                i = next - 1;
                continue;
            }
            toSource[sb.Length] = i; sb.Append(c);
        }
        return (sb.ToString(), toSource);
    }
}
