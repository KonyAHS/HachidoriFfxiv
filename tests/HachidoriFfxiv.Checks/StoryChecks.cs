using HachidoriFfxiv.Capture;

internal static class StoryChecks
{
    public static void Run(Action<bool, string> check)
    {
        var builder = new StoryTextIndex.Builder();
        builder.AddSheet("quest/000/First_00001");
        builder.Add(4, 1, "ありがとう。");
        builder.Add(5, 1, "そなたに、\n頼みたい　ことがある。");
        builder.Add(6, 1, "…");
        builder.AddSheet("quest/001/Second_00002");
        builder.Add(2, 1, "ありがとう。");
        builder.Add(30, 1, "ありがとう。");
        builder.AddSheet("DefaultTalk");
        builder.Add(589_824, 9, "いらっしゃい！");
        var index = builder.Build();

        check(index.Count == 5 && index.Find("そなたに、頼みたいことがある。") is [{ Sheet: "quest/000/First_00001", Row: 5, Column: 1 }]
              && index.Find("いらっ\r\nしゃい！") is [{ Sheet: "DefaultTalk", Row: 589_824, Column: 9 }] && index.Find("どこにもない台詞").Count == 0,
            "story lines are found by their text, however the game wrapped it");

        check(index.Find("ありがとう。").Count == 3
              && index.Locate("ありがとう。", null) is { Sheet: "quest/000/First_00001", Row: 4 }
              && index.Locate("ありがとう。", new("quest/001/Second_00002", 1, 1)) is { Sheet: "quest/001/Second_00002", Row: 2 }
              && index.Locate("ありがとう。", new("quest/001/Second_00002", 7, 1)) is { Sheet: "quest/001/Second_00002", Row: 30 }
              && index.Locate("ありがとう。", new("quest/001/Second_00002", 31, 1)) is { Row: 30 },
            "a line that several quests share resolves to the one being played");

        using var file = new MemoryStream();
        index.Save(file, "ffxiv=1");
        StoryTextIndex? Load(byte[] bytes, string version) => StoryTextIndex.TryLoad(new MemoryStream(bytes), version);
        var saved = file.ToArray();
        var outOfOrder = saved.ToArray();
        outOfOrder[^(5 * (4 + 2) + 1)] = 0; outOfOrder[^(5 * (4 + 2) + 5 * 8 - 7)] = 0xFF;
        check(Load(saved, "ffxiv=1") is { Count: 5 } loaded && loaded.Find("いらっしゃい！") is [{ Row: 589_824, Column: 9 }]
              && Load(saved, "ffxiv=2") is null && Load(saved[..^3], "ffxiv=1") is null && Load([], "ffxiv=1") is null && Load(outOfOrder, "ffxiv=1") is null,
            "the saved story index is used again for the same game version, and never when it is damaged");

        check(StoryKey.VoiceFiles("TEXT_VOICEMAN_03000_000120_ALISAIE").ToArray() is { Length: 6 } files
              && files[0] == "cut/ffxiv/sound/voicem/voiceman_03000/vo_voiceman_03000_000120_m_ja.scd" && files[5].StartsWith("cut/ex5/", StringComparison.Ordinal)
              && !StoryKey.VoiceFiles("TEXT_STMBDA101_02446_LYSE_000_010").Any()
              && StoryKey.IsSpoken("TEXT_STMBDA101_02446_LYSE_000_010") && !StoryKey.IsSpoken("TEXT_STMBDA101_02446_SEQ_00") && !StoryKey.IsSpoken("TEXT_STMBDA101_02446_TODO_00"),
            "a cutscene line's key names its voice file, and journal text is not treated as speech");
    }
}
