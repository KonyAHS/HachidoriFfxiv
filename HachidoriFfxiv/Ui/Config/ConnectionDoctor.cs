using System.Net.Sockets;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.WebView;

namespace HachidoriFfxiv.Ui;

public enum DoctorSeverity { Ok, Info, Warn, Error }

public sealed record DoctorCheck(string Id, string Label, DoctorSeverity Severity, string Detail, string? ActionLabel = null, string? ActionId = null);

/// <summary>Live multi-hop diagnostic prober for the Setup tab ("Connection Doctor").</summary>
public sealed class ConnectionDoctor(Configuration config, HachidoriService service, Offline.OfflineMode? offline, MediaMiner media, WebViewPopupController? webView) : IDisposable
{
    private Task? activeRun;
    private DateTime lastRunUtc = DateTime.MinValue;
    private IReadOnlyList<DoctorCheck> checks = [];

    public bool Running => activeRun is { IsCompleted: false };
    public DateTime LastRunUtc => lastRunUtc;
    public IReadOnlyList<DoctorCheck> Checks => checks;
    public bool AnkiConnectOk { get; private set; }
    public string? AnkiConnectVersion { get; private set; }
    public bool RelayPortOpen { get; private set; }

    public DictionarySource EffectiveSource()
    {
        if (config.DictionarySource != DictionarySource.Auto) return config.DictionarySource;
        if (service.Link.Connected) return DictionarySource.HachidoriBrowser;
        if (offline is { Store.HasDictionaries: true } off && off.Store.Manifest.Dictionaries.Any(static d => !string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase)))
            return DictionarySource.HachidoriBrowser;
        return DictionarySource.BuiltIn;
    }

    public void EnsureFresh(TimeSpan? maxAge = null) { if (!Running && DateTime.UtcNow - lastRunUtc > (maxAge ?? TimeSpan.FromSeconds(15))) RunNow(); }
    public void RunNow() { if (!Running) activeRun = Task.Run(ProbeAllAsync); }

    private async Task ProbeAllAsync()
    {
        var results = new List<DoctorCheck>();
        var source = EffectiveSource();
        try
        {
            if (source == DictionarySource.HachidoriBrowser)
            {
                results.Add(service.Link.Connected
                    ? service.Link.DictionaryCount > 0
                        ? new("dicts", "Dictionaries", DoctorSeverity.Ok, $"Hachidori v{service.Link.HostVersion} ({service.Link.DictionaryCount} dicts)")
                        : new("dicts", "Dictionaries", DoctorSeverity.Warn, "Connected to Hachidori, but 0 dictionaries are imported.")
                    : service.UsingOffline && offline is { } off
                        ? new("dicts", "Dictionaries", DoctorSeverity.Ok, $"Offline copy active ({off.Store.Manifest.Dictionaries.Count} synced dicts)")
                        : new("dicts", "Dictionaries", DoctorSeverity.Error, "Hachidori extension is not linked yet.", "Reconnect", "reconnect"));

                RelayPortOpen = await ProbeTcpPortAsync(config.RelayHost, config.RelayPort).ConfigureAwait(false);
                results.Add(service.Link.Connected
                    ? new("relay", "Hachidori Relay", DoctorSeverity.Ok, $"Linked on {config.RelayHost}:{config.RelayPort}")
                    : RelayPortOpen
                        ? new("relay", "Hachidori Relay", DoctorSeverity.Warn, "Relay is listening; open Hachidori in your browser and enable Settings → Sharing.", "Reconnect", "reconnect")
                        : new("relay", "Hachidori Relay", DoctorSeverity.Warn, $"Not listening on :{config.RelayPort}. Open Anki with the Hachidori Relay add-on.", "Reconnect", "reconnect"));
            }
            else
            {
                results.Add(offline is { Ready: true } off
                    ? new("dicts", "Dictionaries", DoctorSeverity.Ok, $"Built-in engine ready ({off.Store.Manifest.Dictionaries.Count} dict{(off.Store.Manifest.Dictionaries.Count == 1 ? "" : "s")})")
                    : new("dicts", "Dictionaries", DoctorSeverity.Error, "No dictionaries imported yet. Import a Yomitan .zip or install JMdict above.", "Import .zip", "import-zip"));
            }

            (AnkiConnectOk, AnkiConnectVersion) = (false, null);
            try
            {
                var ver = await media.Anki.InvokeAsync("version", null, retryOnTransportError: false).ConfigureAwait(false);
                (AnkiConnectOk, AnkiConnectVersion) = (ver is not null, ver?.ToString());
                results.Add(new("anki", "AnkiConnect", DoctorSeverity.Ok, $"Connected (v{AnkiConnectVersion}) at {config.AnkiConnectUrl}"));
            }
            catch
            {
                results.Add(new("anki", "AnkiConnect", config.SetupStyle != SetupStyle.KeepGsm ? DoctorSeverity.Warn : DoctorSeverity.Info,
                    $"Not reachable at {config.AnkiConnectUrl}. Install AnkiConnect (2055492159) in Anki to mine cards.", "Get AnkiConnect", "open-ankiconnect"));
            }

            if (AnkiConnectOk && config.SetupStyle != SetupStyle.KeepGsm)
            {
                try
                {
                    var st = await service.AnkiStatusAsync().ConfigureAwait(false);
                    results.Add(st.Available
                        ? new("template", "Anki Template", DoctorSeverity.Ok, "Deck, note type, and fields are valid.")
                        : new("template", "Anki Template", DoctorSeverity.Warn, st.Error ?? "Configure your deck and note type in Mining.", "Map Fields", "open-mining"));
                }
                catch (Exception ex) { results.Add(new("template", "Anki Template", DoctorSeverity.Warn, $"Template check failed: {ex.Message}", "Map Fields", "open-mining")); }
            }

            if (media.FfmpegPath is { } ffmpeg)
            {
                var caps = Ffmpeg.Capabilities(ffmpeg);
                results.Add(new("ffmpeg", "FFmpeg", DoctorSeverity.Ok, $"Detected ({(caps.Av1 is not null ? "AVIF + WebP" : caps.Webp ? "WebP" : "basic")})"));
            }
            else if (config.CaptureGif && config.AnimationFormat != AnimationFormat.Gif)
                results.Add(new("ffmpeg", "FFmpeg", DoctorSeverity.Warn, "Not found — animated clips will fall back to GIF.", "Download FFmpeg", "download-ffmpeg"));

            results.Add(webView is { PlatformSupported: true }
                ? !config.UseWebViewPopup ? new("renderer", "Popup Renderer", DoctorSeverity.Info, "Built-in ImGui renderer")
                : webView.Active ? new("renderer", "Popup Renderer", DoctorSeverity.Ok, $"Hachidori Web v{webView.LoadedVersion}")
                : !webView.RuntimeAvailable ? new("renderer", "Popup Renderer", DoctorSeverity.Warn, "WebView2 Runtime missing — using built-in renderer.")
                : new("renderer", "Popup Renderer", DoctorSeverity.Info, $"Built-in fallback ({webView.StatusText}).", "Sync Web UI", "sync-webview")
                : new("renderer", "Popup Renderer", DoctorSeverity.Info, $"Built-in ImGui renderer ({PlatformInfo.Current.DisplayName})"));
        }
        finally { checks = results; lastRunUtc = DateTime.UtcNow; }
    }

    private static async Task<bool> ProbeTcpPortAsync(string host, int port)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            await tcp.ConnectAsync(string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host, port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch { return false; }
    }

    public void Dispose() { }
}
