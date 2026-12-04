namespace HachidoriFfxiv.Stats;

/// <summary>All-time immersion metrics evaluated against the achievement catalog.</summary>
public readonly record struct AchievementMetrics(
    long Chars, int Lines, int BattleTalkLines, int ChatLines, int UniqueKanji, int UniqueWords,
    int Lookups, int CardsMined, int AudioCardsMined, int BestDayCardsMined, int BestStreakDays,
    int ActiveDays, int BestDayChars, long ActiveHours, long NightOwlChars, int NpcCount, long MaxSingleNpcChars, int LongestLineChars);

/// <summary>FFXIV-flavored immersion achievements evaluated retroactively from all-time stats.</summary>
public static class Achievements
{
    public const string CategoryReading = "Reading Milestones", CategoryDialogue = "Dialogue & NPCs", CategoryVocab = "Kanji & Vocabulary", CategoryAnki = "Anki Mining", CategoryHabits = "Streaks & Habits";

    public static List<AchievementItem> Build(in AchievementMetrics m) =>
    [
        Make(CategoryReading, "First Steps in Eorzea", "Read 1,000 Japanese characters", m.Chars, 1_000),
        Make(CategoryReading, "Novella Reader", "Read 25,000 Japanese characters", m.Chars, 25_000),
        Make(CategoryReading, "Light Novel Clear", "Read 100,000 Japanese characters", m.Chars, 100_000),
        Make(CategoryReading, "Heavensward Scale", "Read 186,000 Japanese chars (Heavensward MSQ length)", m.Chars, 186_000),
        Make(CategoryReading, "Realm Reborn Scale", "Read 447,000 Japanese chars (A Realm Reborn MSQ length)", m.Chars, 447_000),
        Make(CategoryReading, "Tales of the First", "Read 750,000 Japanese characters", m.Chars, 750_000),
        Make(CategoryReading, "Warrior of Kanji", "Read 1,000,000 Japanese characters", m.Chars, 1_000_000),
        Make(CategoryReading, "Full MSQ Odyssey", "Read 1,812,000 chars (ARR to Dawntrail MSQ)", m.Chars, 1_812_000),
        Make(CategoryReading, "Azem's Endless Tale", "Read 3,000,000 Japanese characters", m.Chars, 3_000_000),
        Make(CategoryDialogue, "Cutscene Enthusiast", "Read 500 dialogue lines", m.Lines, 500),
        Make(CategoryDialogue, "Lore Devourer", "Read 5,000 dialogue lines", m.Lines, 5_000),
        Make(CategoryDialogue, "Keeper of Chronicles", "Read 25,000 dialogue lines", m.Lines, 25_000),
        Make(CategoryDialogue, "Social Butterfly", "Read dialogue from 25 different NPCs", m.NpcCount, 25),
        Make(CategoryDialogue, "Friend of the Realm", "Read dialogue from 100 different NPCs", m.NpcCount, 100),
        Make(CategoryDialogue, "Urianger's Confidant", "Read 10,000 chars from a single NPC", m.MaxSingleNpcChars, 10_000),
        Make(CategoryDialogue, "Wall of Text", "Read a single line of 100+ Japanese chars", m.LongestLineChars, 100),
        Make(CategoryDialogue, "Mid-Pull Reader", "Read 100 battle talk lines", m.BattleTalkLines, 100),
        Make(CategoryDialogue, "Linkshell Regular", "Read 250 in-game chat lines", m.ChatLines, 250),
        Make(CategoryVocab, "Kanji Collector", "Encounter 500 unique kanji", m.UniqueKanji, 500),
        Make(CategoryVocab, "Joyo Explorer", "Encounter 1,500 unique kanji", m.UniqueKanji, 1_500),
        Make(CategoryVocab, "Joyo Sovereign", "Encounter 2,136 unique kanji", m.UniqueKanji, 2_136),
        Make(CategoryVocab, "Word Hoarder", "Encounter 1,000 unique non-trivial words", m.UniqueWords, 1_000),
        Make(CategoryVocab, "Curious Sprout", "Perform 100 dictionary lookups", m.Lookups, 100),
        Make(CategoryVocab, "Sharlayan Researcher", "Perform 1,000 dictionary lookups", m.Lookups, 1_000),
        Make(CategoryAnki, "First Spark", "Mine your first Anki card", m.CardsMined, 1),
        Make(CategoryAnki, "Card Smith", "Mine 50 Anki cards in FFXIV", m.CardsMined, 50),
        Make(CategoryAnki, "Master Goldsmith", "Mine 250 Anki cards in FFXIV", m.CardsMined, 250),
        Make(CategoryAnki, "Anki Artisan", "Mine 1,000 Anki cards in FFXIV", m.CardsMined, 1_000),
        Make(CategoryAnki, "Voice Archivist", "Mine 25 cards with game voice audio", m.AudioCardsMined, 25),
        Make(CategoryAnki, "Mining Spree", "Mine 15 Anki cards in a single day", m.BestDayCardsMined, 15),
        Make(CategoryHabits, "Dedicated Scion", "Maintain a 7-day reading streak", m.BestStreakDays, 7),
        Make(CategoryHabits, "Moonlit Devotion", "Maintain a 30-day reading streak", m.BestStreakDays, 30),
        Make(CategoryHabits, "Seasoned Adventurer", "Read Japanese on 30 different days", m.ActiveDays, 30),
        Make(CategoryHabits, "Marathon Session", "Read 10,000 characters in a single day", m.BestDayChars, 10_000),
        Make(CategoryHabits, "Centurion of Reading", "Log 100 hours of active reading", m.ActiveHours, 100),
        Make(CategoryHabits, "Midnight Moogle", "Read 5,000 chars between midnight and 5 AM", m.NightOwlChars, 5_000),
    ];

    private static AchievementItem Make(string cat, string title, string desc, long cur, long target) => new(title, desc, cur, target, cur >= target, cat);
}

/// <summary>Pure snapshot aggregation, streak calculation, series construction, and goal evaluation over <see cref="StatsData"/>.</summary>
internal static class StatsAggregator
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string DayKey(DateTime date) => date.ToString("yyyy-MM-dd", Inv);
    public static bool TryParseDayKey(string key, out DateTime date) => DateTime.TryParseExact(key, "yyyy-MM-dd", Inv, DateTimeStyles.None, out date);

    public static (int Current, int Best) ComputeStreaks(Dictionary<string, DailyBucket> days, DateTime today, Func<DailyBucket, bool> predicate)
    {
        var dates = new SortedSet<DateTime>();
        foreach (var (key, b) in days) if (predicate(b) && TryParseDayKey(key, out var d)) dates.Add(d);
        if (dates.Count == 0) return (0, 0);
        int best = 0, run = 0, current = 0; DateTime? prev = null;
        foreach (var d in dates) { run = prev.HasValue && prev.Value.AddDays(1) == d ? run + 1 : 1; if (run > best) best = run; prev = d; }
        for (var cursor = dates.Contains(today) ? today : today.AddDays(-1); dates.Contains(cursor); cursor = cursor.AddDays(-1)) current++;
        return (current, best);
    }

    public static int ComputeCurrentStreak(Dictionary<string, DailyBucket> days, DateTime today)
    {
        var streak = 0;
        for (var cursor = days.TryGetValue(DayKey(today), out var tb) && tb.JapaneseChars > 0 ? today : today.AddDays(-1);
             days.TryGetValue(DayKey(cursor), out var b) && b.JapaneseChars > 0; cursor = cursor.AddDays(-1)) streak++;
        return streak;
    }

    public static StatsSnapshot BuildSnapshot(StatsData data, DailyBucket session, StatsRange range, DateTime today, GoalSettings? goalSettings, long version)
    {
        var (rangeAgg, allAgg) = (Accumulate(SelectBuckets(data, session, range, today), true), Accumulate(data.Days.Values, false));
        DayPoint? mostActiveDay = null;
        foreach (var (k, b) in data.Days)
            if (b.JapaneseChars > 0 && (mostActiveDay is null || b.JapaneseChars > mostActiveDay.JapaneseChars))
                mostActiveDay = new(k, TryParseDayKey(k, out var d) ? d.ToString("MMM d", Inv) : k, b.JapaneseChars, b.Lines, b.Lookups, b.CardsMined, b.ActiveSeconds);

        var (currentStreak, dailySeries) = (ComputeCurrentStreak(data.Days, today), range switch
        {
            StatsRange.Last7Days => BuildDailySeries(data.Days, today, 7),
            StatsRange.Last12Months => BuildMonthlySeries(data.Days, today, 12),
            StatsRange.AllTime => BuildMonthlySeries(data.Days, today, 0),
            _ => BuildDailySeries(data.Days, today, 30),
        });
        var bestStreak = Math.Max(data.BestStreakDays, currentStreak);
        var etaCph = rangeAgg.ActiveSec >= 120 && rangeAgg.JpChars > 0 ? rangeAgg.JpChars / (rangeAgg.ActiveSec / 3600.0)
            : allAgg.ActiveSec >= 60 && allAgg.JpChars > 0 ? allAgg.JpChars / (allAgg.ActiveSec / 3600.0) : 0;

        var totalNpcChars = Math.Max(1L, rangeAgg.NpcMap.Values.Sum(v => v.Chars));
        var topNpcs = rangeAgg.NpcMap.OrderByDescending(kv => kv.Value.Chars).ThenByDescending(kv => kv.Value.Lines).Take(30)
            .Select(kv => { data.NpcProfiles.TryGetValue(kv.Key, out var p); return new NpcRankItem(kv.Key, (int)kv.Value.Chars, kv.Value.Lines, 100.0 * kv.Value.Chars / totalNpcChars, p?.LatestQuote ?? "", p?.LastSeenUtc ?? DateTime.MinValue); }).ToList();

        return new StatsSnapshot
        {
            Range = range, Version = version, Lines = rangeAgg.Lines, TalkLines = rangeAgg.Talk, BattleTalkLines = rangeAgg.Battle, ChatLines = rangeAgg.Chat,
            JapaneseChars = rangeAgg.JpChars, KanjiChars = rangeAgg.KanjiChars, UniqueKanjiCount = rangeAgg.UniqueKanji.Count,
            SampleKanji = rangeAgg.UniqueKanji.Take(120).Select(char.ConvertFromUtf32).ToList(),
            Lookups = rangeAgg.Lookups, CardsMined = rangeAgg.Cards, ActiveSeconds = rangeAgg.ActiveSec,
            AllTimeJapaneseChars = allAgg.JpChars, AllTimeUniqueKanji = allAgg.UniqueKanji.Count, AllTimeLines = allAgg.Lines, AllTimeCardsMined = allAgg.Cards, AllTimeNpcCount = data.NpcProfiles.Count,
            CurrentStreakDays = currentStreak, BestStreakDays = bestStreak, HourlyChars = rangeAgg.Hourly,
            DailySeries = dailySeries, Heatmap30Days = BuildDailySeries(data.Days, today, 30),
            TopNpcs = topNpcs, TopParsedWords = RankWords(rangeAgg.ParsedWords, data.WordDetails, 40), TopLookedUpWords = RankWords(rangeAgg.LookupWords, data.WordDetails, 30),
            RecentMinedCards = data.MinedCards.Take(50).ToList(), RecentDialogue = data.RecentDialogue.Take(100).ToList(), LongestLine = data.LongestLine, MostActiveDay = mostActiveDay,
            Achievements = Achievements.Build(new(allAgg.JpChars, allAgg.Lines, allAgg.Battle, allAgg.Chat, allAgg.UniqueKanji.Count, allAgg.ParsedWords.Count, allAgg.Lookups, allAgg.Cards,
                data.MinedCards.Count(c => c.HasAudio), allAgg.BestDayCards, bestStreak, allAgg.ActiveDays, mostActiveDay?.JapaneseChars ?? 0, (long)(allAgg.ActiveSec / 3600.0),
                allAgg.NightOwlChars, data.NpcProfiles.Count, allAgg.NpcMap.Count > 0 ? allAgg.NpcMap.Values.Max(v => v.Chars) : 0L, data.LongestLine?.JapaneseChars ?? 0)),
            Comparison = BuildComparison(data.Days, range, today, rangeAgg.JpChars, rangeAgg.ActiveSec, rangeAgg.Cards),
            Goals = goalSettings is not null ? BuildGoalProgress(data.Days, goalSettings, range, today) : null,
            ExpansionJourney = ExpansionEstimates.Compute(allAgg.JpChars, goalSettings?.GoalExpansionId ?? ExpansionEstimates.AllMsqId, goalSettings?.ExpansionStartingChars ?? 0, etaCph, goalSettings?.DailyCharGoal ?? 0, goalSettings?.LiveMsqPositionChars),
        };
    }

    private sealed class BucketAccumulator
    {
        public int Lines, Talk, Battle, Chat, Lookups, Cards, ActiveDays, BestDayCards;
        public long JpChars, KanjiChars, NightOwlChars;
        public double ActiveSec;
        public readonly int[] Hourly = new int[24];
        public readonly HashSet<int> UniqueKanji = [];
        public readonly Dictionary<string, (long Chars, int Lines)> NpcMap = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> ParsedWords = new(StringComparer.Ordinal), LookupWords = new(StringComparer.Ordinal);
    }

    private static BucketAccumulator Accumulate(IEnumerable<DailyBucket> buckets, bool trackDetails)
    {
        var a = new BucketAccumulator();
        foreach (var b in buckets)
        {
            a.Lines += b.Lines; a.Talk += b.TalkLines; a.Battle += b.BattleTalkLines; a.Chat += b.ChatLines;
            a.JpChars += b.JapaneseChars; a.KanjiChars += b.KanjiChars; a.Lookups += b.Lookups; a.Cards += b.CardsMined; a.ActiveSec += b.ActiveSeconds;
            if (b.JapaneseChars > 0) a.ActiveDays++;
            if (b.CardsMined > a.BestDayCards) a.BestDayCards = b.CardsMined;
            if (b.HourlyChars is { Length: 24 }) for (var h = 0; h < 24; h++) { a.Hourly[h] += b.HourlyChars[h]; if (h < 5) a.NightOwlChars += b.HourlyChars[h]; }
            if (!string.IsNullOrEmpty(b.UniqueKanji)) foreach (var r in b.UniqueKanji.EnumerateRunes()) a.UniqueKanji.Add(r.Value);
            foreach (var (speaker, npc) in b.Npcs) { a.NpcMap.TryGetValue(speaker, out var p); a.NpcMap[speaker] = (p.Chars + npc.JapaneseChars, p.Lines + npc.Lines); }
            foreach (var (w, c) in b.ParsedWords) if (NonTrivialWords.IsNonTrivial(w)) a.ParsedWords[w] = a.ParsedWords.GetValueOrDefault(w) + c;
            if (trackDetails) foreach (var (w, c) in b.LookupWords) if (NonTrivialWords.IsNonTrivial(w)) a.LookupWords[w] = a.LookupWords.GetValueOrDefault(w) + c;
        }
        return a;
    }

    private static List<WordRankItem> RankWords(Dictionary<string, int> map, Dictionary<string, WordMeta> details, int take) =>
        map.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(take)
            .Select(kv => { details.TryGetValue(kv.Key, out var m); return new WordRankItem(kv.Key, kv.Value, m?.Reading ?? "", m?.ShortMeaning ?? ""); }).ToList();

    private static IEnumerable<DailyBucket> SelectBuckets(StatsData data, DailyBucket session, StatsRange range, DateTime today)
    {
        if (range == StatsRange.Session) return [session];
        if (range == StatsRange.AllTime) return data.Days.Values;
        if (range == StatsRange.Last12Months) { var from = new DateTime(today.Year, today.Month, 1).AddMonths(-11); return data.Days.Where(kv => TryParseDayKey(kv.Key, out var d) && d >= from && d <= today).Select(kv => kv.Value); }
        var days = range switch { StatsRange.Today => 1, StatsRange.Last7Days => 7, _ => 30 };
        return Enumerable.Range(0, days).Select(i => data.Days.GetValueOrDefault(DayKey(today.AddDays(-i)))).OfType<DailyBucket>();
    }

    private static PeriodComparison? BuildComparison(Dictionary<string, DailyBucket> days, StatsRange range, DateTime today, long curChars, double curSec, int curCards)
    {
        if (range is not (StatsRange.Last7Days or StatsRange.Last30Days)) return null;
        int n = range == StatsRange.Last7Days ? 7 : 30, pLines = 0, pCards = 0; long pChars = 0; double pSec = 0;
        var label = $"prior {n}d";
        for (var i = n; i < n * 2; i++) if (days.TryGetValue(DayKey(today.AddDays(-i)), out var b)) { pChars += b.JapaneseChars; pLines += b.Lines; pCards += b.CardsMined; pSec += b.ActiveSeconds; }
        return new(label, pChars, pLines, pCards, pSec, ReadingTimeRule.FormatChange(curChars, pChars, label), ReadingTimeRule.FormatChange(curSec, pSec, label), ReadingTimeRule.FormatChange(curCards, pCards, label));
    }

    private static GoalProgressSummary BuildGoalProgress(Dictionary<string, DailyBucket> days, GoalSettings g, StatsRange range, DateTime today)
    {
        days.TryGetValue(DayKey(today), out var tb);
        int todayChars = tb?.JapaneseChars ?? 0, todayCards = tb?.CardsMined ?? 0, charDays = 0, timeDays = 0, cardDays = 0, allDays = 0;
        double todaySec = tb?.ActiveSeconds ?? 0;
        bool MetChars(int c) => g.DailyCharGoal > 0 && c >= g.DailyCharGoal;
        bool MetTime(double s) => g.DailyMinutesGoal > 0 && s >= g.DailyMinutesGoal * 60.0;
        bool MetCards(int m) => g.DailyCardsGoal > 0 && m >= g.DailyCardsGoal;
        bool MetAll(DailyBucket b) => g.HasAnyDailyGoal && (g.DailyCharGoal <= 0 || b.JapaneseChars >= g.DailyCharGoal) && (g.DailyMinutesGoal <= 0 || b.ActiveSeconds >= g.DailyMinutesGoal * 60.0) && (g.DailyCardsGoal <= 0 || b.CardsMined >= g.DailyCardsGoal);

        var periodDays = range switch { StatsRange.Today => 1, StatsRange.Last7Days => 7, StatsRange.Last30Days => 30, StatsRange.Last12Months => 365, _ => Math.Max(1, days.Count) };
        var periodBuckets = range is StatsRange.Today or StatsRange.Last7Days or StatsRange.Last30Days or StatsRange.Last12Months
            ? Enumerable.Range(0, periodDays).Select(i => days.GetValueOrDefault(DayKey(today.AddDays(-i)))).OfType<DailyBucket>() : days.Values;
        foreach (var b in periodBuckets) { if (MetChars(b.JapaneseChars)) charDays++; if (MetTime(b.ActiveSeconds)) timeDays++; if (MetCards(b.CardsMined)) cardDays++; if (MetAll(b)) allDays++; }

        var (curStreak, bestStreak) = g.HasAnyDailyGoal ? ComputeStreaks(days, today, MetAll) : (0, 0);
        return new(g, todayChars, todaySec, todayCards, MetChars(todayChars), MetTime(todaySec), MetCards(todayCards), tb is not null && MetAll(tb), charDays, timeDays, cardDays, allDays, periodDays, curStreak, bestStreak);
    }

    private static List<DayPoint> BuildDailySeries(Dictionary<string, DailyBucket> days, DateTime today, int count) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var d = today.AddDays(-(count - 1 - i));
            var (key, label) = (DayKey(d), d.ToString(count <= 7 ? "ddd" : "M/d", Inv));
            return days.TryGetValue(key, out var b) ? new DayPoint(key, label, b.JapaneseChars, b.Lines, b.Lookups, b.CardsMined, b.ActiveSeconds) : new DayPoint(key, label, 0, 0, 0, 0, 0);
        }).ToList();

    private static List<DayPoint> BuildMonthlySeries(Dictionary<string, DailyBucket> days, DateTime today, int months)
    {
        var endMonth = new DateTime(today.Year, today.Month, 1);
        var startMonth = months > 0 ? endMonth.AddMonths(-(months - 1)) : endMonth;
        if (months <= 0) foreach (var key in days.Keys) if (TryParseDayKey(key, out var d) && new DateTime(d.Year, d.Month, 1) is var m && m < startMonth) startMonth = m;

        var totalMonths = Math.Clamp((endMonth.Year - startMonth.Year) * 12 + (endMonth.Month - startMonth.Month) + 1, 1, 60);
        var agg = new Dictionary<string, (int Chars, int Lines, int Lookups, int Cards, double Sec)>(StringComparer.Ordinal);
        foreach (var (key, b) in days) if (key.Length >= 7) { var ym = key[..7]; agg.TryGetValue(ym, out var c); agg[ym] = (c.Chars + b.JapaneseChars, c.Lines + b.Lines, c.Lookups + b.Lookups, c.Cards + b.CardsMined, c.Sec + b.ActiveSeconds); }

        return Enumerable.Range(0, totalMonths).Select(i =>
        {
            var m = startMonth.AddMonths(i);
            var (ym, lbl) = (m.ToString("yyyy-MM", Inv), m.ToString(i == 0 || m.Month == 1 ? "MMM yy" : "MMM", Inv));
            return agg.TryGetValue(ym, out var v) ? new DayPoint(ym, lbl, v.Chars, v.Lines, v.Lookups, v.Cards, v.Sec) : new DayPoint(ym, lbl, 0, 0, 0, 0, 0);
        }).ToList();
    }
}
