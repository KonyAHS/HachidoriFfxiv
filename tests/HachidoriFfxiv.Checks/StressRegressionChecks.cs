using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HachidoriFfxiv;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Stats;
using HachidoriFfxiv.WebView;

/// <summary>Regression checks for configuration-switching, artifact cleanup, and race-condition stress scenarios.</summary>
static class StressRegressionChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hachidori-stress-checks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            await CheckStandaloneDefaultAudioAsync(tempRoot, check);
            await CheckMixedResolutionAnimationAsync(check);
            await CheckMultiProfileAndLiveStandaloneAnkiAsync(tempRoot, check);
            CheckYomitanIncompleteImport(check);
            await CheckStatsClearAllRaceAndDisabledSqliteExportAsync(tempRoot, check);
            await CheckBundleCustomPathAndOldDirExclusionAsync(tempRoot, check);
            CheckWebBridgeAutoHideAndVolume(check);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static async Task CheckStandaloneDefaultAudioAsync(string tempRoot, Action<bool, string> check)
    {
        var store = new OfflineStore(Path.Combine(tempRoot, "offline-audio"));
        var snap = StandaloneDictionaries.BuildEffectiveSnapshot(store, new StandaloneAnkiConfig(), true, "http://127.0.0.1:8765", "");
        var audioSources = snap["options"]?["audioSources"] as JsonArray;
        var requests = 0;
        using var http = new HttpClient(new StubAudioHandler(() => requests++, [0xFF, 0xFB, 0x90, 0x64]));
        var file = await OfflineAudio.FetchFileAsync(http, audioSources, "冒険者", "ぼうけんしゃ", CancellationToken.None);
        check(audioSources?[0]?["type"]?.ToString() == "custom" && requests == 1 && file is { Data.Length: 4 },
            "standalone default pronunciation source uses custom type and fetches audio");

        // Also ensure legacy snapshots persisted with type="url" still work.
        var legacySources = new JsonArray(new JsonObject
        {
            ["type"] = "url",
            ["enabled"] = true,
            ["url"] = "https://example.invalid/audio?term={term}&reading={reading}",
        });
        var legacyFile = await OfflineAudio.FetchFileAsync(http, legacySources, "冒険者", "ぼうけんしゃ", CancellationToken.None);
        check(legacyFile is { Data.Length: 4 }, "offline audio accepts legacy url source type");
    }

    private static async Task CheckMixedResolutionAnimationAsync(Action<bool, string> check)
    {
        var frames = new List<GifFrame>
        {
            new(new byte[32 * 18 * 4], 32, 18),
            new(new byte[16 * 10 * 4], 16, 10),
            new(new byte[16 * 10 * 4], 16, 10),
        };
        var (data, ext, _) = await AnimationEncoder.EncodeAsync(frames, 12, AnimationFormat.Gif, null, 32, 75, CancellationToken.None);
        check(ext == "gif" && data.Length > 10, "animation encoder handles mixed-resolution frames without crashing after GifWidth switch");
    }

    private static async Task CheckMultiProfileAndLiveStandaloneAnkiAsync(string tempRoot, Action<bool, string> check)
    {
        var store = new OfflineStore(Path.Combine(tempRoot, "offline-profiles"));
        store.SaveSnapshot(new JsonObject
        {
            ["options"] = new JsonObject
            {
                ["anki"] = new JsonObject
                {
                    ["url"] = "http://127.0.0.1:9999",
                    ["apiKey"] = "old-synced-key",
                    ["templates"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "synced-tpl",
                        ["deck"] = "SyncedDeck",
                        ["model"] = "SyncedModel",
                        ["duplicateBehavior"] = "overwrite",
                        ["fieldTemplates"] = new JsonObject { ["Word"] = "{expression}" },
                    }),
                },
                ["profiles"] = new JsonArray(new JsonObject
                {
                    ["id"] = "ja",
                    ["language"] = "ja",
                    ["options"] = new JsonObject
                    {
                        ["anki"] = new JsonObject
                        {
                            ["url"] = "http://127.0.0.1:9999",
                            ["templates"] = new JsonArray(new JsonObject
                            {
                                ["id"] = "profile-tpl",
                                ["deck"] = "ProfileDeck",
                                ["model"] = "ProfileModel",
                                ["duplicateBehavior"] = "overwrite",
                                ["fieldTemplates"] = new JsonObject { ["Word"] = "{expression}" },
                            }),
                        },
                    },
                }),
            },
        });

        var sa = new StandaloneAnkiConfig
        {
            PreferStandalone = true,
            Deck = "Parent::SubDeck",
            Model = "Lapis",
            DuplicateBehavior = "prevent",
            DuplicateScope = "deck-root",
            Fields = new Dictionary<string, string> { ["Expression"] = "{expression}" },
        };
        var effective = StandaloneDictionaries.BuildEffectiveSnapshot(store, sa, true, "http://127.0.0.1:8765", "new-key");
        using var http = new HttpClient();
        using var miner = new OfflineAnkiMiner(() => effective, () => null, http, isUsingOffline: () => false);
        var dupBehavior = miner.DuplicateBehaviorFor(StandaloneDictionaries.StandaloneTemplateId);
        var effectiveUrl = effective["options"]?["anki"]?["url"]?.ToString();
        var effectiveKey = effective["options"]?["anki"]?["apiKey"]?.ToString();
        check(dupBehavior == "prevent" && effectiveUrl == "http://127.0.0.1:8765" && effectiveKey == "new-key",
            "standalone Anki template overrides multi-profile synced snapshots and stale AnkiConnect URL/key");

        // AnkiNoteRenderer renders live-backend lookups cleanly when LocalEngine is null.
        var sampleReq = StandaloneAnkiTemplates.SamplePreviewRequest("FINAL FANTASY XIV");
        var templates = new Dictionary<string, FieldTemplate>
        {
            ["Expression"] = new("{expression}"),
            ["Glossary"] = new("{glossary-first}"),
        };
        var rendered = AnkiNoteRenderer.RenderFields(effective, sampleReq, templates, "[sound:test.mp3]", local: null, images: []);
        check(rendered["Expression"] == "冒険者" && rendered["Glossary"].Length > 0,
            "AnkiNoteRenderer renders standalone cards for live lookups without a loaded LocalEngine");
    }

    private static void CheckYomitanIncompleteImport(Action<bool, string> check)
    {
        var json = """
        {
          "profileCurrent": 0,
          "profiles": [
            {
              "name": "Default",
              "options": {
                "anki": {
                  "cardFormats": [
                    {
                      "name": "Vocab",
                      "deck": "",
                      "model": "",
                      "fields": { "Expression": { "value": "{expression}" } }
                    }
                  ]
                }
              }
            }
          ]
        }
        """;
        var parsed = YomitanSettingsImporter.Parse(json);
        var target = new StandaloneAnkiConfig
        {
            PreferStandalone = false,
            Deck = "ExistingDeck",
            Model = "OldModel",
            Fields = new() { ["OldField"] = "{reading}" },
        };
        var applied = YomitanSettingsImporter.ApplyToStandalone(parsed, target);
        check(!applied && !target.PreferStandalone && target.Model == string.Empty,
            "incomplete Yomitan import does not enable PreferStandalone or mix new fields with a stale model");
    }

    private static async Task CheckStatsClearAllRaceAndDisabledSqliteExportAsync(string tempRoot, Action<bool, string> check)
    {
        var statsDir = Path.Combine(tempRoot, "stats-race");
        var writeSqlite = true;
        var segEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var segRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var tracker = new StatsTracker(
            statsDir,
            async _ =>
            {
                segEntered.TrySetResult();
                await segRelease.Task;
                return (IReadOnlyList<WordSpan>)[new WordSpan(0, 3)];
            },
            options: new StatsTrackerOptions
            {
                WriteHistoryCsv = () => true,
                WriteTidepoolSqlite = () => writeSqlite,
            });

        tracker.RecordLine("Talk", "アリゼー", "冒険者よ、よく来たな！", DateTime.UtcNow);
        await segEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        tracker.Flush(); // Ensure hachidori-ffxiv-log.sqlite exists on disk before ClearAll
        tracker.ClearAll();
        segRelease.TrySetResult();
        await Task.Delay(150);

        var snapAfterClear = tracker.GetSnapshot(StatsRange.AllTime);
        check(snapAfterClear.TopParsedWords.Count == 0,
            "StatsTracker.ClearAll discards in-flight ParseWorker results instead of resurrecting cleared words");

        if (NativeSqlite.IsAvailable)
        {
            writeSqlite = false;
            tracker.RecordLine("Talk", "アルフィノ", "新たな冒険が始まるのだ。", DateTime.UtcNow);
            var exportedDb = tracker.ExportTidepoolSqlite(Path.Combine(tempRoot, "stats-export"));
            using var verifyTracker = new StatsTracker(Path.Combine(tempRoot, "stats-verify"), _ => Task.FromResult<IReadOnlyList<WordSpan>>([]));
            var imported = verifyTracker.ImportFromFile(exportedDb);
            check(imported.ImportedLines == 1,
                "StatsTracker.ExportTidepoolSqlite falls back to recent dialogue when live SQLite logging is disabled");
        }
    }

    private static void WriteMinimalBundle(string dir, string version)
    {
        Directory.CreateDirectory(Path.Combine(dir, "render"));
        Directory.CreateDirectory(Path.Combine(dir, "vendor", "themes"));
        File.WriteAllText(Path.Combine(dir, "manifest.json"), $$"""{"name":"Hachidori","version":"{{version}}"}""");
        File.WriteAllText(Path.Combine(dir, "content.js"), "// content");
        File.WriteAllText(Path.Combine(dir, "theme-host.js"), "// theme-host");
        File.WriteAllText(Path.Combine(dir, "render", "popup.js"), "// popup");
        File.WriteAllText(Path.Combine(dir, "render", "glossary.js"), "// glossary");
        File.WriteAllText(Path.Combine(dir, "render", "reader.css"), "/* css */");
        File.WriteAllText(Path.Combine(dir, "vendor", "themes", "index.json"), """{"themes":[]}""");
    }

    private static async Task CheckBundleCustomPathAndOldDirExclusionAsync(string tempRoot, Action<bool, string> check)
    {
        var customDir = Path.Combine(tempRoot, "custom-ext");
        WriteMinimalBundle(customDir, "9.9.9-dev");

        using var mgr = new HachidoriBundleManager(Path.Combine(tempRoot, "bundles"));
        var changedCount = 0;
        mgr.BundleChanged += () => changedCount++;
        var ok = await mgr.EnsureBundleAsync(targetVersion: "1.2.0", customExtensionPath: customDir, allowNetwork: false, force: true);
        check(ok && mgr.ActiveVersion == "9.9.9-dev" && mgr.ActiveSource == "custom-path" && changedCount == 1,
            "HachidoriBundleManager honors explicit customExtensionPath even when version differs from host");

        // Re-syncing the same version with force=true still notifies BundleChanged so WebView reloads edited files.
        var okReload = await mgr.EnsureBundleAsync(targetVersion: "1.2.0", customExtensionPath: customDir, allowNetwork: false, force: true);
        check(okReload && changedCount == 2,
            "HachidoriBundleManager force reload notifies BundleChanged even when version is unchanged");

        // Orphaned .old-* directories are pruned on startup and never activated on fallback.
        var versionsDir = Path.Combine(tempRoot, "bundles-old", "versions");
        var v1OldDir = Path.Combine(versionsDir, "2.0.0.old-deadbeef");
        WriteMinimalBundle(v1OldDir, "2.0.0");

        using var mgrOld = new HachidoriBundleManager(Path.Combine(tempRoot, "bundles-old"));
        check(!Directory.Exists(v1OldDir) && mgrOld.ActivePath is null,
            "HachidoriBundleManager prunes orphaned .old-* bundle directories and never activates them");
    }

    private static void CheckWebBridgeAutoHideAndVolume(Action<bool, string> check)
    {
        var opts = new WebBridgeOptions
        {
            AutoHideRootPopup = false,
            HideDelaySeconds = 0.25f,
            AudioVolume = 0.65f,
        };
        var bridge = new HachidoriWebBridge(() => opts, new DummyWebBackend());
        var projected = bridge.BuildProjectedSnapshot(new JsonObject());
        var delay = projected["options"]?["popupHideDelayMs"]?.GetValue<int>();
        var vol = projected["options"]?["audioVolume"]?.GetValue<int>();
        check(delay == 86_400_000 && vol == 65,
            "HachidoriWebBridge disables mouse-leave hide delay when AutoHideRootPopup is false and projects audioVolume");
    }

    private sealed class StubAudioHandler(Action onSend, byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
            return Task.FromResult(resp);
        }
    }

    private sealed class DummyWebBackend : IHachidoriWebBackend
    {
        public JsonObject Snapshot => new();
        public bool CanCaptureScreenshot => false;
        public bool CanAttachMedia => false;
        public bool NpcPicturesAvailable => false;
        public Task<JsonObject> SendRuntimeMessageAsync(string target, string type, JsonObject message, CancellationToken ct) =>
            Task.FromResult(new JsonObject());
        public Task<ScreenshotMedia?> CaptureScreenshotAsync(long? lineId, string? sentence, CancellationToken ct) =>
            Task.FromResult<ScreenshotMedia?>(null);
        public Task<JsonObject> SubmitAnkiAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct) =>
            Task.FromResult(new JsonObject());
        public Task<string?> AttachPostMineMediaAsync(long noteId, string sentence, string? screenshotFilename, long? lineId, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public void RecordLookup(JsonObject lookupReply) { }
        public void RecordMinedCard(long noteId, JsonObject miningRequest, string sentence, bool hasScreenshot) { }
    }
}
