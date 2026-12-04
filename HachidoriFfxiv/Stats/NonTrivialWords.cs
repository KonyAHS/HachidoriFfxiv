using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Stats;

/// <summary>Filters Japanese particles, auxiliaries, pronouns, and filler so stats highlight meaningful vocabulary.</summary>
public static class NonTrivialWords
{
    private static readonly char[] TrimChars = " \t\r\n　「」『』（）()【】［］[]《》〈〉、。・，．！？!?…―ー～~:;：；\"'’‘`´^*+=/\\|<>＜＞♪★☆◆◇■□●○△▲▽▼→←↑↓".ToCharArray();

    private static readonly HashSet<string> StopWords = new(
        ("の は が を に へ で と も や か な ね よ わ さ ぞ ぜ から まで より ほど だけ ばかり ながら ので のに けど けれど けれども だが しかし そして また でも だから それで すると つまり なお ただ ただし もし では じゃ じゃあ なら ならば って とは には へと とも かも など なんか なんて くらい ぐらい こそ さえ すら しか ずつ きり っきり "
       + "です ます だ だった でした ない なかった なく ぬ ん ず たい たく せる させる れる られる て ている てる ていた てた てある ておく とく てみる てしまう ちゃう じゃう てくる ていく てく てくれる てもらう てあげる よう ように ような そう そうに そうな らしい みたい べき はず つもり "
       + "という といった として とした について にとって によって により において における ため ために ところ ところに とき ときに こと ことが ことを ことに もの ものが わけ まま とおり うち あと まえ うえ した なか ほう ほか して する しない します しよう しろ せよ でき できる できた いる いた いて いない います ある あった あって あります なる なった なって おる おり ござる ございます いたす いたします くださる ください しまう しまった "
       + "これ それ あれ どれ この その あの どの ここ そこ あそこ どこ こちら そちら あちら どちら こっち そっち あっち どっち こう ああ どう こんな そんな あんな どんな なに なん だれ いつ なぜ どうして いかが いくら わたし わたくし あたし ぼく おれ わし われ われわれ あなた あんた きみ おまえ てめえ きさま かれ かのじょ みんな みな みなさん じぶん ひと だれか なにか "
       + "私 僕 俺 君 貴方 彼 彼女 自分 私達 私たち 我々 皆 皆様 皆さん お前 貴様 奴 何 誰 今 事 物 所 時 為 様 方 中 上 下 前 後 人 者 的 達 等 気 手 目 口 心 訳 分 度 回 番 名 日 年 一 二 三 四 五 六 七 八 九 十 百 千 万 大 小 新 古 多 少 "
       + "はい いいえ ええ うん ううん おお うう ふむ むむ うむ くっ はっ あっ えっ おっ ちっ ぬっ ぐっ ふん へえ ほお なあ ねえ おい こら よし ほら さあ まあ さて やれやれ おや あら おっと なんと もう まだ ずっと すぐ いま ただいま ちょっと とても すごく かなり ずいぶん やはり やっぱり たぶん きっと もちろん ぜひ どうか せめて まったく ほんとう 本当 本当に 大丈夫 ありがとう ありがとうございます すみません ごめん ごめんなさい よろしく "
       + "言う いう 思う おもう 見る みる 行く いく 来る くる 知る しる 分かる わかる 持つ もつ 使う つかう 作る つくる 取る とる 出る でる 入る はいる 聞く きく 話す はなす やる くれる もらう あげる おく 良い よい いい 悪い わるい 多い おおい 少ない すくない 大きい おおきい 小さい ちいさい 長い ながい 短い みじかい 高い たかい 低い ひくい 新しい あたらしい 古い ふるい 同じ おなじ 違う ちがう すごい "
       + "ひとつ ふたつ みっつ よっつ いつつ すべて 全て 全部 少し すこし たくさん きょう あした きのう 今日 明日 昨日 毎日 いつも ときどき ていて ていない ません ました ましょう だろう でしょう かもしれない じゃない ではない なので それから おはよう こんにちは こんばんは さようなら お願い おねがい")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    public static string NormalizeToken(string surface) =>
        string.IsNullOrWhiteSpace(surface) ? string.Empty : surface.Trim(TrimChars);

    public static bool IsNonTrivial(string raw)
    {
        var token = NormalizeToken(raw);
        if (token.Length == 0 || StopWords.Contains(token)) return false;

        int runes = 0, kanji = 0, hiragana = 0, katakana = 0, other = 0, firstRune = 0;
        var allSameRune = true;
        foreach (var rune in token.EnumerateRunes())
        {
            var cp = rune.Value;
            if (runes == 0) firstRune = cp;
            else if (cp != firstRune && cp != 'ー' && cp != 'っ' && cp != 'ッ') allSameRune = false;
            runes++;
            if (Japanese.IsKanji(cp)) kanji++;
            else if (cp is >= 0x3041 and <= 0x309F) hiragana++;
            else if (cp is >= 0x30A0 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F) katakana++;
            else other++;
        }

        if (kanji + hiragana + katakana == 0) return false;
        if (runes >= 2 && allSameRune && kanji == 0) return false;
        if (runes == 1) return kanji == 1;
        if (kanji == 0 && katakana == 0) return hiragana >= 3 && other == 0;
        if (kanji == 0 && katakana > 0) return katakana >= 2 && token.Replace("ー", "").Length >= 2;
        return kanji >= 1;
    }

    public static IReadOnlyList<string> ExtractFallbackWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var results = new List<string>();
        var current = new StringBuilder();
        var mode = 0;
        void Flush()
        {
            if (current.Length == 0) return;
            var word = current.ToString();
            current.Clear();
            if (IsNonTrivial(word)) results.Add(word);
        }
        foreach (var rune in text.EnumerateRunes())
        {
            var next = Japanese.IsKanji(rune.Value) ? 1
                : rune.Value is >= 0x30A1 and <= 0x30FA or 0x30FC or >= 0x31F0 and <= 0x31FF ? 2 : 0;
            if (next != mode) Flush();
            mode = next;
            if (next > 0) current.Append(rune);
        }
        Flush();
        return results;
    }

    public static (int JapaneseChars, int KanjiChars, HashSet<int> UniqueKanji) CountJapaneseChars(string text)
    {
        int jp = 0, kanji = 0;
        var unique = new HashSet<int>();
        if (string.IsNullOrEmpty(text)) return (0, 0, unique);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Japanese.IsKanji(rune.Value)) { jp++; kanji++; unique.Add(rune.Value); }
            else if (Japanese.IsKana(rune.Value)) jp++;
        }
        return (jp, kanji, unique);
    }

    public static readonly (int MinChars, string Title, string Subtitle)[] Ranks =
    [
        (0, "Sprout Reader", "Just stepped off the airship"),
        (1_000, "Guild Apprentice", "Getting comfortable with Eorzean prose"),
        (5_000, "Scion Scribe", "Following the MSQ in Japanese"),
        (15_000, "Gridanian Chronicler", "Steady immersion habit"),
        (40_000, "Ul'dahn Lexicographer", "Turning dialogue into vocabulary"),
        (100_000, "Sharlayan Archivist", "One full light novel's worth of Japanese"),
        (250_000, "Keeper of the Lake", "Deep into Eorzean lore"),
        (500_000, "Ascian Philologist", "Half a million Japanese characters"),
        (1_000_000, "Warrior of Kanji", "One million characters mastered"),
    ];

    public static (int Level, string Title, string Subtitle, int CurrentFloor, int? NextTarget) GetRank(long totalJapaneseChars)
    {
        var idx = 0;
        for (var i = Ranks.Length - 1; i >= 0; i--) if (totalJapaneseChars >= Ranks[i].MinChars) { idx = i; break; }
        var cur = Ranks[idx];
        return (idx + 1, cur.Title, cur.Subtitle, cur.MinChars, idx + 1 < Ranks.Length ? Ranks[idx + 1].MinChars : null);
    }
}
