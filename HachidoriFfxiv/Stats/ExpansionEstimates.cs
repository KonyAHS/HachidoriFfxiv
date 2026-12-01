using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HachidoriFfxiv.Stats;

/// <summary>
/// A single MSQ story arc within an expansion — either the base release (X.0) or a post-patch
/// storyline (e.g. 3.1–3.3 Dragonsong War, 3.4–3.56 Post-Dragonsong War).
/// </summary>
public sealed record FfxivStoryArc(
    uint GenreId,
    string PatchLabel,
    string Name,
    string JapaneseName,
    long EstimatedMsqChars,
    int QuestCount,
    bool IsPostPatch);

/// <summary>Progress within one story arc (base expansion or post-patch arc).</summary>
public sealed record StoryArcProgressItem(
    FfxivStoryArc Arc,
    long CumulativeStart,
    long CumulativeEnd,
    long EarnedChars,
    double PercentComplete,
    bool Completed,
    bool Active);

/// <summary>
/// Estimated Japanese dialogue character volume for a single FFXIV expansion (including its post-patch arcs).
/// Counts are derived from FFXIV's Japanese MSQ quest dialogue scripts (kanji + kana) and refreshed
/// dynamically from the player's installed Lumina Excel sheets when running in-game.
/// </summary>
public sealed record FfxivExpansion(
    string Id,
    string ShortCode,
    string Name,
    string JapaneseName,
    long EstimatedMsqChars,
    long EstimatedAllQuestsChars,
    int EstimatedMsqLines,
    uint AccentRgba,
    IReadOnlyList<FfxivStoryArc>? Arcs = null)
{
    public IReadOnlyList<FfxivStoryArc> EffectiveArcs => Arcs ?? [];
    public long BaseMsqChars => EffectiveArcs.Count > 0 ? EffectiveArcs.Where(a => !a.IsPostPatch).Sum(a => a.EstimatedMsqChars) : EstimatedMsqChars;
    public long PatchMsqChars => EffectiveArcs.Where(a => a.IsPostPatch).Sum(a => a.EstimatedMsqChars);
    public int TotalQuestCount => EffectiveArcs.Sum(a => a.QuestCount);
}

public sealed record ExpansionProgressItem(
    FfxivExpansion Expansion,
    long CumulativeStart,
    long CumulativeEnd,
    long EarnedChars,
    double PercentComplete,
    bool Completed,
    bool Active,
    IReadOnlyList<StoryArcProgressItem>? Arcs = null)
{
    public IReadOnlyList<StoryArcProgressItem> EffectiveArcs => Arcs ?? [];
}

public sealed record ExpansionJourneySummary(
    long TotalMsqChars,
    FfxivExpansion? FocusExpansion,
    long FocusTargetChars,
    long FocusCurrentChars,
    double FocusPercent,
    double? EstimatedHoursRemaining,
    double? EstimatedDaysAtGoal,
    IReadOnlyList<ExpansionProgressItem> Expansions,
    bool UsesLiveMsqPosition = false,
    StoryArcProgressItem? ActiveArc = null,
    string? ActiveExpansionId = null);

public static class ExpansionEstimates
{
    public const string AllMsqId = "all";
    public const string CurrentExpansionId = "current";

    /// <summary>
    /// Baseline FFXIV expansion Japanese MSQ dialogue estimates derived from Japanese quest script data
    /// (A Realm Reborn 2.0–2.55 through Dawntrail 7.0–7.x, including post-patch arcs and excluding removed 2.0 quests).
    /// Replaced automatically with exact live counts when <see cref="FfxivMsqResolver"/> finishes indexing
    /// the installed game sheets (including new patches and future 8.0+ expansions).
    /// </summary>
    private static readonly IReadOnlyList<FfxivExpansion> Baseline =
    [
        new("arr", "2.x", "A Realm Reborn", "新生エオルゼア",     356_000, 2_298_000, 10_380, 0xFF56B8F5,
        [
            new(1, "2.0",      "Seventh Umbral Era",         "新生エオルゼア",         240_000, 215, IsPostPatch: false),
            new(2, "2.1–2.55", "Seventh Astral Era",         "第七星暦ストーリー",     116_000,  80, IsPostPatch: true),
        ]),
        new("hw",  "3.x", "Heavensward",    "蒼天のイシュガルド", 174_000, 1_055_000, 4_690,  0xFFFAAD5A,
        [
            new(3, "3.0",      "Heavensward",                "蒼天のイシュガルド",      96_000,  94, IsPostPatch: false),
            new(4, "3.1–3.3",  "Dragonsong War",             "竜詩戦争 完結編",         44_000,  25, IsPostPatch: true),
            new(5, "3.4–3.56", "Post-Dragonsong War",        "竜詩戦争 戦後編",         34_000,  19, IsPostPatch: true),
        ]),
        new("sb",  "4.x", "Stormblood",     "紅蓮のリベレーター", 247_000, 1_205_000, 6_720,  0xFF6B6AE8,
        [
            new(6, "4.0",      "Stormblood",                 "紅蓮のリベレーター",     169_000, 122, IsPostPatch: false),
            new(7, "4.1–4.56", "Post-Ala Mhigan Liberation", "解放戦争 戦後編",         78_000,  40, IsPostPatch: true),
        ]),
        new("shb", "5.x", "Shadowbringers", "漆黒のヴィランズ",   310_000, 1_131_000, 8_620,  0xFFEB89A6,
        [
            new(8,  "5.0",      "Shadowbringers",            "漆黒のヴィランズ",       177_000, 106, IsPostPatch: false),
            new(9,  "5.1–5.3",  "The Voyage Home",           "暁の帰還編",              81_000,  32, IsPostPatch: true),
            new(10, "5.4–5.55", "Dark Reprise",              "終末の序曲編",            52_000,  19, IsPostPatch: true),
        ]),
        new("ew",  "6.x", "Endwalker",      "暁月のフィナーレ",   380_000, 1_389_000, 10_800, 0xFFF2C85B,
        [
            new(11, "6.0",      "Endwalker",                 "暁月のフィナーレ",       282_000, 108, IsPostPatch: false),
            new(12, "6.1–6.55", "Newfound Adventure",        "新たなる冒険編",          98_000,  47, IsPostPatch: true),
        ]),
        new("dt",  "7.x", "Dawntrail",      "黄金のレガシー",     345_000, 1_122_000, 10_320, 0xFF68D698,
        [
            new(13, "7.0",      "Dawntrail",                 "黄金のレガシー",         243_000, 100, IsPostPatch: false),
            new(14, "7.1–7.3",  "The New Dawn",              "黄金のレガシー 完結編",   77_000,  25, IsPostPatch: true),
            new(15, "7.4–7.x",  "Winter's Prelude",          "ウィンタラーの策動編",    25_000,  18, IsPostPatch: true),
        ]),
    ];

    private static volatile IReadOnlyList<FfxivExpansion> current = Baseline;
    private static int catalogVersion;

    public static IReadOnlyList<FfxivExpansion> All => current;

    public static int Version => Volatile.Read(ref catalogVersion);

    public static long TotalMsqChars => current.Sum(e => e.EstimatedMsqChars);

    /// <summary>
    /// Updates every expansion (2.x–7.x and any future 8.0+ expansions) with exact live character
    /// and patch-arc counts measured from the player's installed FFXIV Excel sheets.
    /// </summary>
    public static void ApplyLiveExpansions(IReadOnlyList<FfxivExpansion> liveExpansions)
    {
        if (liveExpansions.Count == 0)
        {
            current = Baseline;
            Interlocked.Increment(ref catalogVersion);
            return;
        }

        var byId = liveExpansions.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var merged = new List<FfxivExpansion>(Math.Max(Baseline.Count, liveExpansions.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var baseExp in Baseline)
        {
            seen.Add(baseExp.Id);
            if (byId.TryGetValue(baseExp.Id, out var live))
            {
                merged.Add(baseExp with
                {
                    EstimatedMsqChars = live.EstimatedMsqChars,
                    EstimatedMsqLines = live.EstimatedMsqLines > 0 ? live.EstimatedMsqLines : baseExp.EstimatedMsqLines,
                    Arcs = live.EffectiveArcs.Count > 0 ? live.EffectiveArcs : baseExp.Arcs,
                });
            }
            else
            {
                merged.Add(baseExp);
            }
        }

        foreach (var live in liveExpansions)
        {
            if (seen.Add(live.Id))
                merged.Add(live);
        }

        current = merged;
        Interlocked.Increment(ref catalogVersion);
    }

    /// <summary>
    /// Appends future expansions (8.0+) discovered from the player's installed FFXIV Excel sheets
    /// while preserving the baseline ARR–Dawntrail entries.
    /// </summary>
    public static void RegisterExtraExpansions(IReadOnlyList<FfxivExpansion> extraExpansions)
    {
        if (extraExpansions.Count == 0)
        {
            current = Baseline;
            Interlocked.Increment(ref catalogVersion);
            return;
        }

        var merged = new List<FfxivExpansion>(Baseline.Count + extraExpansions.Count);
        merged.AddRange(Baseline);
        var existingIds = new HashSet<string>(Baseline.Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var exp in extraExpansions)
        {
            if (existingIds.Add(exp.Id))
                merged.Add(exp);
        }
        current = merged;
        Interlocked.Increment(ref catalogVersion);
    }

    public static FfxivExpansion? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        var list = current;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return list[i];
        }
        return null;
    }

    /// <summary>Cumulative MSQ characters completed before the given expansion starts.</summary>
    public static long CumulativeBefore(string expansionId)
    {
        long sum = 0;
        foreach (var exp in current)
        {
            if (string.Equals(exp.Id, expansionId, StringComparison.OrdinalIgnoreCase))
                return sum;
            sum += exp.EstimatedMsqChars;
        }
        return 0;
    }

    public static ExpansionJourneySummary Compute(
        long lifetimeJapaneseChars,
        string? focusExpansionId,
        long startingOffsetChars,
        double charsPerHour,
        int dailyCharGoal,
        long? liveMsqPositionChars = null)
    {
        var expansions = current;
        var totalMsq = expansions.Sum(e => e.EstimatedMsqChars);
        var safeChars = Math.Max(0L, lifetimeJapaneseChars);
        var safeOffset = Math.Max(0L, startingOffsetChars);
        var usesLive = liveMsqPositionChars is { } livePos && livePos >= 0;
        var effective = usesLive
            ? Math.Clamp(liveMsqPositionChars!.Value, 0L, totalMsq)
            : safeChars + safeOffset;

        var items = new List<ExpansionProgressItem>(expansions.Count);
        long cursor = 0;
        var foundActiveExp = false;
        var foundActiveArc = false;
        StoryArcProgressItem? activeArc = null;
        string? activeExpansionId = null;

        for (var i = 0; i < expansions.Count; i++)
        {
            var exp = expansions[i];
            var start = cursor;
            var end = cursor + exp.EstimatedMsqChars;
            var earned = Math.Clamp(effective - start, 0L, exp.EstimatedMsqChars);
            var pct = exp.EstimatedMsqChars > 0 ? 100.0 * earned / exp.EstimatedMsqChars : 0.0;
            var completed = effective >= end;
            var active = !completed && !foundActiveExp;
            if (active)
            {
                foundActiveExp = true;
                activeExpansionId = exp.Id;
            }

            List<StoryArcProgressItem>? arcItems = null;
            if (exp.EffectiveArcs.Count > 0)
            {
                arcItems = new List<StoryArcProgressItem>(exp.EffectiveArcs.Count);
                var arcCursor = start;
                for (var a = 0; a < exp.EffectiveArcs.Count; a++)
                {
                    var arc = exp.EffectiveArcs[a];
                    var arcStart = arcCursor;
                    var arcEnd = a == exp.EffectiveArcs.Count - 1
                        ? end
                        : Math.Min(end, arcCursor + arc.EstimatedMsqChars);
                    var arcLen = Math.Max(0L, arcEnd - arcStart);
                    var arcEarned = Math.Clamp(effective - arcStart, 0L, arcLen);
                    var arcPct = arcLen > 0 ? 100.0 * arcEarned / arcLen : (completed ? 100.0 : 0.0);
                    var arcCompleted = effective >= arcEnd && arcLen > 0;
                    var arcIsActive = !arcCompleted && !foundActiveArc;
                    var arcProgress = new StoryArcProgressItem(arc, arcStart, arcEnd, arcEarned, arcPct, arcCompleted, arcIsActive);
                    if (arcIsActive)
                    {
                        foundActiveArc = true;
                        activeArc = arcProgress;
                    }
                    arcItems.Add(arcProgress);
                    arcCursor = arcEnd;
                }
            }

            items.Add(new ExpansionProgressItem(exp, start, end, earned, pct, completed, active, arcItems));
            cursor = end;
        }

        if (activeExpansionId is null && items.Count > 0)
            activeExpansionId = items[^1].Expansion.Id;

        FfxivExpansion? focus;
        if (string.Equals(focusExpansionId, CurrentExpansionId, StringComparison.OrdinalIgnoreCase))
        {
            focus = FindById(activeExpansionId);
        }
        else
        {
            focus = FindById(focusExpansionId);
        }

        long focusTarget;
        long focusCurrent;
        if (focus is not null)
        {
            var item = items.First(x => x.Expansion.Id == focus.Id);
            focusTarget = focus.EstimatedMsqChars;
            focusCurrent = usesLive
                ? item.EarnedChars
                : (safeOffset > 0 || safeChars >= item.CumulativeStart
                    ? item.EarnedChars
                    : Math.Min(safeChars, focus.EstimatedMsqChars));
        }
        else
        {
            focusTarget = totalMsq;
            focusCurrent = Math.Min(effective, totalMsq);
        }

        var remaining = Math.Max(0L, focusTarget - focusCurrent);
        var focusPct = focusTarget > 0 ? Math.Clamp(100.0 * focusCurrent / focusTarget, 0.0, 100.0) : 0.0;
        double? hoursLeft = remaining > 0 && charsPerHour >= 100 ? remaining / charsPerHour : null;
        double? daysLeft = remaining > 0 && dailyCharGoal > 0 ? (double)remaining / dailyCharGoal : null;

        return new ExpansionJourneySummary(
            TotalMsqChars: totalMsq,
            FocusExpansion: focus,
            FocusTargetChars: focusTarget,
            FocusCurrentChars: focusCurrent,
            FocusPercent: focusPct,
            EstimatedHoursRemaining: hoursLeft,
            EstimatedDaysAtGoal: daysLeft,
            Expansions: items,
            UsesLiveMsqPosition: usesLive,
            ActiveArc: activeArc,
            ActiveExpansionId: activeExpansionId);
    }
}
