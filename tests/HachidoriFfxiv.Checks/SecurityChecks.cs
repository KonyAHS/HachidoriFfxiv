using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using HachidoriFfxiv;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Hachidori;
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
              && Ffmpeg.IsAllowedDownloadUri(new Uri(Ffmpeg.ManagedChecksumUrl))
              && !Ffmpeg.IsAllowedDownloadUri(new Uri("http://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip"))
              && !Ffmpeg.IsAllowedDownloadUri(new Uri("https://evil.example/ffmpeg.zip")),
            "FFmpeg managed download restricts URLs and redirects to trusted HTTPS hosts");

        var sampleHash = new string('a', 64);
        var badHashThrew = false;
        try { _ = Ffmpeg.ParseSha256Hex("not-a-valid-sha256"); }
        catch (InvalidDataException) { badHashThrew = true; }
        check(Ffmpeg.ParseSha256Hex($"{sampleHash.ToUpperInvariant()}  ffmpeg-release-essentials.zip\n") == sampleHash && badHashThrew,
            "FFmpeg SHA-256 checksum parser validates 64-char hex digests");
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
