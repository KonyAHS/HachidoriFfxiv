using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using HachidoriFfxiv;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using HachidoriFfxiv.Stats;
using HachidoriFfxiv.WebView;

/// <summary>
/// Regression checks for security hardening across WebView2 host/bridge, bundle downloads,
/// offline path confinement, URL scheme validation, SSRF guards, and diagnostic redaction.
/// </summary>
internal static class SecurityChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await CheckWebViewBoundariesAsync(check);
        CheckBundleAndFfmpegSafety(check);
        await CheckBundleReleasesAsync(check);
        CheckPopupNetworkPolicy(check);
        CheckStoredKeys(check);
        CheckCodexOptions(check);
        CheckOfflinePathConfinement(check);
        CheckUrlAndAnkiSanitization(check);
        CheckOfflineAudioSsrfHelpers(check);
        CheckDiagnosticRedaction(check);
    }

    private static async Task CheckWebViewBoundariesAsync(Action<bool, string> check)
    {
        check(WebViewPopupHost.IsTrustedHostUrl("https://ffxiv-host.local/host.html")
              && WebViewPopupHost.IsTrustedHostUrl("https://ffxiv-host.local/host.html?_hdv=1")
              && !WebViewPopupHost.IsTrustedHostUrl("http://ffxiv-host.local/host.html")
              && !WebViewPopupHost.IsTrustedHostUrl("https://evil.example/host.html")
              && !WebViewPopupHost.IsTrustedHostUrl("https://ffxiv-host.local/other.html")
              && !WebViewPopupHost.IsTrustedHostUrl("https://user:pass@ffxiv-host.local/host.html")
              && !WebViewPopupHost.IsTrustedHostUrl("javascript:alert(1)"),
            "WebView2 host origin check accepts only the embedded HTTPS host.html document");

        var asm = typeof(WebViewPopupHost).Assembly;
        static string ReadAsset(Assembly a, string file)
        {
            using var s = a.GetManifestResourceStream($"HachidoriFfxiv.WebView.Assets.{file}")!;
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        }
        var hostHtml = ReadAsset(asm, "host.html");
        var bridgeJs = ReadAsset(asm, "ffxiv-bridge.js");
        var overlayJs = ReadAsset(asm, "overlay-mode.js");
        check(hostHtml.Contains("Content-Security-Policy", StringComparison.Ordinal)
              && !hostHtml.Contains("unsafe-eval", StringComparison.OrdinalIgnoreCase)
              && !bridgeJs.Contains("new Function", StringComparison.Ordinal)
              && overlayJs.Contains("customJavaScript: false", StringComparison.Ordinal)
              && overlayJs.Contains("pageWorldUserScripts: false", StringComparison.Ordinal),
            "WebView2 embedded assets enforce CSP without unsafe-eval and disable page-world user scripts");

        var rawSnapshot = JsonNode.Parse("""
        {
          "options": {
            "anki": {
              "url": "http://127.0.0.1:8765",
              "apiKey": "super-secret-anki-key"
            },
            "profiles": [
              {
                "id": "ja",
                "options": {
                  "anki": { "apiKey": "profile-secret-key" }
                }
              }
            ],
            "userScripts": [
              { "id": "evil", "js": "alert(1)" }
            ]
          }
        }
        """)!.AsObject();

        var backend = new DummyBackend(rawSnapshot);
        var bridge = new HachidoriWebBridge(() => new WebBridgeOptions(), backend);
        var projected = bridge.BuildProjectedSnapshot();
        var projectedJson = projected.ToJsonString();
        check(!projectedJson.Contains("super-secret-anki-key", StringComparison.Ordinal)
              && !projectedJson.Contains("profile-secret-key", StringComparison.Ordinal)
              && !projectedJson.Contains("userScripts", StringComparison.Ordinal)
              && rawSnapshot["options"]?["anki"]?["apiKey"]?.ToString() == "super-secret-anki-key",
            "WebView2 snapshot projection strips Anki API keys and userScripts without mutating host snapshot");

        check(HachidoriWebBridge.IsAllowedRpc("hoshidicts-offscreen", "hd_lookup")
              && HachidoriWebBridge.IsAllowedRpc("hachidori-anki", "hd_anki_submit")
              && !HachidoriWebBridge.IsAllowedRpc("hoshidicts-offscreen", "hd_remove")
              && !HachidoriWebBridge.IsAllowedRpc("hoshidicts-worker", "hd_import_begin")
              && !HachidoriWebBridge.IsAllowedRpc("hoshidicts-worker", "hd_options_write")
              && !HachidoriWebBridge.IsAllowedRpc("unknown-target", "hd_lookup"),
            "WebView2 RPC allowlist permits popup/mining calls and blocks administrative host actions");

        var blockedReply = await bridge.HandleRpcAsync(new JsonObject
        {
            ["target"] = "hoshidicts-offscreen",
            ["type"] = "hd_remove",
            ["requestId"] = "blocked-1",
            ["title"] = "JMdict",
        });
        check(blockedReply["ok"]?.GetValue<bool>() == false && backend.ForwardedCount == 0,
            "WebView2 bridge rejects disallowed RPCs before reaching the backend");
    }

    private static void CheckBundleAndFfmpegSafety(Action<bool, string> check)
    {
        check(HachidoriBundleManager.CleanVersion("v0.5.2") == "0.5.2"
              && HachidoriBundleManager.CleanVersion("..") is null
              && HachidoriBundleManager.CleanVersion(".") is null
              && HachidoriBundleManager.CleanVersion("../escape") is null
              && HachidoriBundleManager.CleanVersion("0.5.2/../../x") is null,
            "bundle version parser rejects dot-segment and path-traversal values");

        var rejectedSanitize = false;
        try { _ = HachidoriBundleManager.SanitizeVersionFolder(".."); }
        catch (InvalidOperationException) { rejectedSanitize = true; }
        check(rejectedSanitize, "SanitizeVersionFolder refuses dot-only traversal names");

        check(HachidoriBundleManager.IsAllowedGitHubDownloadUrl("https://github.com/bee-san/hachidori/releases/download/v0.5.2/hachidori-chrome.zip")
              && HachidoriBundleManager.IsAllowedGitHubDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/123")
              && !HachidoriBundleManager.IsAllowedGitHubDownloadUrl("http://github.com/bee-san/hachidori/releases/download/v0.5.2/a.zip")
              && !HachidoriBundleManager.IsAllowedGitHubDownloadUrl("https://evil.example/hachidori-chrome.zip")
              && !HachidoriBundleManager.IsAllowedGitHubDownloadUrl("https://user:pass@github.com/a.zip"),
            "bundle downloader allows only HTTPS GitHub release hosts");

        var temp = Path.Combine(Path.GetTempPath(), "hachidori-sec-bundle-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var mgr = new HachidoriBundleManager(temp);
            using var badVerZip = new MemoryStream();
            using (var zip = new ZipArchive(badVerZip, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, string text)
                {
                    using var w = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
                    w.Write(text);
                }
                Add("manifest.json", """{"manifest_version":3,"name":"Hachidori","version":".."}""");
                Add("content.js", "// ok");
                Add("theme-host.js", "// ok");
                Add("render/popup.js", "// ok");
                Add("render/glossary.js", "// ok");
                Add("render/reader.css", "");
                Add("vendor/themes/index.json", """{"themes":[]}""");
            }
            badVerZip.Position = 0;
            var threwBadVer = false;
            try { mgr.InstallFromZip(badVerZip); }
            catch (InvalidOperationException) { threwBadVer = true; }
            check(threwBadVer && !mgr.Ready, "bundle installer rejects manifest with '..' version traversal");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }

        check(Ffmpeg.IsAllowedDownloadUri(new Uri(Ffmpeg.ManagedDownloadUrl))
              && !Ffmpeg.IsAllowedDownloadUri(new Uri("http://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg.zip"))
              && !Ffmpeg.IsAllowedDownloadUri(new Uri("https://evil.example/ffmpeg.zip"))
              && !Ffmpeg.ManagedDownloadUrl.Contains("latest", StringComparison.Ordinal) && Ffmpeg.ManagedSha256 is { Length: 64 } pinned && pinned.All(char.IsAsciiHexDigitLower),
            "FFmpeg is downloaded as one fixed build with a known SHA-256, from trusted HTTPS hosts only");
    }

    /// <summary>A stand-in for GitHub that publishes one Hachidori release.</summary>
    private sealed class ReleaseServer(string tag, byte[] zip, string? digest) : HttpMessageHandler
    {
        public int Downloads { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpContent? content = null;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest", StringComparison.Ordinal) || path.EndsWith($"/releases/tags/{tag}", StringComparison.Ordinal))
            {
                var asset = new JsonObject { ["name"] = "hachidori-chrome.zip", ["browser_download_url"] = $"https://github.com/bee-san/hachidori/releases/download/{tag}/hachidori-chrome.zip" };
                if (digest is not null) asset["digest"] = digest;
                content = new StringContent(new JsonObject { ["tag_name"] = tag, ["assets"] = new JsonArray(asset) }.ToJsonString());
            }
            else if (path.Contains("/releases/download/", StringComparison.Ordinal)) { Downloads++; content = new ByteArrayContent(zip); }
            return Task.FromResult(new HttpResponseMessage(content is null ? System.Net.HttpStatusCode.NotFound : System.Net.HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    private static async Task CheckBundleReleasesAsync(Action<bool, string> check)
    {
        static byte[] Bundle(string version)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, text) in new[] { ("manifest.json", $$"""{"manifest_version":3,"name":"Hachidori","version":"{{version}}"}"""), ("content.js", "//"), ("theme-host.js", "//"), ("render/popup.js", "//"), ("render/glossary.js", "//"), ("render/reader.css", ""), ("vendor/themes/index.json", """{"themes":[]}""") })
                { using var w = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8); w.Write(text); }
            return ms.ToArray();
        }
        static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        async Task<(bool Ok, string? Active, string? Error, int Downloads)> Sync(string tag, byte[] zip, string? digest, string wanted, bool force, string? cached = null)
        {
            var temp = Path.Combine(Path.GetTempPath(), "hachidori-release-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var server = new ReleaseServer(tag, zip, digest);
                using var http = new HttpClient(server);
                using var mgr = new HachidoriBundleManager(temp, http);
                if (cached is not null) mgr.InstallFromZip(new MemoryStream(Bundle(cached)));
                var ok = await mgr.EnsureBundleAsync(wanted, force: force);
                return (ok, mgr.ActiveVersion, mgr.LastError, server.Downloads);
            }
            finally { try { Directory.Delete(temp, recursive: true); } catch { } }
        }

        var future = Bundle("99.0.0");
        var automatic = await Sync("99.0.0", future, Digest(future), "99.0.0", force: false);
        var kept = await Sync("99.0.0", future, Digest(future), "99.0.0", force: false, cached: HachidoriBundleManager.NewestReviewed);
        check(!automatic.Ok && automatic.Downloads == 0 && automatic.Active is null && kept is { Ok: true, Downloads: 0 } && kept.Active == HachidoriBundleManager.NewestReviewed,
            "a Hachidori release this plugin was not checked with is never installed automatically");
        var byHand = await Sync("99.0.0", future, Digest(future), "99.0.0", force: true);
        var tampered = await Sync("99.0.0", future, Digest(Bundle("98.0.0")), "99.0.0", force: true);
        var unsigned = await Sync("99.0.0", future, null, "99.0.0", force: true);
        check(byHand is { Ok: true, Active: "99.0.0", Downloads: 1 } && !tampered.Ok && !unsigned.Ok && unsigned.Downloads == 0,
            "syncing by hand installs a newer release only when it matches its published SHA-256");
        var (reviewed, hash) = HachidoriBundleManager.ReviewedReleases.First();
        check(HachidoriBundleManager.RequiredDigest(reviewed, Digest(Bundle(reviewed)), allowUnreviewed: true) == hash && HachidoriBundleManager.ReviewedReleases.Values.All(static h => h.Length == 64 && h.All(char.IsAsciiHexDigitLower)),
            "a checked Hachidori release must match the SHA-256 built into the plugin, whatever GitHub says");
    }

    private static void CheckStoredKeys(Action<bool, string> check)
    {
        const string key = "sk-test-鍵-0123456789";
        var stored = SecretText.Protect(key);
        check(stored != key && !stored.Contains("0123456789", StringComparison.Ordinal) && SecretText.Reveal(stored) == key && SecretText.Protect(key) == stored && SecretText.Protect(stored) == stored
              && SecretText.Reveal(key) == key && SecretText.Protect("") == "" && SecretText.Reveal(null) == "" && SecretText.Reveal("dpapi:AAAA") == "" && SecretText.Reveal("dpapi:not base64") == "",
            "API keys are encrypted for this Windows user, and plain keys from older versions still work");

        var temp = Path.Combine(Path.GetTempPath(), "hachidori-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            var snapshot = JsonNode.Parse("""{"options":{"popupTheme":"bee","anki":{"apiKey":"anki-secret-1"},"profiles":[{"options":{"anki":{"apiKey":"anki-secret-2"}}},{"options":{"anki":{}}}]}}""")!.AsObject();
            new OfflineStore(temp).SaveSnapshot(snapshot);
            var file = File.ReadAllText(Path.Combine(temp, "snapshot.json"));
            check(!file.Contains("anki-secret", StringComparison.Ordinal) && file.Contains("bee", StringComparison.Ordinal) && JsonNode.DeepEquals(new OfflineStore(temp).Snapshot, snapshot),
                "the saved offline settings hold no readable AnkiConnect key, and it is there again after a restart");
        }
        finally { try { Directory.Delete(temp, recursive: true); } catch { } }
    }

    private static void CheckCodexOptions(Action<bool, string> check)
    {
        const string help = "--web-search <MODE>\n --ignore-user-config\n --ignore-rules\n --disable <FEATURE>", features = "apps      stable   true\nshell_tool   stable   true\nunified_exec  stable  true\nsteer  removed  true\n";
        var options = string.Join(' ', CodexLockdown.For(help, features));
        var refused = 0;
        foreach (var (h, f) in new[] { (help, "apps stable true"), ("--disable <FEATURE>", features), ("", "") })
            try { CodexLockdown.For(h, f); } catch (InvalidOperationException) { refused++; }
        check(options == "--ignore-user-config --ignore-rules --web-search disabled --disable shell_tool --disable unified_exec --disable apps" && refused == 3,
            "Codex translates without tools or the user's own setup, and a version that cannot do that is refused");
    }

    private static void CheckPopupNetworkPolicy(Action<bool, string> check)
    {
        static JsonObject Source(string type, string url, bool enabled = true) => new() { ["id"] = url, ["type"] = type, ["url"] = url, ["enabled"] = enabled };
        var policy = new PopupNetworkPolicy();
        check(!policy.Allows("https://audio.example/a.mp3", "GET") && policy.Allows("https://hachidori.ffxiv.local/manifest.json", "GET") && policy.Allows("https://ffxiv-host.local/host.html", "GET")
              && policy.Allows("blob:https://ffxiv-host.local/1", "GET") && !policy.Allows("https://user:pw@ffxiv-host.local/host.html", "GET") && !policy.Allows("not a url", "GET"),
            "without audio sources the popup page reaches only the plugin's own files");
        policy.Use(new JsonObject
        {
            ["audioSources"] = new JsonArray(Source("custom", "https://audio.example/a?t={term}"), Source("custom", "https://off.example/a", enabled: false), Source("text-to-speech", "")),
            ["profiles"] = new JsonArray(new JsonObject { ["options"] = new JsonObject { ["audioSources"] = new JsonArray(Source("custom", "http://127.0.0.1:5050/?term={term}")) } }),
        });
        check(policy.Allows("https://audio.example/a?t=%E7%AB%9C", "GET") && policy.Allows("http://127.0.0.1:5050/?term=x", "GET")
              && policy.Allows("https://cdn.example/word.mp3", "GET", origin: "null") && !policy.Allows("https://cdn.example/word.mp3", "GET", origin: "https://ffxiv-host.local") && !policy.Allows("https://cdn.example/", "POST", origin: "null")
              && !policy.Allows("https://audio.example/a", "POST") && !policy.Allows("http://audio.example/a", "GET") && !policy.Allows("https://audio.example:8443/a", "GET")
              && !policy.Allows("http://127.0.0.1:8765/", "GET") && !policy.Allows("https://off.example/a", "GET") && !policy.Allows("https://audio.example.evil.example/a", "GET"),
            "the popup page reads from the user's enabled audio sources, including those of profiles, and cannot send data");
        policy.Use(new JsonObject { ["audioSources"] = new JsonArray(Source("custom-json", "https://list.example/?t={term}")) });
        check(policy.Allows("https://cdn.example/word.mp3", "GET") && !policy.Allows("https://cdn.example/word.mp3", "POST"),
            "a source that answers with a list may point at recordings on other sites");
    }

    private static void CheckOfflinePathConfinement(Action<bool, string> check)
    {
        var safeFolder = OfflineSync.SafeFolderName("../../etc/passwd", "deadbeef");
        check(!safeFolder.Contains("..", StringComparison.Ordinal)
              && !safeFolder.Contains('/', StringComparison.Ordinal)
              && !safeFolder.Contains('\\', StringComparison.Ordinal)
              && safeFolder.EndsWith("-deadbeef", StringComparison.Ordinal),
            "OfflineSync sanitizes remote dictionary IDs before creating folder names");

        var temp = Path.Combine(Path.GetTempPath(), "hachidori-sec-offline-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new OfflineStore(temp);
            var escapedPathThrew = false;
            try
            {
                _ = store.PathOf(new OfflineDictionary { Id = "x", Title = "x", Revision = "1", Folder = "..\\escape" });
            }
            catch (OfflineEngineException) { escapedPathThrew = true; }
            check(escapedPathThrew, "OfflineStore.PathOf rejects manifest folder entries that escape dictionaries directory");

            var staged = Path.Combine(temp, "staged");
            var child = Path.Combine(staged, "safe-dict");
            var outside = Path.Combine(temp, "outside");
            Directory.CreateDirectory(child);
            Directory.CreateDirectory(outside);
            var resolved = StandaloneDictionaries.ResolveStagedPackageDir(staged, "../outside");
            check(string.Equals(Path.GetFullPath(resolved), Path.GetFullPath(child), StringComparison.OrdinalIgnoreCase),
                "StandaloneDictionaries ignores traversal titles and stays within staging directory");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    private static void CheckUrlAndAnkiSanitization(Action<bool, string> check)
    {
        var req = new JsonObject
        {
            ["term"] = new JsonObject { ["expression"] = "猫", ["reading"] = "ねこ", ["glossaries"] = new JsonArray() },
            ["pageUrl"] = "javascript:alert(1)",
        };
        var renderedBad = AnkiFields.Build(req, new Dictionary<string, FieldTemplate>
        {
            ["Url"] = new("{url}"),
            ["Plain"] = new("{url-plain}"),
        }, _ => string.Empty);
        check(renderedBad["Url"] == string.Empty && renderedBad["Plain"] == "javascript:alert(1)",
            "Anki {url} marker refuses javascript: links while preserving escaped plain text");

        req["pageUrl"] = "https://example.com/page?a=1&b=2";
        var renderedGood = AnkiFields.Build(req, new Dictionary<string, FieldTemplate> { ["Url"] = new("{url}") }, _ => string.Empty);
        check(renderedGood["Url"].StartsWith("<a href=\"https://example.com/page?a=1&amp;b=2\">", StringComparison.Ordinal),
            "Anki {url} marker still renders valid HTTPS links");

        var gsmBad = GsmAnkiImporter.Parse("""
        {
          "current_profile": "Default",
          "configs": {
            "Default": {
              "anki": { "url": "javascript:alert(1)", "deck": "JP", "note_type": "Mining" }
            }
          }
        }
        """);
        var yomitanBad = YomitanSettingsImporter.Parse("""
        {
          "profiles": [{
            "name": "Default",
            "options": {
              "anki": { "server": "file:///C:/Windows/win.ini" }
            }
          }]
        }
        """);
        check(gsmBad.AnkiConnectUrl == string.Empty && yomitanBad.AnkiConnectUrl == string.Empty,
            "GSM and Yomitan importers reject non-HTTP(S) AnkiConnect URL schemes");

        var (okPush, msgPush) = EcosystemStatsCodec.PushToGsmAsync("file:///C:/temp", "unused.csv").GetAwaiter().GetResult();
        check(!okPush && msgPush.Contains("http://", StringComparison.OrdinalIgnoreCase),
            "EcosystemStatsCodec.PushToGsmAsync rejects non-HTTP(S) GSM base URLs");
    }

    private static void CheckOfflineAudioSsrfHelpers(Action<bool, string> check)
    {
        check(OfflineAudio.IsLocalOrPrivateUri(new Uri("http://127.0.0.1:8765/"))
              && OfflineAudio.IsLocalOrPrivateUri(new Uri("http://localhost:11434/"))
              && OfflineAudio.IsLocalOrPrivateUri(new Uri("http://[::1]:8765/"))
              && OfflineAudio.IsLocalOrPrivateUri(new Uri("http://169.254.169.254/latest/meta-data/"))
              && OfflineAudio.IsLocalOrPrivateUri(new Uri("http://192.168.1.50/audio.mp3"))
              && OfflineAudio.IsLocalOrPrivateUri(new Uri("http://10.0.0.5/audio.mp3"))
              && !OfflineAudio.IsLocalOrPrivateUri(new Uri("https://assets.languagepod101.com/dictionary/japanese/audiomp3.php")),
            "OfflineAudio classifies loopback, link-local, and RFC1918 targets as private for SSRF defense");
    }

    private static void CheckDiagnosticRedaction(Action<bool, string> check)
    {
        var input = "Authorization: DeepL-Auth-Key abcdef1234567890 key1=gsk_1234567890abcdefghij key2=12345678-1234-1234-1234-1234567890ab:fx";
        var redacted = DiagnosticLog.Redact(input);
        check(!redacted.Contains("abcdef1234567890", StringComparison.Ordinal)
              && !redacted.Contains("gsk_1234567890abcdefghij", StringComparison.Ordinal)
              && !redacted.Contains("12345678-1234-1234-1234-1234567890ab:fx", StringComparison.Ordinal),
            "DiagnosticLog.Redact strips DeepL-Auth-Key headers, DeepL :fx keys, and Groq gsk_ keys");
    }

    private sealed class DummyBackend(JsonObject snapshot) : IHachidoriWebBackend
    {
        public int ForwardedCount { get; private set; }
        public JsonObject Snapshot { get; } = snapshot;
        public bool CanCaptureScreenshot => false;
        public bool CanAttachMedia => false;
        public bool NpcPicturesAvailable => false;

        public Task<JsonObject> SendRuntimeMessageAsync(string target, string type, JsonObject message, CancellationToken ct)
        {
            ForwardedCount++;
            return Task.FromResult(new JsonObject { ["ok"] = true });
        }

        public Task<ScreenshotMedia?> CaptureScreenshotAsync(long? lineId, string? sentence, CancellationToken ct) =>
            Task.FromResult<ScreenshotMedia?>(null);

        public Task<JsonObject> SubmitAnkiAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct) =>
            Task.FromResult(new JsonObject { ["ok"] = true });

        public Task<string?> AttachPostMineMediaAsync(long noteId, string sentence, string? screenshotFilename, long? lineId, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public void RecordLookup(JsonObject lookupReply) { }
        public void RecordMinedCard(long noteId, JsonObject miningRequest, string sentence, bool hasScreenshot) { }
    }
}
