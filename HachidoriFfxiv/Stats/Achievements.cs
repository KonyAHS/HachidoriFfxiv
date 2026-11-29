using System.Collections.Generic;

namespace HachidoriFfxiv.Stats;

/// <summary>All-time immersion metrics evaluated against the achievement catalog.</summary>
public readonly record struct AchievementMetrics(
    long Chars,
    int Lines,
    int BattleTalkLines,
    int ChatLines,
    int UniqueKanji,
    int UniqueWords,
    int Lookups,
    int CardsMined,
    int AudioCardsMined,
    int BestDayCardsMined,
    int BestStreakDays,
    int ActiveDays,
    int BestDayChars,
    long ActiveHours,
    long NightOwlChars,
    int NpcCount,
    long MaxSingleNpcChars,
    int LongestLineChars);

/// <summary>FFXIV-flavored immersion achievements evaluated retroactively from all-time stats.</summary>
public static class Achievements
{
    public const string CategoryReading = "Reading Milestones";
    public const string CategoryDialogue = "Dialogue & NPCs";
    public const string CategoryVocab = "Kanji & Vocabulary";
    public const string CategoryAnki = "Anki Mining";
    public const string CategoryHabits = "Streaks & Habits";

    public static List<AchievementItem> Build(in AchievementMetrics m) =>
    [
        // Reading Milestones (9)
        Make(CategoryReading, "First Steps in Eorzea", "Read 1,000 Japanese characters", m.Chars, 1_000),
        Make(CategoryReading, "Novella Reader", "Read 25,000 Japanese characters", m.Chars, 25_000),
        Make(CategoryReading, "Light Novel Clear", "Read 100,000 Japanese characters", m.Chars, 100_000),
        Make(CategoryReading, "Heavensward Scale", "Read 186,000 Japanese chars (Heavensward MSQ length)", m.Chars, 186_000),
        Make(CategoryReading, "Realm Reborn Scale", "Read 447,000 Japanese chars (A Realm Reborn MSQ length)", m.Chars, 447_000),
        Make(CategoryReading, "Tales of the First", "Read 750,000 Japanese characters", m.Chars, 750_000),
        Make(CategoryReading, "Warrior of Kanji", "Read 1,000,000 Japanese characters", m.Chars, 1_000_000),
        Make(CategoryReading, "Full MSQ Odyssey", "Read 1,812,000 chars (ARR to Dawntrail MSQ)", m.Chars, 1_812_000),
        Make(CategoryReading, "Azem's Endless Tale", "Read 3,000,000 Japanese characters", m.Chars, 3_000_000),

        // Dialogue & NPCs (9)
        Make(CategoryDialogue, "Cutscene Enthusiast", "Read 500 dialogue lines", m.Lines, 500),
        Make(CategoryDialogue, "Lore Devourer", "Read 5,000 dialogue lines", m.Lines, 5_000),
        Make(CategoryDialogue, "Keeper of Chronicles", "Read 25,000 dialogue lines", m.Lines, 25_000),
        Make(CategoryDialogue, "Social Butterfly", "Read dialogue from 25 different NPCs", m.NpcCount, 25),
        Make(CategoryDialogue, "Friend of the Realm", "Read dialogue from 100 different NPCs", m.NpcCount, 100),
        Make(CategoryDialogue, "Urianger's Confidant", "Read 10,000 chars from a single NPC", m.MaxSingleNpcChars, 10_000),
        Make(CategoryDialogue, "Wall of Text", "Read a single line of 100+ Japanese chars", m.LongestLineChars, 100),
        Make(CategoryDialogue, "Mid-Pull Reader", "Read 100 battle talk lines", m.BattleTalkLines, 100),
        Make(CategoryDialogue, "Linkshell Regular", "Read 250 in-game chat lines", m.ChatLines, 250),

        // Kanji & Vocabulary (6)
        Make(CategoryVocab, "Kanji Collector", "Encounter 500 unique kanji", m.UniqueKanji, 500),
        Make(CategoryVocab, "Joyo Explorer", "Encounter 1,500 unique kanji", m.UniqueKanji, 1_500),
        Make(CategoryVocab, "Joyo Sovereign", "Encounter 2,136 unique kanji", m.UniqueKanji, 2_136),
        Make(CategoryVocab, "Word Hoarder", "Encounter 1,000 unique non-trivial words", m.UniqueWords, 1_000),
        Make(CategoryVocab, "Curious Sprout", "Perform 100 dictionary lookups", m.Lookups, 100),
        Make(CategoryVocab, "Sharlayan Researcher", "Perform 1,000 dictionary lookups", m.Lookups, 1_000),

        // Anki Mining (6)
        Make(CategoryAnki, "First Spark", "Mine your first Anki card", m.CardsMined, 1),
        Make(CategoryAnki, "Card Smith", "Mine 50 Anki cards in FFXIV", m.CardsMined, 50),
        Make(CategoryAnki, "Master Goldsmith", "Mine 250 Anki cards in FFXIV", m.CardsMined, 250),
        Make(CategoryAnki, "Anki Artisan", "Mine 1,000 Anki cards in FFXIV", m.CardsMined, 1_000),
        Make(CategoryAnki, "Voice Archivist", "Mine 25 cards with game voice audio", m.AudioCardsMined, 25),
        Make(CategoryAnki, "Mining Spree", "Mine 15 Anki cards in a single day", m.BestDayCardsMined, 15),

        // Streaks & Habits (6)
        Make(CategoryHabits, "Dedicated Scion", "Maintain a 7-day reading streak", m.BestStreakDays, 7),
        Make(CategoryHabits, "Moonlit Devotion", "Maintain a 30-day reading streak", m.BestStreakDays, 30),
        Make(CategoryHabits, "Seasoned Adventurer", "Read Japanese on 30 different days", m.ActiveDays, 30),
        Make(CategoryHabits, "Marathon Session", "Read 10,000 characters in a single day", m.BestDayChars, 10_000),
        Make(CategoryHabits, "Centurion of Reading", "Log 100 hours of active reading", m.ActiveHours, 100),
        Make(CategoryHabits, "Midnight Moogle", "Read 5,000 chars between midnight and 5 AM", m.NightOwlChars, 5_000),
    ];

    private static AchievementItem Make(string category, string title, string desc, long current, long target) =>
        new(title, desc, current, target, current >= target, category);
}
