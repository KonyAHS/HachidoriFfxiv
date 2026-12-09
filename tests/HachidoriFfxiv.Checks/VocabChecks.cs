using System.Text.Json.Nodes;
using HachidoriFfxiv;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Vocab;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>Regression checks for Jiten.moe integration, i+1 analysis, Anki known-word overlay, and controller auto-focus rules.</summary>
static class VocabChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        CheckAnalysisRules(check);
        CheckControllerAutoFocus(check);
        await CheckJitenClientAndBatchingAsync(check);
    }

    private static void CheckAnalysisRules(Action<bool, string> check)
    {
        var opts = new HighlightOptions(
            VocabHighlightMode.IPlusOneAndUnknown,
            HighlightDrawStyle.Underline,
            IPlusOneColor: 0xFF38D4FFu,
            UnknownColor: 0xFF7B6BFFu,
            DueColor: 0xFF4BA8FFu,
            LearningColor: 0xFFE8C456u,
            HighlightDueAndLeeches: false,
            HighlightLearning: false,
            IgnoreProperNouns: false,
            MaxFrequencyRank: 0);

        // Multi-sentence: sentence 1 has 1 unique unknown word repeated twice (i+1),
        // sentence 2 has 2 distinct unknown words (Unknown), sentence 3 has only known words.
        var text = "冒険の冒険。危機と試練。猫だ。";
        ParsedWord[] words =
        [
            new(0, 2, "100:0", "冒険", "冒険", "ぼうけん", ParsedWordState.Unknown, 3000, false, false, false),
            new(2, 3, "1:0", "の", "の", "の", ParsedWordState.Unknown, 1, false, false, true), // basic particle
            new(3, 5, "100:0", "冒険", "冒険", "ぼうけん", ParsedWordState.Unknown, 3000, false, false, false),
            new(6, 8, "200:0", "危機", "危機", "きき", ParsedWordState.Unknown, 2500, false, false, false),
            new(8, 9, "2:0", "と", "と", "と", ParsedWordState.Unknown, 2, false, false, true),
            new(9, 11, "300:0", "試練", "試練", "しれん", ParsedWordState.Unknown, 8000, false, false, false),
            new(12, 13, "400:0", "猫", "猫", "ねこ", ParsedWordState.Known, 1200, false, false, false),
        ];

        var res = HighlightAnalysis.Analyze(text, words, opts);
        check(res.IPlusOneCount == 1 && res.UnknownCount == 3 && res.Spans.Count == 4
              && res.Spans[0].Kind == WordHighlightKind.IPlusOne && res.Spans[0].Start == 0 && res.Spans[0].End == 2
              && res.Spans[1].Kind == WordHighlightKind.IPlusOne && res.Spans[1].Start == 3 && res.Spans[1].End == 5
              && res.Spans[2].Kind == WordHighlightKind.Unknown && res.Spans[2].Start == 6 && res.Spans[2].End == 8
              && res.Spans[3].Kind == WordHighlightKind.Unknown && res.Spans[3].Start == 9 && res.Spans[3].End == 11,
            "i+1 analyzer treats repeated single unknown word as i+1, separates per-sentence counts, and ignores basic particles");

        // i+1 Only mode hides sentence 2's i+2 words.
        var i1Only = HighlightAnalysis.Analyze(text, words, opts with { Mode = VocabHighlightMode.IPlusOneOnly });
        check(i1Only.Spans.Count == 2 && i1Only.Spans.All(static s => s.Kind == WordHighlightKind.IPlusOne),
            "i+1 Only mode suppresses words in i+2+ sentences");

        // IgnoreProperNouns makes a sentence with 1 proper noun + 1 unknown word become i+1.
        var properSentence = "エオルゼアの危機。";
        ParsedWord[] properWords =
        [
            new(0, 5, "900:0", "エオルゼア", "エオルゼア", "えおるぜあ", ParsedWordState.Unknown, 50000, false, IsProperNoun: true, false),
            new(6, 8, "200:0", "危機", "危機", "きき", ParsedWordState.Unknown, 2500, false, IsProperNoun: false, false),
        ];
        var withProper = HighlightAnalysis.Analyze(properSentence, properWords, opts with { IgnoreProperNouns = false });
        var ignoreProper = HighlightAnalysis.Analyze(properSentence, properWords, opts with { IgnoreProperNouns = true });
        check(withProper.Spans.Count == 2 && withProper.Spans[0].Kind == WordHighlightKind.Unknown
              && ignoreProper.Spans.Count == 1 && ignoreProper.Spans[0].Kind == WordHighlightKind.IPlusOne && ignoreProper.Spans[0].Start == 6,
            "ignoring proper nouns promotes the remaining unknown word to i+1");

        // IgnoreKatakana disregards katakana-only tokens, promotes remaining unknown word to i+1,
        // and skips katakana-only text blocks entirely (even with full-width digits/letters).
        var ignoreKata = HighlightAnalysis.Analyze(properSentence, properWords, opts with { IgnoreKatakana = true });
        check(ignoreKata.Spans.Count == 1 && ignoreKata.Spans[0].Kind == WordHighlightKind.IPlusOne && ignoreKata.Spans[0].Start == 6
              && HighlightAnalysis.IsKatakanaOnly("ドラヴァニア")
              && HighlightAnalysis.IsKatakanaOnly("リムサ・ロミンサ")
              && HighlightAnalysis.IsKatakanaOnly("パーティー")
              && !HighlightAnalysis.IsKatakanaOnly("ドラ焼き")
              && !HighlightAnalysis.IsKatakanaOnly("ググる")
              && !HighlightAnalysis.HasHighlightableJapanese("ドラヴァニア", ignoreKatakana: true)
              && !HighlightAnalysis.HasHighlightableJapanese("ドラヴァニア Ｌｖ５０", ignoreKatakana: true)
              && HighlightAnalysis.HasHighlightableJapanese("高地ドラヴァニア", ignoreKatakana: true)
              && HighlightAnalysis.HasHighlightableJapanese("ドラヴァニア", ignoreKatakana: false),
            "IgnoreKatakana skips katakana tokens, promotes remaining word to i+1, and skips katakana-only texts before parsing");

        // MaxFrequencyRank filter + optional Due/Leech & Learning highlights.
        ParsedWord[] stateWords =
        [
            new(0, 2, "10:0", "稀語", "稀語", "きご", ParsedWordState.Unknown, 45000, false, false, false),
            new(2, 4, "11:0", "復習", "復習", "ふくしゅう", ParsedWordState.Due, 5000, false, false, false),
            new(4, 6, "12:0", "苦手", "苦手", "にがて", ParsedWordState.Known, 2000, IsLeech: true, false, false),
            new(6, 8, "13:0", "学習", "学習", "がくしゅう", ParsedWordState.Learning, 1500, false, false, false),
        ];
        var filtered = HighlightAnalysis.Analyze("稀語復習苦手学習", stateWords, opts with { MaxFrequencyRank = 20000, HighlightDueAndLeeches = true, HighlightLearning = true });
        check(filtered.Spans.Count == 3
              && filtered.Spans[0].Kind == WordHighlightKind.DueOrLeech && filtered.Spans[0].Start == 2
              && filtered.Spans[1].Kind == WordHighlightKind.DueOrLeech && filtered.Spans[1].Start == 4
              && filtered.Spans[2].Kind == WordHighlightKind.Learning && filtered.Spans[2].Start == 6,
            "frequency filter skips rare words while optional Due, Leech, and Learning highlights render");

        // Jiten KnownState classification & Anki HTML/furigana stripping.
        check(HighlightAnalysis.ClassifyJitenStates([JitenKnownState.New]) == ParsedWordState.Unknown
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Mature]) == ParsedWordState.Known
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Mastered]) == ParsedWordState.Known
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Redundant]) == ParsedWordState.Known
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Blacklisted]) == ParsedWordState.Ignored
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Suspended]) == ParsedWordState.Ignored
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Due]) == ParsedWordState.Due
              && HighlightAnalysis.ClassifyJitenStates([JitenKnownState.Young]) == ParsedWordState.Learning,
            "Jiten KnownState values map accurately to highlight word states");

        var noteObj = new JsonObject
        {
            ["fields"] = new JsonObject
            {
                ["Expression"] = new JsonObject { ["order"] = 0, ["value"] = "<b>冒険[ぼうけん]</b>　" },
                ["Sentence"] = new JsonObject { ["order"] = 1, ["value"] = "冒険に出る。" },
            },
        };
        check(AnkiKnownWords.ExtractWord(noteObj) == "冒険",
            "Anki known-word extractor strips HTML tags, furigana brackets, and whitespace");
    }

    private static void CheckControllerAutoFocus(Action<bool, string> check)
    {
        // Case 1: Talk speaker (unknown) + Talk body (unknown at 0..2, i+1 at 4..6) + random Inventory menu (i+1 at 0..2).
        // Must pick Talk body's i+1 word (stop 4), skipping both the random menu and the speaker name!
        AutoFocusStopCandidate[] mixedStops =
        [
            new(0, "Inventory", false, 0, 0, 2),
            new(1, "Talk", false, 1, 0, 3), // speaker name
            new(2, "Talk", true, 2, 0, 2),  // body: Unknown
            new(3, "Talk", true, 2, 2, 4),  // body: known
            new(4, "Talk", true, 2, 4, 6),  // body: i+1
        ];
        var picked = HighlightAnalysis.FindAutoFocusStop(mixedStops, t => t switch
        {
            0 => [new TextHighlightSpan(0, 2, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)],
            1 => [new TextHighlightSpan(0, 3, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)],
            2 => [new TextHighlightSpan(0, 2, WordHighlightKind.Unknown, 0xFF7B6BFFu, HighlightDrawStyle.Underline),
                  new TextHighlightSpan(4, 6, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)],
            _ => [],
        });
        check(picked == 4, "controller auto-focus picks the i+1 word in Talk body, skipping menus and speaker names");

        // Case 2: Only random menus open (Inventory, Journal, ItemDetail) -> must NEVER auto-focus!
        AutoFocusStopCandidate[] menuOnly =
        [
            new(0, "Inventory", false, 0, 0, 2),
            new(1, "Journal", false, 1, 0, 2),
            new(2, "ItemDetail", false, 2, 0, 2),
        ];
        var menuPick = HighlightAnalysis.FindAutoFocusStop(menuOnly, _ =>
            [new TextHighlightSpan(0, 2, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)]);
        check(menuPick is null, "controller auto-focus never jumps into random menus or tooltips");

        // Case 3: Talk has no unknown words, random menu DOES -> returns null instead of jumping off Talk into menu!
        AutoFocusStopCandidate[] cleanTalkWithMenu =
        [
            new(0, "Inventory", false, 0, 0, 2),
            new(1, "Talk", true, 1, 0, 2),
        ];
        var cleanPick = HighlightAnalysis.FindAutoFocusStop(cleanTalkWithMenu, t => t == 0
            ? [new TextHighlightSpan(0, 2, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)]
            : []);
        check(cleanPick is null, "controller auto-focus stays off menus when dialogue has no highlighted words");

        // Case 4: Speech bubble (MiniTalk) with no Talk -> eligible text container!
        AutoFocusStopCandidate[] bubbleAndMenu =
        [
            new(0, "Inventory", false, 0, 0, 2),
            new(1, "MiniTalk", false, 1, 0, 2),
            new(2, "MiniTalk", false, 1, 2, 4),
        ];
        var bubblePick = HighlightAnalysis.FindAutoFocusStop(bubbleAndMenu, t => t == 1
            ? [new TextHighlightSpan(2, 4, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)]
            : [new TextHighlightSpan(0, 2, WordHighlightKind.IPlusOne, 0xFF38D4FFu, HighlightDrawStyle.Underline)]);
        check(bubblePick == 2, "controller auto-focus targets speech bubbles while still ignoring menus");

        // Case 5: Backlog takes priority over everything when open.
        AutoFocusStopCandidate[] backlogStops =
        [
            new(0, "Backlog", true, 0, 0, 2),
            new(1, "Backlog", true, 0, 3, 5),
        ];
        var backlogPick = HighlightAnalysis.FindAutoFocusStop(backlogStops, _ =>
            [new TextHighlightSpan(3, 5, WordHighlightKind.Unknown, 0xFF7B6BFFu, HighlightDrawStyle.Underline)]);
        check(backlogPick == 1, "controller auto-focus targets highlighted words in the dialogue backlog");

        check(GameUiHeuristics.TextFocusPriority("Backlog") == 0
              && GameUiHeuristics.TextFocusPriority("Talk") == 1
              && GameUiHeuristics.TextFocusPriority("TalkSubtitle") == 1
              && GameUiHeuristics.TextFocusPriority("_BattleTalk") == 1
              && GameUiHeuristics.TextFocusPriority("MiniTalk") == 2
              && GameUiHeuristics.TextFocusPriority("Balloon_1") == 2
              && GameUiHeuristics.TextFocusPriority("Inventory") < 0
              && GameUiHeuristics.TextFocusPriority("Journal") < 0,
            "TextFocusPriority classifies dialogue/backlog/bubbles as eligible and menus as ineligible");
    }

    private static async Task CheckJitenClientAndBatchingAsync(Action<bool, string> check)
    {
        var parseCalls = 0;
        var lastApiKey = string.Empty;
        var force429 = false;
        var stateUpdates = new List<(int WordId, int ReadingIndex, string State)>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();

        app.MapPost("/api/reader/ping", (HttpRequest req) =>
        {
            lastApiKey = req.Headers["X-Api-Key"].ToString();
            if (lastApiKey != "valid-jiten-key") return Results.StatusCode(401);
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/srs/set-vocabulary-state", async (HttpRequest req) =>
        {
            lastApiKey = req.Headers["X-Api-Key"].ToString();
            if (lastApiKey != "valid-jiten-key") return Results.StatusCode(401);
            var body = await JsonNode.ParseAsync(req.Body);
            lock (stateUpdates)
            {
                stateUpdates.Add((
                    JsonUtil.Int(body?["wordId"]),
                    JsonUtil.Int(body?["readingIndex"]),
                    JsonUtil.Str(body?["state"])));
            }
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/reader/parse", async (HttpRequest req) =>
        {
            lastApiKey = req.Headers["X-Api-Key"].ToString();
            if (lastApiKey != "valid-jiten-key") return Results.StatusCode(401);
            if (force429)
            {
                req.HttpContext.Response.Headers.RetryAfter = "5";
                return Results.StatusCode(429);
            }
            Interlocked.Increment(ref parseCalls);
            var body = await JsonNode.ParseAsync(req.Body);
            var texts = (body?["text"] as JsonArray ?? []).Select(static n => n?.ToString() ?? string.Empty).ToArray();
            var allTokens = new JsonArray();
            var vocab = new JsonArray
            {
                new JsonObject
                {
                    ["wordId"] = 501,
                    ["readingIndex"] = 0,
                    ["spelling"] = "冒険",
                    ["reading"] = "ぼうけん",
                    ["frequencyRank"] = 3200,
                    ["knownState"] = new JsonArray(0), // New
                    ["partsOfSpeech"] = new JsonArray("Noun"),
                },
                new JsonObject
                {
                    ["wordId"] = 502,
                    ["readingIndex"] = 0,
                    ["spelling"] = "世界",
                    ["reading"] = "せかい",
                    ["frequencyRank"] = 450,
                    ["knownState"] = new JsonArray(2), // Mature (known)
                    ["partsOfSpeech"] = new JsonArray("Noun"),
                },
                new JsonObject
                {
                    ["wordId"] = 503,
                    ["readingIndex"] = 0,
                    ["spelling"] = "ドラ",
                    ["reading"] = "どら",
                    ["frequencyRank"] = 13442,
                    ["knownState"] = new JsonArray(0), // New
                    ["partsOfSpeech"] = new JsonArray("Noun"),
                },
            };

            foreach (var t in texts)
            {
                var row = new JsonArray();
                var idx1 = t.IndexOf("冒険", StringComparison.Ordinal);
                if (idx1 >= 0)
                    row.Add(new JsonObject { ["wordId"] = 501, ["readingIndex"] = 0, ["start"] = idx1, ["end"] = idx1 + 2, ["length"] = 2 });
                var idx2 = t.IndexOf("世界", StringComparison.Ordinal);
                if (idx2 >= 0)
                    row.Add(new JsonObject { ["wordId"] = 502, ["readingIndex"] = 0, ["start"] = idx2, ["end"] = idx2 + 2, ["length"] = 2 });
                var idx3 = t.IndexOf("ドラ", StringComparison.Ordinal);
                if (idx3 >= 0)
                    row.Add(new JsonObject { ["wordId"] = 503, ["readingIndex"] = 0, ["start"] = idx3, ["end"] = idx3 + 2, ["length"] = 2 });
                allTokens.Add(row);
            }

            return Results.Json(new JsonObject { ["tokens"] = allTokens, ["vocabulary"] = vocab, ["parseVersion"] = "test-v1" });
        });

        await app.StartAsync();
        try
        {
            var baseUrl = app.Urls.First();
            var apiKey = "bad-key";
            var syncKnownToJiten = false;
            var syncIgnoreToJiten = false;
            var ignoreKatakana = false;
            var persistedKnown = new List<string>();
            var persistedIgnored = new List<string>();
            var settings = new MiningHighlightSettings
            {
                Enabled = () => true,
                Source = () => VocabHighlightSource.Jiten,
                JitenApiUrl = () => baseUrl,
                JitenApiKey = () => apiKey,
                IgnoreKatakana = () => ignoreKatakana,
                SyncKnownToJiten = () => syncKnownToJiten,
                SyncIgnoreToJiten = () => syncIgnoreToJiten,
                InitialKnownWords = () => [],
                OnKnownWordsChanged = words => { persistedKnown = words.ToList(); },
                InitialIgnoredWords = () => ["パーティー"],
                OnIgnoredWordsChanged = words => { persistedIgnored = words.ToList(); },
            };
            using var anki = new AnkiConnect(() => "http://127.0.0.1:1");
            using var svc = new MiningHighlightService(settings, anki, _ => Task.FromResult<IReadOnlyList<WordSpan>>([]));

            // Invalid key ping returns 401 and flags rejected.
            var (badOk, _) = await svc.Jiten.PingAsync();
            check(!badOk && svc.Jiten.IsKeyRejected(), "Jiten client rejects invalid API keys without retrying endlessly");

            // Valid key ping succeeds and clears rejected state.
            apiKey = "valid-jiten-key";
            svc.NotifySettingsChanged();
            var (goodOk, _) = await svc.Jiten.PingAsync();
            check(goodOk && !svc.Jiten.IsKeyRejected() && lastApiKey == "valid-jiten-key",
                "Jiten client authenticates with X-Api-Key header on /api/reader/ping");

            // Two uncached strings (one with an FFXIV soft line wrap splitting 冒険 across \n) batch into ONE /api/reader/parse call!
            var line1 = "世界と冒険。";
            var line2 = "冒\n険の世界。";
            _ = svc.GetHighlights(line1);
            _ = svc.GetHighlights(line2);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (svc.GetHighlights(line1).Count == 0 || svc.GetHighlights(line2).Count == 0)
                await Task.Delay(20, deadline.Token);

            var h1 = svc.GetHighlights(line1);
            var h2 = svc.GetHighlights(line2);
            check(parseCalls == 1, "Jiten highlight service batches concurrent uncached texts into a single parse request");
            check(h1.Count == 1 && h1[0].Kind == WordHighlightKind.IPlusOne && h1[0].Start == 3 && h1[0].End == 5,
                "Jiten parse highlights only the unknown i+1 word and skips mature known words");
            check(h2.Count == 1 && h2[0].Kind == WordHighlightKind.IPlusOne && h2[0].Start == 0 && h2[0].End == 3,
                "Jiten parse maps line-wrapped FFXIV dialogue words back to original source UTF-16 offsets");

            // Mining the word locally immediately clears its highlight without another Jiten API call!
            svc.RecordMined("冒険", "ぼうけん");
            var afterMine = svc.GetHighlights(line1);
            check(afterMine.Count == 0 && parseCalls == 1,
                "mining a word immediately clears its highlight locally without re-querying Jiten");

            // Initial ignored katakana word preserves prolonged sound mark (ー).
            check(svc.IsWordIgnored("パーティー") && !svc.IsWordIgnored("パーティ"),
                "ignored-word normalization preserves katakana prolonged sound marks (ー)");

            // Katakana compound ignore (e.g. ドラヴァニア) suppresses Jiten sub-token ドラ inside ドラヴァニア without suppressing real ドラ elsewhere!
            var dravania = "ドラヴァニアの空";
            var dravaniaWrapped = "ドラ\nヴァニアの空";
            var mahjongDora = "ドラをめくる";
            _ = svc.GetHighlights(dravania);
            _ = svc.GetHighlights(dravaniaWrapped);
            _ = svc.GetHighlights(mahjongDora);
            using (var dl2 = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (svc.GetHighlights(dravania).Count == 0 || svc.GetHighlights(dravaniaWrapped).Count == 0 || svc.GetHighlights(mahjongDora).Count == 0)
                    await Task.Delay(20, dl2.Token);
            }

            svc.IgnoreWord("ドラヴァニア");
            check(svc.GetHighlights(dravania).Count == 0
                  && svc.GetHighlights(dravaniaWrapped).Count == 0
                  && svc.GetHighlights(mahjongDora).Count == 1
                  && persistedIgnored.Contains("ドラヴァニア"),
                "ignoring a katakana compound (ドラヴァニア) suppresses its mis-split sub-token (ドラ) even across line wraps without suppressing standalone ドラ");

            // Direct ignore with Jiten blacklist sync enabled clears standalone ドラ and calls /api/srs/set-vocabulary-state.
            syncIgnoreToJiten = true;
            var toggledOn = svc.ToggleIgnoreWord("ドラ", "どら");
            check(toggledOn && svc.GetHighlights(mahjongDora).Count == 0,
                "toggling ignore on a word immediately suppresses its highlight locally");

            using (var dl3 = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                while (true)
                {
                    lock (stateUpdates) { if (stateUpdates.Count >= 1) break; }
                    await Task.Delay(20, dl3.Token);
                }
            }
            var toggledOff = svc.ToggleIgnoreWord("ドラ", "どら");
            check(!toggledOff && svc.GetHighlights(mahjongDora).Count == 1,
                "toggling ignore off restores the word highlight immediately");

            using (var dl4 = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                while (true)
                {
                    lock (stateUpdates) { if (stateUpdates.Count >= 2) break; }
                    await Task.Delay(20, dl4.Token);
                }
            }
            lock (stateUpdates)
            {
                check(stateUpdates.Count == 2
                      && stateUpdates[0] == (503, 0, "blacklist-add")
                      && stateUpdates[1] == (503, 0, "blacklist-remove"),
                    "optional Jiten blacklist sync posts blacklist-add and blacklist-remove to /api/srs/set-vocabulary-state");
            }

            // Marking a word as Known suppresses its highlight, syncs neverForget-add / neverForget-remove to Jiten when enabled,
            // and mutually clears it from the Ignored list if present.
            syncKnownToJiten = true;
            svc.IgnoreWord("ドラ", "どら");
            var knownOn = svc.ToggleKnownWord("ドラ", "どら");
            check(knownOn && svc.IsWordMarkedKnown("ドラ") && !svc.IsWordIgnored("ドラ")
                  && svc.GetHighlights(mahjongDora).Count == 0 && persistedKnown.Contains("ドラ"),
                "marking a word as Known clears its highlight, persists it, and removes it from Ignored");

            using (var dl5 = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                while (true)
                {
                    lock (stateUpdates) { if (stateUpdates.Any(u => u == (503, 0, "neverForget-add"))) break; }
                    await Task.Delay(20, dl5.Token);
                }
            }
            var knownOff = svc.ToggleKnownWord("ドラ", "どら");
            check(!knownOff && !svc.IsWordMarkedKnown("ドラ") && svc.GetHighlights(mahjongDora).Count == 1,
                "toggling Known off restores the word highlight immediately");

            using (var dl6 = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                while (true)
                {
                    lock (stateUpdates) { if (stateUpdates.Any(u => u == (503, 0, "neverForget-remove"))) break; }
                    await Task.Delay(20, dl6.Token);
                }
            }
            lock (stateUpdates)
            {
                check(stateUpdates.Any(u => u == (503, 0, "neverForget-add"))
                      && stateUpdates.Any(u => u == (503, 0, "neverForget-remove")),
                    "optional Jiten Known sync posts neverForget-add and neverForget-remove to /api/srs/set-vocabulary-state");
            }

            // With IgnoreKatakana enabled, katakana-only UI text is never queued or sent to Jiten at all!
            ignoreKatakana = true;
            svc.NotifySettingsChanged();
            var callsBeforeKata = parseCalls;
            var kataOnlySpans = svc.GetHighlights("イシュガルド");
            svc.Prewarm("リムサ・ロミンサ");
            await Task.Delay(150);
            check(kataOnlySpans.Count == 0 && !svc.IsPending("イシュガルド") && !svc.IsPending("リムサ・ロミンサ") && parseCalls == callsBeforeKata,
                "IgnoreKatakana completely skips queueing or sending katakana-only text blocks to Jiten");
            check(svc.GetHighlights(mahjongDora).Count == 0,
                "IgnoreKatakana also suppresses katakana tokens inside mixed-script sentences");
            ignoreKatakana = false;
            svc.NotifySettingsChanged();

            // 429 Retry-After sets rate-limit backoff cleanly.
            force429 = true;
            var rateLimitedReply = await svc.Jiten.ParseBatchAsync(["新しい文章"]);
            check(rateLimitedReply is null && svc.Jiten.IsRateLimited,
                "Jiten client honors HTTP 429 Retry-After backoff");
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
