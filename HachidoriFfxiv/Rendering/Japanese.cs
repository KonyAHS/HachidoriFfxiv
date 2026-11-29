using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Rendering;

public static class Japanese
{
    public static bool IsKana(int cp) => cp is >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F;

    public static bool IsKanji(int cp) => cp is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0x20000 and <= 0x2FA1F
        or 0x3005 or 0x3006 or 0x3007 or 0x303B;

    /// <summary>Text worth scanning: kana, kanji, full-width letters/digits and the iteration mark.</summary>
    public static bool IsJapanese(int cp) => IsKana(cp) || IsKanji(cp) || cp is >= 0xFF10 and <= 0xFF5A;

    public static int CodePointAt(string text, int index) =>
        char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? char.ConvertToUtf32(text[index], text[index + 1]) : text[index];

    private static string ToHiragana(string text)
    {
        var hasKatakana = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is >= 'ァ' and <= 'ヶ')
            {
                hasKatakana = true;
                break;
            }
        }
        if (!hasKatakana)
            return text;
        return string.Create(text.Length, text, static (dst, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                dst[i] = c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c;
            }
        });
    }

    /// <summary>Yomitan's distributeFurigana: ruby only over the kanji runs of a headword.</summary>
    public static IReadOnlyList<FuriganaSegment> DistributeFurigana(string expression, string reading)
    {
        if (string.IsNullOrEmpty(reading) || reading == expression)
            return [new FuriganaSegment(expression, string.Empty)];

        var groups = new List<(bool Kana, string Text, string? Hiragana)>(4);
        var start = 0;
        var currentKana = false;
        var anyNonKana = false;
        for (var i = 0; i < expression.Length;)
        {
            var cp = CodePointAt(expression, i);
            var len = cp > 0xFFFF ? 2 : 1;
            var kana = IsKana(cp);
            if (!kana) anyNonKana = true;
            if (i == 0)
            {
                currentKana = kana;
            }
            else if (kana != currentKana)
            {
                var sub = expression.Substring(start, i - start);
                groups.Add((currentKana, sub, currentKana ? ToHiragana(sub) : null));
                start = i;
                currentKana = kana;
            }
            i += len;
        }
        if (start < expression.Length)
        {
            var sub = start == 0 ? expression : expression.Substring(start);
            groups.Add((currentKana, sub, currentKana ? ToHiragana(sub) : null));
        }

        if (!anyNonKana)
            return [new FuriganaSegment(expression, string.Empty)];

        // Single non-kana group (e.g. pure kanji compound "冒険者"): no regex/matching needed!
        if (groups.Count == 1)
            return [new FuriganaSegment(expression, reading)];

        var readingHira = ToHiragana(reading);
        Span<(int Start, int Length)> captures = groups.Count <= 16
            ? stackalloc (int, int)[groups.Count]
            : new (int, int)[groups.Count];

        if (!MatchFuriganaGroups(groups, 0, readingHira, 0, captures))
            return [new FuriganaSegment(expression, reading)];

        var result = new List<FuriganaSegment>(groups.Count);
        for (var g = 0; g < groups.Count; g++)
        {
            var grp = groups[g];
            if (grp.Kana)
            {
                result.Add(new FuriganaSegment(grp.Text, string.Empty));
            }
            else
            {
                var (capStart, capLen) = captures[g];
                result.Add(new FuriganaSegment(grp.Text, reading.Substring(capStart, capLen)));
            }
        }
        return result;
    }

    // Exact non-greedy (.+?) matcher matching ^...$ over kana literals and non-kana captures.
    private static bool MatchFuriganaGroups(
        List<(bool Kana, string Text, string? Hiragana)> groups,
        int groupIdx,
        string readingHira,
        int readPos,
        Span<(int Start, int Length)> captures)
    {
        if (groupIdx == groups.Count)
            return readPos == readingHira.Length;

        var grp = groups[groupIdx];
        if (grp.Kana)
        {
            var lit = grp.Hiragana!;
            if (readPos + lit.Length > readingHira.Length
                || string.CompareOrdinal(readingHira, readPos, lit, 0, lit.Length) != 0)
                return false;
            return MatchFuriganaGroups(groups, groupIdx + 1, readingHira, readPos + lit.Length, captures);
        }

        // Last group is non-kana: must consume all remaining characters (at least 1).
        if (groupIdx == groups.Count - 1)
        {
            var rem = readingHira.Length - readPos;
            if (rem < 1) return false;
            captures[groupIdx] = (readPos, rem);
            return true;
        }

        // Non-greedy: try shortest match (>= 1 char) first, jumping directly to next kana literal occurrences.
        var nextLit = groups[groupIdx + 1].Hiragana!;
        var searchFrom = readPos + 1;
        while (searchFrom + nextLit.Length <= readingHira.Length)
        {
            var idx = readingHira.IndexOf(nextLit, searchFrom, StringComparison.Ordinal);
            if (idx < 0)
                return false;
            captures[groupIdx] = (readPos, idx - readPos);
            if (MatchFuriganaGroups(groups, groupIdx + 2, readingHira, idx + nextLit.Length, captures))
                return true;
            searchFrom = idx + 1;
        }
        return false;
    }

    private const string SmallKana = "ぁぃぅぇぉゃゅょゎゕゖァィゥェォャュョヮヵヶ";

    /// <summary>Splits a reading into morae (small kana join the previous mora).</summary>
    public static List<string> Morae(string reading)
    {
        var morae = new List<string>();
        foreach (var c in reading)
        {
            if (morae.Count > 0 && SmallKana.Contains(c))
                morae[^1] += c;
            else
                morae.Add(c.ToString());
        }

        return morae;
    }

    /// <summary>Yomitan's isMoraPitchHigh for a downstep number or an H/L pattern.</summary>
    public static bool IsMoraHigh(int moraIndex, PitchInfo pitch)
    {
        if (!string.IsNullOrEmpty(pitch.Pattern))
            return moraIndex < pitch.Pattern.Length && pitch.Pattern[moraIndex] == 'H';
        return pitch.Position switch
        {
            0 => moraIndex > 0,
            1 => moraIndex < 1,
            _ => moraIndex > 0 && moraIndex < pitch.Position,
        };
    }

    public static string DownstepLabel(PitchInfo pitch)
    {
        if (string.IsNullOrEmpty(pitch.Pattern))
            return pitch.Position.ToString();
        var downsteps = new List<int>();
        for (var i = 1; i < pitch.Pattern.Length; i++)
        {
            if (pitch.Pattern[i - 1] == 'H' && pitch.Pattern[i] == 'L')
                downsteps.Add(i);
        }

        if (downsteps.Count == 0)
            downsteps.Add(pitch.Pattern.StartsWith('L') ? 0 : -1);
        return string.Join(",", downsteps);
    }

    /// <summary>Strips characters that never start a word and joins wrapped lines.</summary>
    public static string NormaliseGameText(string text, bool joinLines)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("­", string.Empty);
        if (joinLines)
        {
            // Japanese wraps without spaces; keep breaks only where the game left an empty line.
            var parts = text.Split("\n\n");
            text = string.Join("\n", parts.Select(p => p.Replace("\n", string.Empty)));
        }

        return text.Trim();
    }
}
