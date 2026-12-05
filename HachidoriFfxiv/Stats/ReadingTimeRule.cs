using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Stats;

/// <summary>Rubi / LearnFromGames adaptive reading-time rule, skip-mode filter, ecosystem char count, logical day turnover, and goal stepping.</summary>
public static class ReadingTimeRule
{
    private const int PaceUnitShift = 6, PaceMinChars = 5;
    public const int PaceStart = 18_750, PaceMin = 32, PaceMax = 0xFFFF, SkimChars = 12, SkimLines = 3;
    private const long CapFloorUs = 2_000_000L, CapCeilingUs = 300_000_000L, CapPerUnitUs = 160L, PaceMinGapUs = 1_000_000L;
    public const long SkimGapUs = 1_000_000L;

    public static readonly int[] MinuteGoalSteps = [0, 15, 30, 45, 60, 90, 120, 150, 180, 240, 300, 360, 480];
    public static readonly int[] CardGoalSteps = [0, 1, 2, 3, 5, 10, 15, 20, 25, 30, 40, 50];
    public static readonly int[] CharGoalSteps = [0, 500, 1_000, 2_000, 3_000, 4_000, 5_000, 7_500, 10_000, 15_000, 20_000, 25_000, 30_000, 40_000, 50_000, 75_000, 100_000];

    public static int StepValue(int[] steps, int current, bool up)
    {
        if (up) { foreach (var s in steps) if (s > current) return s; return steps[^1]; }
        for (var i = steps.Length - 1; i >= 0; i--) if (steps[i] < current) return steps[i];
        return steps[0];
    }

    public static int CountEcosystemChars(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp < 0x80 ? cp is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
                : Japanese.IsKanji(cp) || Japanese.IsKana(cp) || cp is 0x3005 or 0x3007 or (>= 0x3031 and <= 0x3035) or (>= 0x3038 and <= 0x303C)
                    or 0x3099 or 0x309A or (>= 0x309D and <= 0x309F) or (>= 0x30FC and <= 0x30FF)
                    or (>= 0xFF10 and <= 0xFF19) or (>= 0xFF21 and <= 0xFF3A) or (>= 0xFF41 and <= 0xFF5A))
                count++;
        }
        return count;
    }

    public static DateTime LogicalDate(DateTime utcTime, int dayStartHour)
    {
        var local = utcTime.Kind == DateTimeKind.Local ? utcTime : utcTime.ToLocalTime();
        var shift = Math.Clamp(dayStartHour, 0, 12);
        return shift > 0 ? local.AddHours(-shift).Date : local.Date;
    }

    public static (long CreditUs, int NextPace) AdaptiveCredit(long gapUs, int chars, int pace)
    {
        if (gapUs <= 0) return (0, pace);
        long gap = Math.Min(gapUs, 0xFFFF_FFFFL), expect = (long)(pace == 0 ? PaceStart : pace) * Math.Max(0, chars);
        var cap = Math.Max(expect >= CapCeilingUs / CapPerUnitUs ? CapCeilingUs : expect * CapPerUnitUs, CapFloorUs);
        var p = pace == 0 ? PaceStart : pace;
        var after = chars >= PaceMinChars && gap >= PaceMinGapUs && gap <= CapCeilingUs
            ? Math.Clamp((gap >> PaceUnitShift) > expect ? p + 3 * (p >> 5) : p - (p >> 5), PaceMin, PaceMax) : pace;
        return (Math.Min(gap, cap), after);
    }

    internal struct SkimTracker
    {
        private int consecutive;
        private bool skipping;
        public void Reset() { consecutive = 0; skipping = false; }
        public bool Check(long creditUs, int chars)
        {
            if (creditUs <= 0 || creditUs >= SkimGapUs) { Reset(); return false; }
            if (skipping) return true;
            if (chars >= SkimChars && ++consecutive >= SkimLines) { skipping = true; return true; }
            return false;
        }
    }

    public static HashSet<int> DetectSkippedIndices(IReadOnlyList<(long CreditUs, int Chars)> lines)
    {
        var skipped = new HashSet<int>();
        var run = new List<int>(SkimLines);
        var skipping = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var (credit, chars) = lines[i];
            if (credit == 0 || credit >= SkimGapUs) { run.Clear(); skipping = false; }
            else if (skipping) skipped.Add(i);
            else if (chars >= SkimChars) { run.Add(i); if (run.Count == SkimLines) { skipped.UnionWith(run); run.Clear(); skipping = true; } }
        }
        return skipped;
    }

    public static (double[] Seconds, bool[] Skipped) CreditSequence(IReadOnlyList<(double UnixSeconds, int Chars, string GameId)> lines)
    {
        int n = lines.Count;
        var credits = new (long CreditUs, int Chars)[n];
        var paces = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            var cur = lines[i]; long us = 0;
            if (i + 1 < n && string.Equals(lines[i + 1].GameId, cur.GameId, StringComparison.Ordinal) && lines[i + 1].UnixSeconds > cur.UnixSeconds)
            {
                paces.TryGetValue(cur.GameId, out var pace);
                (us, paces[cur.GameId]) = AdaptiveCredit((long)Math.Round((lines[i + 1].UnixSeconds - cur.UnixSeconds) * 1_000_000.0), cur.Chars, pace);
            }
            credits[i] = (us, cur.Chars);
        }
        var skippedSet = DetectSkippedIndices(credits);
        var seconds = new double[n]; var skipped = new bool[n];
        for (var i = 0; i < n; i++) if (skippedSet.Contains(i)) skipped[i] = true; else seconds[i] = credits[i].CreditUs / 1_000_000.0;
        return (seconds, skipped);
    }

    public static string FormatChange(double current, double previous, string priorLabel) =>
        previous <= 0 ? (current <= 0 ? "" : $"New vs {priorLabel}")
        : (int)Math.Round(100.0 * (current - previous) / previous) is var pct && pct == 0 ? $"Same as {priorLabel}" : $"{(pct > 0 ? "+" : "")}{pct}% vs {priorLabel}";
}
