namespace HachidoriFfxiv.Stats;

public sealed record FfxivStoryArc(uint GenreId, string PatchLabel, string Name, string JapaneseName, long EstimatedMsqChars, int QuestCount, bool IsPostPatch);
public sealed record StoryArcProgressItem(FfxivStoryArc Arc, long CumulativeStart, long CumulativeEnd, long EarnedChars, double PercentComplete, bool Completed, bool Active);
public sealed record MsqQuestEntry(uint RowId, string ExpansionId, string ExpansionShortCode, string JapaneseName, string EnglishName, string GenreName, int QuestChars, long CumulativeBeforeChars, long ExpansionBeforeChars, uint GenreId = 0, string GenreEnglishName = "");
public sealed record MsqLivePosition(MsqQuestEntry Quest, bool IsAccepted, bool AllCompleted, int CompletedQuests, int TotalQuests, long PositionChars);

public sealed record FfxivExpansion(string Id, string ShortCode, string Name, string JapaneseName, long EstimatedMsqChars, long EstimatedAllQuestsChars, int EstimatedMsqLines, uint AccentRgba, IReadOnlyList<FfxivStoryArc>? Arcs = null)
{
    public IReadOnlyList<FfxivStoryArc> EffectiveArcs => Arcs ?? [];
    public long BaseMsqChars => EffectiveArcs.Count > 0 ? EffectiveArcs.Where(a => !a.IsPostPatch).Sum(a => a.EstimatedMsqChars) : EstimatedMsqChars;
    public long PatchMsqChars => EffectiveArcs.Where(a => a.IsPostPatch).Sum(a => a.EstimatedMsqChars);
    public int TotalQuestCount => EffectiveArcs.Sum(a => a.QuestCount);
}

public sealed record ExpansionProgressItem(FfxivExpansion Expansion, long CumulativeStart, long CumulativeEnd, long EarnedChars, double PercentComplete, bool Completed, bool Active, IReadOnlyList<StoryArcProgressItem>? Arcs = null)
{
    public IReadOnlyList<StoryArcProgressItem> EffectiveArcs => Arcs ?? [];
}

public sealed record ExpansionJourneySummary(long TotalMsqChars, FfxivExpansion? FocusExpansion, long FocusTargetChars, long FocusCurrentChars, double FocusPercent, double? EstimatedHoursRemaining, double? EstimatedDaysAtGoal, IReadOnlyList<ExpansionProgressItem> Expansions, bool UsesLiveMsqPosition = false, StoryArcProgressItem? ActiveArc = null, string? ActiveExpansionId = null);

public static class ExpansionEstimates
{
    public const string AllMsqId = "all", CurrentExpansionId = "current";

    internal static readonly IReadOnlyList<FfxivExpansion> Baseline =
    [
        new("arr", "2.x", "A Realm Reborn", "新生エオルゼア", 356_000, 2_298_000, 10_380, 0xFF56B8F5, [new(1, "2.0", "Seventh Umbral Era", "新生エオルゼア", 240_000, 215, false), new(2, "2.1–2.55", "Seventh Astral Era", "第七星暦ストーリー", 116_000, 80, true)]),
        new("hw", "3.x", "Heavensward", "蒼天のイシュガルド", 174_000, 1_055_000, 4_690, 0xFFFAAD5A, [new(3, "3.0", "Heavensward", "蒼天のイシュガルド", 96_000, 94, false), new(4, "3.1–3.3", "Dragonsong War", "竜詩戦争 完結編", 44_000, 25, true), new(5, "3.4–3.56", "Post-Dragonsong War", "竜詩戦争 戦後編", 34_000, 19, true)]),
        new("sb", "4.x", "Stormblood", "紅蓮のリベレーター", 247_000, 1_205_000, 6_720, 0xFF6B6AE8, [new(6, "4.0", "Stormblood", "紅蓮のリベレーター", 169_000, 122, false), new(7, "4.1–4.56", "Post-Ala Mhigan Liberation", "解放戦争 戦後編", 78_000, 40, true)]),
        new("shb", "5.x", "Shadowbringers", "漆黒のヴィランズ", 310_000, 1_131_000, 8_620, 0xFFEB89A6, [new(8, "5.0", "Shadowbringers", "漆黒のヴィランズ", 177_000, 106, false), new(9, "5.1–5.3", "The Voyage Home", "暁の帰還編", 81_000, 32, true), new(10, "5.4–5.55", "Dark Reprise", "終末の序曲編", 52_000, 19, true)]),
        new("ew", "6.x", "Endwalker", "暁月のフィナーレ", 380_000, 1_389_000, 10_800, 0xFFF2C85B, [new(11, "6.0", "Endwalker", "暁月のフィナーレ", 282_000, 108, false), new(12, "6.1–6.55", "Newfound Adventure", "新たなる冒険編", 98_000, 47, true)]),
        new("dt", "7.x", "Dawntrail", "黄金のレガシー", 345_000, 1_122_000, 10_320, 0xFF68D698, [new(13, "7.0", "Dawntrail", "黄金のレガシー", 243_000, 100, false), new(14, "7.1–7.3", "The New Dawn", "黄金のレガシー 完結編", 77_000, 25, true), new(15, "7.4–7.x", "Winter's Prelude", "ウィンタラーの策動編", 25_000, 18, true)]),
    ];

    private static volatile IReadOnlyList<FfxivExpansion> current = Baseline;
    private static int catalogVersion;

    public static IReadOnlyList<FfxivExpansion> All => current;
    public static int Version => Volatile.Read(ref catalogVersion);
    public static long TotalMsqChars => current.Sum(e => e.EstimatedMsqChars);

    public static void ApplyLiveExpansions(IReadOnlyList<FfxivExpansion> liveExpansions)
    {
        if (liveExpansions.Count == 0) { current = Baseline; Interlocked.Increment(ref catalogVersion); return; }
        var (byId, seen, merged) = (liveExpansions.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<FfxivExpansion>(Math.Max(Baseline.Count, liveExpansions.Count)));
        foreach (var b in Baseline)
        {
            seen.Add(b.Id);
            merged.Add(byId.TryGetValue(b.Id, out var live) ? b with { EstimatedMsqChars = live.EstimatedMsqChars, EstimatedMsqLines = live.EstimatedMsqLines > 0 ? live.EstimatedMsqLines : b.EstimatedMsqLines, Arcs = live.EffectiveArcs.Count > 0 ? live.EffectiveArcs : b.Arcs } : b);
        }
        foreach (var live in liveExpansions) if (seen.Add(live.Id)) merged.Add(live);
        current = merged;
        Interlocked.Increment(ref catalogVersion);
    }

    public static void RegisterExtraExpansions(IReadOnlyList<FfxivExpansion> extra) => ApplyLiveExpansions(extra.Where(e => !Baseline.Any(b => b.Id.Equals(e.Id, StringComparison.OrdinalIgnoreCase))).ToList());
    public static FfxivExpansion? FindById(string? id) => string.IsNullOrWhiteSpace(id) ? null : current.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static long CumulativeBefore(string expansionId)
    {
        long sum = 0;
        foreach (var exp in current) { if (exp.Id.Equals(expansionId, StringComparison.OrdinalIgnoreCase)) return sum; sum += exp.EstimatedMsqChars; }
        return 0;
    }

    public static ExpansionJourneySummary Compute(long lifetimeJapaneseChars, string? focusExpansionId, long startingOffsetChars, double charsPerHour, int dailyCharGoal, long? liveMsqPositionChars = null)
    {
        var expansions = current;
        long totalMsq = expansions.Sum(e => e.EstimatedMsqChars), safeChars = Math.Max(0L, lifetimeJapaneseChars), safeOffset = Math.Max(0L, startingOffsetChars), cursor = 0;
        var usesLive = liveMsqPositionChars is >= 0;
        var effective = usesLive ? Math.Clamp(liveMsqPositionChars!.Value, 0L, totalMsq) : safeChars + safeOffset;
        var items = new List<ExpansionProgressItem>(expansions.Count);
        bool foundActiveExp = false, foundActiveArc = false;
        StoryArcProgressItem? activeArc = null;
        string? activeExpansionId = null;

        foreach (var exp in expansions)
        {
            long start = cursor, end = cursor + exp.EstimatedMsqChars, len = Math.Max(0L, end - start), earned = Math.Clamp(effective - start, 0L, len);
            double pct = len > 0 ? 100.0 * earned / len : 0.0;
            bool completed = len > 0 && effective >= end, active = !completed && !foundActiveExp;
            if (active) { foundActiveExp = true; activeExpansionId = exp.Id; }

            List<StoryArcProgressItem>? arcItems = null;
            if (exp.EffectiveArcs.Count > 0)
            {
                arcItems = new(exp.EffectiveArcs.Count);
                var arcCursor = start;
                for (var a = 0; a < exp.EffectiveArcs.Count; a++)
                {
                    var arc = exp.EffectiveArcs[a];
                    long arcEnd = a == exp.EffectiveArcs.Count - 1 ? end : Math.Min(end, arcCursor + arc.EstimatedMsqChars), arcLen = Math.Max(0L, arcEnd - arcCursor), arcEarned = Math.Clamp(effective - arcCursor, 0L, arcLen);
                    bool arcCompleted = effective >= arcEnd && arcLen > 0, arcActive = !arcCompleted && !foundActiveArc;
                    var arcItem = new StoryArcProgressItem(arc, arcCursor, arcEnd, arcEarned, arcLen > 0 ? 100.0 * arcEarned / arcLen : (completed ? 100.0 : 0.0), arcCompleted, arcActive);
                    if (arcActive) { foundActiveArc = true; activeArc = arcItem; }
                    arcItems.Add(arcItem); arcCursor = arcEnd;
                }
            }
            items.Add(new(exp, start, end, earned, pct, completed, active, arcItems));
            cursor = end;
        }

        activeExpansionId ??= items.Count > 0 ? items[^1].Expansion.Id : null;
        var focus = FindById(string.Equals(focusExpansionId, CurrentExpansionId, StringComparison.OrdinalIgnoreCase) ? activeExpansionId : focusExpansionId);
        long focusTarget = focus?.EstimatedMsqChars ?? totalMsq;
        long focusCurrent = focus is null ? Math.Min(effective, totalMsq)
            : items.First(x => x.Expansion.Id == focus.Id) is var fi && (usesLive || safeOffset > 0 || safeChars >= fi.CumulativeStart) ? fi.EarnedChars : Math.Min(safeChars, focus.EstimatedMsqChars);
        var remaining = Math.Max(0L, focusTarget - focusCurrent);
        return new(totalMsq, focus, focusTarget, focusCurrent, focusTarget > 0 ? Math.Clamp(100.0 * focusCurrent / focusTarget, 0.0, 100.0) : 0.0,
            remaining > 0 && charsPerHour >= 100 ? remaining / charsPerHour : null, remaining > 0 && dailyCharGoal > 0 ? (double)remaining / dailyCharGoal : null, items, usesLive, activeArc, activeExpansionId);
    }
}

/// <summary>Searchable chronological index of FFXIV MSQ quests resolving names to cumulative MSQ character offsets.</summary>
public sealed class MsqQuestIndex(IReadOnlyList<MsqQuestEntry> orderedQuests)
{
    private static readonly Dictionary<uint, string> BaselineGenreLabels = ExpansionEstimates.Baseline.SelectMany(e => e.EffectiveArcs).ToDictionary(a => a.GenreId, a => a.PatchLabel);

    public IReadOnlyList<MsqQuestEntry> Quests { get; } = orderedQuests;
    public long TotalMsqChars { get; } = orderedQuests.Sum(q => (long)q.QuestChars);
    public MsqQuestEntry? FindByRowId(uint rowId) => rowId == 0 ? null : Quests.FirstOrDefault(q => q.RowId == rowId);
    public MsqQuestEntry? FindBest(string? query) => Search(query, 1).FirstOrDefault();

    public IReadOnlyList<MsqQuestEntry> Search(string? query, int maxResults = 8)
    {
        var needle = Normalize(query);
        if (needle.Length == 0 || Quests.Count == 0) return [];
        return Quests.Select((q, i) => (Score: ScoreMatch(q, needle), Index: i, Entry: q)).Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Index).Take(maxResults).Select(x => x.Entry).ToList();
    }

    public static long ComputeStartingOffset(MsqQuestEntry quest, long alreadyTrackedChars) => Math.Max(0L, quest.CumulativeBeforeChars - Math.Max(0L, alreadyTrackedChars));
    public static string ExpansionIdFromIndex(uint expansionIndex) => expansionIndex < ExpansionEstimates.Baseline.Count ? ExpansionEstimates.Baseline[(int)expansionIndex].Id : $"ex{expansionIndex}";
    public static string ExpansionShortCodeFromIndex(uint expansionIndex) => expansionIndex < ExpansionEstimates.Baseline.Count ? ExpansionEstimates.Baseline[(int)expansionIndex].ShortCode : $"{expansionIndex + 2}.x";
    public static string PatchLabelForGenre(uint genreId, uint expansionIndex, bool isFirstGenreInExpansion) => BaselineGenreLabels.TryGetValue(genreId, out var label) ? label : isFirstGenreInExpansion ? $"{expansionIndex + 2}.0" : $"{expansionIndex + 2}.x";
    public static bool IsMsqGenre(uint genreId, string? jaCategory, string? enCategory = null) => genreId is not (0 or 79 or 80 or 81) && ((!string.IsNullOrEmpty(jaCategory) && jaCategory.Contains("メインクエスト", StringComparison.Ordinal)) || (!string.IsNullOrEmpty(enCategory) && enCategory.Contains("Main Scenario", StringComparison.OrdinalIgnoreCase)));

    private static int ScoreMatch(MsqQuestEntry q, string needle)
    {
        static int Score(string text, string n, int starts, int contains) => text.Length == 0 ? 0 : text.Equals(n, StringComparison.OrdinalIgnoreCase) ? 100 : text.StartsWith(n, StringComparison.OrdinalIgnoreCase) ? starts : text.Contains(n, StringComparison.OrdinalIgnoreCase) ? contains : 0;
        return Math.Max(Score(Normalize(q.JapaneseName), needle, 75, 50), Score(Normalize(q.EnglishName), needle, 70, 45));
    }

    private static string Normalize(string? text) => string.IsNullOrWhiteSpace(text) ? "" : text.Trim().Replace('　', ' ');
}
