using System.IO.Compression;
using System.Security.Cryptography;

namespace HachidoriFfxiv.WebView;

public sealed record HachidoriThemeDescriptor(string Slug, string Name, string Description, IReadOnlyList<(string Id, string Name)> Variants);

/// <summary>Manages the runtime-updatable Hachidori Web frontend bundle cached under pluginConfig/hachidori-web.</summary>
public sealed partial class HachidoriBundleManager : IDisposable
{
    public const string DefaultRepository = "bee-san/hachidori";
    private const long MaxDownloadZipBytes = 64 * 1024 * 1024, MaxExtractFileBytes = 8 * 1024 * 1024, MaxExtractTotalBytes = 64 * 1024 * 1024, MaxManifestBytes = 256 * 1024;
    private const int MaxExtractFiles = 1024;
    private static readonly string[] RequiredFiles = ["manifest.json", "content.js", "theme-host.js", "render/popup.js", "render/glossary.js", "render/reader.css", "vendor/themes/index.json"];
    private static readonly string[] AllowedHosts = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com", "codeload.github.com"];
    private static readonly string[] ExcludedVendorFiles = ["vendor/gifenc.js", "vendor/lamejs.js", "vendor/zip.js", "vendor/hoshidicts.mjs", "vendor/hoshidicts-threaded.mjs", "vendor/hoshidicts-threaded-idbfs.mjs"];
    private static readonly string[] ExcludedVendorDirs = ["vendor/codemirror/", "vendor/mediabunny/", "vendor/kanjidic/", "vendor/kanwa/"];
    /// <summary>The releases this plugin version was checked with. Only these are ever installed without being asked for.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ReviewedReleases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["0.5.2"] = "e984e263de235529a2b7a94edbb16b5a14cbe073053635729dd5339dfe0a5571",
        ["0.6.0"] = "be74aa0b7855b5bbebe5205363ef29eeb1129754b8536ca0415b81a3dabb3c5d",
    };
    internal static string NewestReviewed { get; } = ReviewedReleases.Keys.MaxBy(Order)!;
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    [GeneratedRegex(@"[^A-Za-z0-9._-]")] private static partial Regex UnsafeFolderCharsRegex();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")] private static partial Regex ValidVersionRegex();
    [GeneratedRegex("^[a-p]{32}$")] private static partial Regex ChromeExtIdRegex();
    [GeneratedRegex(@":host\(\[data-hoshidicts-theme=""([a-z0-9-]+)""\]\)")] private static partial Regex ThemePaletteRegex();

    private readonly string rootDir, versionsDir, statePath;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly SemaphoreSlim syncLock = new(1, 1);
    private readonly object stateGate = new();
    private BundleState state = new();
    private IReadOnlyList<HachidoriThemeDescriptor> cachedThemes = [];
    private IReadOnlyList<string> cachedDefaultPalettes = [];
    private string? catalogLoadedForPath;
    private volatile bool readyCached;

    public HachidoriBundleManager(string rootDirectory, HttpClient? httpClient = null)
    {
        rootDir = rootDirectory;
        versionsDir = Path.Combine(rootDir, "versions");
        statePath = Path.Combine(rootDir, "state.json");
        if (httpClient is not null) { http = httpClient; ownsHttp = false; }
        else { http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) }; http.DefaultRequestHeaders.UserAgent.ParseAdd("HachidoriFfxiv/1.0"); ownsHttp = true; }
        LoadState();
        ResolveInitialActive();
    }

    public string? ActiveVersion { get; private set; }
    public string? ActivePath { get; private set; }
    public string ActiveSource { get; private set; } = string.Empty;
    public string? LastGoodVersion => state.LastGoodVersion;
    public DateTime? SyncedAt => state.SyncedAt;
    public bool Syncing { get; private set; }
    public string? LastError { get; private set; }
    public bool Ready => readyCached && ActivePath is not null;
    public event Action? BundleChanged;
    public IReadOnlyList<HachidoriThemeDescriptor> Themes { get { EnsureCatalogLoaded(); return cachedThemes; } }
    public IReadOnlyList<string> DefaultPalettes { get { EnsureCatalogLoaded(); return cachedDefaultPalettes; } }

    public async Task<bool> EnsureBundleAsync(string? targetVersion = null, string? customExtensionPath = null, bool allowNetwork = true, bool force = false, CancellationToken ct = default)
    {
        await syncLock.WaitAsync(ct).ConfigureAwait(false);
        Syncing = true;
        try
        {
            LastError = null;
            var wanted = CleanVersion(targetVersion);
            if (!string.IsNullOrWhiteSpace(customExtensionPath)
                && TryInstallFromLocalDirectory(customExtensionPath.Trim(), null, force, out var cVer, out var cDir))
            {
                Activate(cVer, cDir, "custom-path", forceNotify: force);
                return true;
            }
            if (!force && wanted is not null && !IsFailed(wanted) && ValidateBundle(VersionDir(wanted)))
            {
                Activate(wanted, VersionDir(wanted), state.VersionSources.GetValueOrDefault(wanted, "cached"));
                return true;
            }
            if (TryDetectLocalChromiumExtension(wanted, out var localDir, out var localVer)
                && !IsFailed(localVer) && TryInstallFromLocalDirectory(localDir, null, force, out var copiedVer, out var copiedDir))
            {
                Activate(copiedVer, copiedDir, "local-browser");
                return true;
            }
            // A release nobody has checked with this plugin runs only when it was asked for by hand or comes from the user's own browser.
            var target = force || (wanted is not null && ReviewedReleases.ContainsKey(wanted)) ? wanted : NewestReviewed;
            if (!force && target != wanted)
            {
                if (wanted is not null) DiagnosticLog.Write("webview-bundle", $"Hachidori v{wanted} was not checked with this plugin version; using v{target} unless it is synced by hand.");
                if (Ready && ActiveVersion is { } active && Order(active) >= Order(target!)) return true;
                if (!IsFailed(target!) && ValidateBundle(VersionDir(target!))) { Activate(target!, VersionDir(target!), state.VersionSources.GetValueOrDefault(target!, "cached")); return true; }
            }
            if (allowNetwork)
            {
                try
                {
                    var (dlVer, dlDir) = await DownloadFromGitHubAsync(target, force, ct).ConfigureAwait(false);
                    if (!IsFailed(dlVer) || force)
                    {
                        lock (stateGate) state.FailedVersions.Remove(dlVer);
                        Activate(dlVer, dlDir, "github-release");
                        return true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or InvalidDataException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    LastError = $"Could not sync Hachidori Web bundle{(target is not null ? $" v{target}" : "")}: {ex.Message}";
                    DiagnosticLog.Write("webview-bundle", LastError);
                }
            }
            if (TryActivateFallback()) return true;
            LastError ??= "No Hachidori Web bundle is cached yet. Connect to the internet or install Hachidori in Chrome to sync automatically.";
            return false;
        }
        finally { Syncing = false; try { syncLock.Release(); } catch (ObjectDisposedException) { } }
    }

    public bool InstallFromDirectory(string sourceDirectory, string sourceLabel = "local")
    {
        syncLock.Wait();
        try
        {
            if (!TryInstallFromLocalDirectory(sourceDirectory, null, force: true, out var ver, out var dir)) return false;
            lock (stateGate) state.FailedVersions.Remove(ver);
            Activate(ver, dir, sourceLabel);
            return true;
        }
        finally { syncLock.Release(); }
    }

    public bool InstallFromZip(Stream zipStream, string sourceLabel = "zip")
    {
        syncLock.Wait();
        try
        {
            var (ver, dir) = ExtractZipToVersions(zipStream, null);
            lock (stateGate) state.FailedVersions.Remove(ver);
            Activate(ver, dir, sourceLabel);
            return true;
        }
        finally { syncLock.Release(); }
    }

    public void MarkBootSuccess(string? version)
    {
        if ((CleanVersion(version) ?? ActiveVersion) is not { } v) return;
        lock (stateGate) { state.LastGoodVersion = v; state.FailedVersions.Remove(v); SaveState(); }
    }

    public bool MarkBootFailure(string? version, string error)
    {
        var v = CleanVersion(version) ?? ActiveVersion;
        LastError = error;
        if (v is not null)
        {
            if (string.Equals(v, ActiveVersion, StringComparison.Ordinal)) readyCached = false;
            lock (stateGate) { state.FailedVersions.Add(v); DiagnosticLog.Write("webview-bundle", $"Bundle v{v} failed to boot: {error}"); SaveState(); }
        }
        return TryActivateFallback(excludeVersion: v);
    }

    public static bool ValidateBundle(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)
        && RequiredFiles.All(rel => File.Exists(Path.Combine(directory, rel.Replace('/', Path.DirectorySeparatorChar))))
        && ReadManifestVersion(directory) is not null;

    public static string? ReadManifestVersion(string directory)
    {
        var path = Path.Combine(directory, "manifest.json");
        if (!File.Exists(path)) return null;
        try { return CleanVersion(JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?["version"]?.ToString()); }
        catch { return null; }
    }

    private static bool ShouldIncludeBundleEntry(string relativeUnixPath)
    {
        var p = relativeUnixPath.Replace('\\', '/').TrimStart('/');
        if (p.Length == 0 || p.EndsWith('/') || p.Contains("..", StringComparison.Ordinal)) return false;
        if (p.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) return false;
        if (ExcludedVendorDirs.Any(d => p.StartsWith(d, StringComparison.OrdinalIgnoreCase))) return false;
        if (p.StartsWith("vendor/languages/", StringComparison.OrdinalIgnoreCase) && p.EndsWith("/transforms.json", StringComparison.OrdinalIgnoreCase)) return false;
        if (ExcludedVendorFiles.Contains(p, StringComparer.Ordinal)) return false;
        return !p.StartsWith("assets/preview-background", StringComparison.OrdinalIgnoreCase) && !p.EndsWith("/screenshot.png", StringComparison.OrdinalIgnoreCase);
    }

    private string VersionDir(string version)
    {
        try { return SafeIo.ConfinePath(versionsDir, SanitizeVersionFolder(version)); }
        catch (InvalidDataException) { throw new InvalidOperationException("Bundle version escapes cache directory."); }
    }

    internal static string SanitizeVersionFolder(string version)
    {
        var safe = UnsafeFolderCharsRegex().Replace(version, "_").Trim('.');
        if (safe.Length == 0 || safe.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid Hachidori bundle version identifier.");
        return safe;
    }

    internal static string? CleanVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().TrimStart('v', 'V');
        return s.Length is > 0 and <= 64 && s is not ("." or "..") && !s.Contains("..", StringComparison.Ordinal)
            && s.IndexOfAny(['/', '\\', ':', '\0']) < 0 && ValidVersionRegex().IsMatch(s) ? s : null;
    }

    internal static bool IsAllowedGitHubDownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(uri.UserInfo) && uri.IsDefaultPort
        && AllowedHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase));

    private bool IsFailed(string version) { lock (stateGate) return state.FailedVersions.Contains(version); }

    private void Activate(string version, string path, string source, bool forceNotify = false)
    {
        var changed = forceNotify || !string.Equals(ActivePath, path, StringComparison.OrdinalIgnoreCase) || !string.Equals(ActiveVersion, version, StringComparison.Ordinal);
        (ActiveVersion, ActivePath, ActiveSource) = (version, path, source);
        readyCached = ValidateBundle(path);
        lock (stateGate) { state.ActiveVersion = version; state.SyncedAt = DateTime.UtcNow; state.VersionSources[version] = source; SaveState(); }
        if (changed)
        {
            catalogLoadedForPath = null;
            DiagnosticLog.Milestone("webview-bundle", $"Activated Hachidori Web v{version} from {source} ({path})");
            BundleChanged?.Invoke();
        }
    }

    private void ResolveInitialActive()
    {
        try
        {
            if (Directory.Exists(versionsDir))
                foreach (var dir in Directory.GetDirectories(versionsDir))
                    if (Path.GetFileName(dir) is var n && (n.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase) || n.Contains(".old-", StringComparison.OrdinalIgnoreCase)))
                        SafeIo.TryDeleteDirectory(dir);
        }
        catch { }
        string? activeVer, goodVer;
        lock (stateGate) (activeVer, goodVer) = (state.ActiveVersion, state.LastGoodVersion);
        foreach (var cand in new[] { activeVer, goodVer })
            if (cand is not null && !IsFailed(cand) && ValidateBundle(VersionDir(cand)))
            {
                ActiveVersion = cand; ActivePath = VersionDir(cand); readyCached = true;
                lock (stateGate) ActiveSource = state.VersionSources.GetValueOrDefault(cand, "cached");
                return;
            }
        TryActivateFallback();
    }

    private bool TryActivateFallback(string? excludeVersion = null)
    {
        string? good;
        lock (stateGate) good = state.LastGoodVersion;
        bool TryPick(string ver, string dir)
        {
            if (ver == excludeVersion || IsFailed(ver) || !ValidateBundle(dir)) return false;
            string src;
            lock (stateGate) src = state.VersionSources.GetValueOrDefault(ver, "cached");
            Activate(ver, dir, src);
            return true;
        }
        if (good is not null && TryPick(good, VersionDir(good))) return true;
        if (!Directory.Exists(versionsDir)) return false;
        foreach (var dir in Directory.GetDirectories(versionsDir).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var n = Path.GetFileName(dir);
            if (n.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase) || n.Contains(".old-", StringComparison.OrdinalIgnoreCase)) continue;
            if (ReadManifestVersion(dir) is { } ver && TryPick(ver, dir)) return true;
        }
        return false;
    }

    private bool TryInstallFromLocalDirectory(string sourceDir, string? wanted, bool force, out string version, out string targetDir)
    {
        version = targetDir = "";
        if (!ValidateBundle(sourceDir) || ReadManifestVersion(sourceDir) is not { } found) return false;
        if (wanted is not null && !string.Equals(found, wanted, StringComparison.OrdinalIgnoreCase)) return false;
        (version, targetDir) = (found, VersionDir(found));
        if (!force && ValidateBundle(targetDir)) return true;

        Directory.CreateDirectory(versionsDir);
        var staging = Path.Combine(versionsDir, $".staging-{Guid.NewGuid():N}");
        try
        {
            CopyFilteredDirectory(sourceDir, staging);
            if (!ValidateBundle(staging)) return false;
            SwapDirectory(staging, targetDir);
            return true;
        }
        finally { SafeIo.TryDeleteDirectory(staging); }
    }

    private static void CopyFilteredDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var rootFull = Path.GetFullPath(sourceDir);
        int fileCount = 0; long totalBytes = 0;
        foreach (var file in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(file);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
            if (!ShouldIncludeBundleEntry(rel) || info.Length > MaxExtractFileBytes) continue;
            if (++fileCount > MaxExtractFiles) throw new InvalidOperationException("Hachidori bundle directory exceeds file count limit.");
            if ((totalBytes += info.Length) > MaxExtractTotalBytes) throw new InvalidOperationException("Hachidori bundle directory exceeds total size limit.");
            var dest = SafeIo.ConfinePath(destDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static bool TryDetectLocalChromiumExtension(string? wantedVersion, out string bestDir, out string bestVersion)
    {
        bestDir = bestVersion = "";
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData)) return false;

        static IEnumerable<string> SafeDirs(string p) { try { return Directory.Exists(p) ? Directory.EnumerateDirectories(p) : []; } catch { return []; } }
        static bool IsReparse(string p) { try { return (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0; } catch { return true; } }

        string[] roots = [Path.Combine(localAppData, "Google", "Chrome", "User Data"), Path.Combine(localAppData, "Microsoft", "Edge", "User Data"), Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"), Path.Combine(localAppData, "Vivaldi", "User Data")];
        var candidates = new List<(string Version, string Dir)>();
        foreach (var verDir in roots.SelectMany(SafeDirs)
            .Where(p => Path.GetFileName(p) is var n && (n == "Default" || n.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)))
            .SelectMany(p => SafeDirs(Path.Combine(p, "Extensions")))
            .Where(e => ChromeExtIdRegex().IsMatch(Path.GetFileName(e)) && !IsReparse(e))
            .SelectMany(SafeDirs).Where(v => !IsReparse(v)))
        {
            if (!IsHachidoriExtensionDirectory(verDir) || ReadManifestVersion(verDir) is not { } ver) continue;
            if (wantedVersion is not null && string.Equals(ver, wantedVersion, StringComparison.OrdinalIgnoreCase)) { bestDir = verDir; bestVersion = ver; return true; }
            candidates.Add((ver, verDir));
        }
        if (wantedVersion is not null || candidates.Count == 0) return false;
        (bestVersion, bestDir) = candidates.OrderByDescending(c => Version.TryParse(c.Version.Split('-')[0], out var p) ? p : new Version(0, 0)).First();
        return true;
    }

    internal static bool IsHachidoriExtensionDirectory(string dir)
    {
        if (!ValidateBundle(dir)) return false;
        try
        {
            var info = new FileInfo(Path.Combine(dir, "manifest.json"));
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxManifestBytes) return false;
            var node = JsonNode.Parse(File.ReadAllText(info.FullName, Encoding.UTF8)) as JsonObject;
            if (node is null || JsonUtil.Int(node["manifest_version"]) != 3 || JsonUtil.Str(node["name"]).Trim() != "Hachidori") return false;
            if (node["content_scripts"] is not JsonArray { Count: > 0 } csArr || csArr[0] is not JsonObject cs) return false;
            var scripts = (cs["js"] as JsonArray ?? []).Select(JsonUtil.Str).ToList();
            if (!scripts.Contains("content.js", StringComparer.Ordinal) || !scripts.Contains("theme-host.js", StringComparer.Ordinal)) return false;
            return !scripts.Concat((cs["css"] as JsonArray ?? []).Select(JsonUtil.Str))
                .Any(a => a.Length == 0 || a.Contains("..", StringComparison.Ordinal) || a.Contains("://", StringComparison.Ordinal) || a.StartsWith('/') || a.Contains('\\'));
        }
        catch (Exception ex) { DiagnosticLog.Fault("webview-bundle", ex, "Could not read an extension manifest; skipping that folder"); return false; }
    }

    private static Version Order(string version) => Version.TryParse(version.Split('-')[0], out var parsed) ? parsed : new Version(0, 0);

    /// <summary>The SHA-256 a downloaded release must have: ours for a checked release, GitHub's for one synced by hand.</summary>
    internal static string RequiredDigest(string? version, string? publishedDigest, bool allowUnreviewed)
    {
        if (version is not null && ReviewedReleases.TryGetValue(version, out var pinned)) return pinned;
        if (!allowUnreviewed) throw new InvalidOperationException($"Hachidori v{version ?? "?"} was not checked with this plugin version. Use “Sync Web UI” to install it anyway.");
        var published = publishedDigest?.Trim() ?? string.Empty;
        return published.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && published["sha256:".Length..].Trim() is { Length: 64 } hex && hex.All(char.IsAsciiHexDigit)
            ? hex.ToLowerInvariant() : throw new InvalidDataException("The Hachidori release has no SHA-256 digest to verify it with.");
    }

    private async Task<(string Version, string Dir)> DownloadFromGitHubAsync(string? wantedVersion, bool allowUnreviewed, CancellationToken ct)
    {
        var urls = wantedVersion is not null
            ? new[] { $"https://api.github.com/repos/{DefaultRepository}/releases/tags/{Uri.EscapeDataString(wantedVersion)}", $"https://api.github.com/repos/{DefaultRepository}/releases/tags/v{Uri.EscapeDataString(wantedVersion)}", $"https://api.github.com/repos/{DefaultRepository}/releases/latest" }
            : new[] { $"https://api.github.com/repos/{DefaultRepository}/releases/latest" };

        JsonObject? release = null; Exception? lastEx = null;
        foreach (var url in urls)
        {
            try
            {
                using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                if (JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) is JsonObject obj) { release = obj; break; }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { lastEx = ex; }
        }
        if (release is null) throw new InvalidOperationException("Could not query Hachidori releases on GitHub.", lastEx);

        var assets = (release["assets"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var asset = assets.FirstOrDefault(a => JsonUtil.Str(a["name"]).EndsWith("-chrome.zip", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => JsonUtil.Str(a["name"]) is var n && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !n.Contains("source", StringComparison.OrdinalIgnoreCase) && !n.Contains("firefox", StringComparison.OrdinalIgnoreCase));
        var downloadUrl = asset?["browser_download_url"]?.ToString();
        if (string.IsNullOrWhiteSpace(downloadUrl)) throw new InvalidOperationException("Hachidori GitHub release has no Chrome bundle archive.");
        if (!IsAllowedGitHubDownloadUrl(downloadUrl)) throw new InvalidOperationException("Refused to download Hachidori Web bundle from an untrusted host.");

        var tag = CleanVersion(release["tag_name"]?.ToString());
        var expectedHex = RequiredDigest(tag, asset?["digest"]?.ToString(), allowUnreviewed);

        DiagnosticLog.Write("webview-bundle", $"Downloading Hachidori Web bundle from {downloadUrl}");
        using var zipResp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        zipResp.EnsureSuccessStatusCode();
        if (zipResp.RequestMessage?.RequestUri is { } finalUri && !IsAllowedGitHubDownloadUrl(finalUri.AbsoluteUri))
            throw new InvalidOperationException("Refused Hachidori Web bundle redirect to an untrusted host.");
        var zipBytes = await SafeIo.ReadBoundedBytesAsync(zipResp, MaxDownloadZipBytes, "Hachidori Web bundle archive exceeds maximum allowed size.", ct).ConfigureAwait(false);
        if (Convert.ToHexStringLower(SHA256.HashData(zipBytes)) != expectedHex)
            throw new InvalidDataException("Downloaded Hachidori Web bundle failed SHA-256 digest verification.");
        using var ms = new MemoryStream(zipBytes);
        return ExtractZipToVersions(ms, tag);
    }

    private (string Version, string Dir) ExtractZipToVersions(Stream zipStream, string? expectedVersion)
    {
        Directory.CreateDirectory(versionsDir);
        var staging = Path.Combine(versionsDir, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                var manifest = archive.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase));
                var normManifest = manifest?.FullName.Replace('\\', '/') ?? "";
                var prefix = normManifest.LastIndexOf('/') is >= 0 and var slash ? normManifest[..(slash + 1)] : "";
                SafeIo.ExtractZipBounded(archive, staging, MaxExtractFiles, MaxExtractFileBytes, MaxExtractTotalBytes, e =>
                {
                    var norm = e.FullName.Replace('\\', '/');
                    if (prefix.Length > 0 && norm.StartsWith(prefix, StringComparison.Ordinal)) norm = norm[prefix.Length..];
                    return ShouldIncludeBundleEntry(norm) && e.Length <= MaxExtractFileBytes ? norm : null;
                });
            }
            if (!ValidateBundle(staging)) throw new InvalidOperationException("Extracted Hachidori archive is missing required popup or theme files.");
            var ver = ReadManifestVersion(staging) ?? expectedVersion ?? throw new InvalidOperationException("Could not determine Hachidori version from manifest.json.");
            var finalDir = VersionDir(ver);
            SwapDirectory(staging, finalDir);
            return (ver, finalDir);
        }
        finally { SafeIo.TryDeleteDirectory(staging); }
    }

    private static void SwapDirectory(string staging, string target)
    {
        var backup = target + ".old-" + Guid.NewGuid().ToString("N")[..8];
        if (Directory.Exists(target)) Directory.Move(target, backup);
        try { Directory.Move(staging, target); SafeIo.TryDeleteDirectory(backup); }
        catch { if (Directory.Exists(backup) && !Directory.Exists(target)) Directory.Move(backup, target); throw; }
    }

    private void EnsureCatalogLoaded()
    {
        if (ActivePath is null || string.Equals(catalogLoadedForPath, ActivePath, StringComparison.OrdinalIgnoreCase)) return;
        catalogLoadedForPath = ActivePath;
        var list = new List<HachidoriThemeDescriptor>();
        try
        {
            var indexPath = Path.Combine(ActivePath, "vendor", "themes", "index.json");
            if (File.Exists(indexPath) && JsonNode.Parse(File.ReadAllText(indexPath, Encoding.UTF8))?["themes"] is JsonArray arr)
                foreach (var item in arr.OfType<JsonObject>())
                {
                    var slug = JsonUtil.Str(item["slug"]);
                    if (slug.Length == 0) continue;
                    var variants = (item["variants"] as JsonArray ?? []).OfType<JsonObject>()
                        .Select(v => (Id: JsonUtil.Str(v["id"]), Name: JsonUtil.OptStr(v["name"]) ?? JsonUtil.Str(v["id"])))
                        .Where(v => v.Id.Length > 0).ToList();
                    list.Add(new(slug, JsonUtil.OptStr(item["name"]) ?? slug, JsonUtil.Str(item["description"]), variants));
                }
        }
        catch (Exception ex) { DiagnosticLog.Write("webview-bundle", $"Could not parse vendor/themes/index.json: {ex.Message}"); }
        cachedThemes = list;

        var palettes = new List<string>();
        try
        {
            var cssPath = Path.Combine(ActivePath, "render", "reader.css");
            if (File.Exists(cssPath))
                palettes.AddRange(ThemePaletteRegex().Matches(File.ReadAllText(cssPath, Encoding.UTF8)).Select(m => m.Groups[1].Value).Distinct());
        }
        catch (Exception ex) { DiagnosticLog.Write("webview-bundle", $"Could not read palettes from render/reader.css: {ex.Message}"); }
        cachedDefaultPalettes = palettes;
    }

    private void LoadState()
    {
        try { if (File.Exists(statePath) && JsonSerializer.Deserialize<BundleState>(File.ReadAllText(statePath, Encoding.UTF8)) is { } s) state = s; }
        catch { state = new(); }
    }

    private void SaveState()
    {
        try { SafeIo.WriteAtomically(statePath, JsonSerializer.Serialize(state, IndentedJson)); }
        catch { }
    }

    public void Dispose() { if (ownsHttp) http.Dispose(); syncLock.Dispose(); }

    private sealed class BundleState
    {
        public string? ActiveVersion { get; set; }
        public string? LastGoodVersion { get; set; }
        public DateTime? SyncedAt { get; set; }
        public Dictionary<string, string> VersionSources { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> FailedVersions { get; set; } = new(StringComparer.Ordinal);
    }
}
