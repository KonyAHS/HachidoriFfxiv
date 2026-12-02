using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HachidoriFfxiv;

public static class Ffmpeg
{
    public const string ManagedDownloadUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    public const string ManagedChecksumUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256";
    private const long MaxDownloadArchiveBytes = 256 * 1024 * 1024;
    private const long MaxExtractedExeBytes = 256 * 1024 * 1024;

    internal static bool IsAllowedDownloadUri(Uri? uri) =>
        uri is not null
        && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(uri.UserInfo)
        && uri.IsDefaultPort
        && (uri.Host.Equals("www.gyan.dev", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("gyan.dev", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    internal static string ParseSha256Hex(string raw)
    {
        var token = (raw ?? string.Empty).Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new InvalidDataException("FFmpeg SHA-256 checksum file had an unexpected format.");
        return token.ToLowerInvariant();
    }

    public readonly record struct Caps(string? Av1, bool Webp);

    private static readonly Dictionary<string, Caps> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plugin config directory set at startup so auto-detection finds managed FFmpeg on both Windows and Linux (~/.xlcore).</summary>
    internal static string? PluginConfigDirectory { get; set; }

    /// <summary>Directory under the plugin config folder where a one-click managed FFmpeg lives.</summary>
    public static string ManagedPath(string configDirectory) =>
        Path.Combine(configDirectory, "bin", "ffmpeg.exe");

    /// <summary>
    /// Downloads a portable FFmpeg essentials archive and extracts <c>ffmpeg.exe</c> into the plugin config folder.
    /// Works on native Windows as well as Wine/Proton (including immutable SteamOS / Flatpak Steam Deck installs).
    /// </summary>
    public static async Task<string> DownloadManagedAsync(
        string configDirectory,
        Action<string>? progress = null,
        CancellationToken ct = default)
    {
        var binDir = Path.Combine(configDirectory, "bin");
        Directory.CreateDirectory(binDir);
        var tempZip = Path.Combine(binDir, $"ffmpeg-dl-{Guid.NewGuid():N}.zip");
        var tempExe = Path.Combine(binDir, $"ffmpeg-{Guid.NewGuid():N}.exe");
        var finalExe = ManagedPath(configDirectory);

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HachidoriFfxiv/2.0");

            progress?.Invoke("Fetching FFmpeg SHA-256 checksum…");
            string expectedSha256;
            using (var checksumResp = await http.GetAsync(ManagedChecksumUrl, ct).ConfigureAwait(false))
            {
                checksumResp.EnsureSuccessStatusCode();
                if (!IsAllowedDownloadUri(checksumResp.RequestMessage?.RequestUri))
                    throw new InvalidOperationException("Refused FFmpeg checksum redirect to an untrusted host.");
                expectedSha256 = ParseSha256Hex(await checksumResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }

            progress?.Invoke("Downloading FFmpeg essentials (~90 MB)…");
            string actualSha256;
            using (var response = await http.GetAsync(ManagedDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (!IsAllowedDownloadUri(response.RequestMessage?.RequestUri))
                    throw new InvalidOperationException("Refused FFmpeg download redirect to an untrusted host.");
                var total = response.Content.Headers.ContentLength;
                if (total is > MaxDownloadArchiveBytes)
                    throw new InvalidDataException("FFmpeg archive exceeds maximum allowed size.");
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 16];
                long readTotal = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    readTotal += read;
                    if (readTotal > MaxDownloadArchiveBytes)
                        throw new InvalidDataException("FFmpeg archive exceeds maximum allowed size.");
                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if (total is > 0)
                        progress?.Invoke($"Downloading FFmpeg… {readTotal * 100 / total.Value}% ({readTotal / (1024 * 1024)} / {total.Value / (1024 * 1024)} MB)");
                }
                actualSha256 = Convert.ToHexStringLower(sha.GetHashAndReset());
            }

            progress?.Invoke("Verifying FFmpeg SHA-256 checksum…");
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualSha256), Encoding.ASCII.GetBytes(expectedSha256)))
                throw new InvalidDataException("Downloaded FFmpeg archive failed SHA-256 verification.");

            progress?.Invoke("Extracting ffmpeg.exe…");
            using (var zip = ZipFile.OpenRead(tempZip))
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(e.FullName), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                    throw new InvalidDataException("Downloaded archive did not contain ffmpeg.exe.");
                using var src = entry.Open();
                using var dst = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                var buffer = new byte[1 << 16];
                long extracted = 0;
                int read;
                var firstChunk = true;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (firstChunk)
                    {
                        firstChunk = false;
                        if (read < 2 || buffer[0] != 'M' || buffer[1] != 'Z')
                            throw new InvalidDataException("Extracted ffmpeg.exe is not a valid Windows executable.");
                    }
                    extracted += read;
                    if (extracted > MaxExtractedExeBytes)
                        throw new InvalidDataException("Extracted ffmpeg.exe exceeds maximum allowed size.");
                    dst.Write(buffer, 0, read);
                }
                if (firstChunk)
                    throw new InvalidDataException("Extracted ffmpeg.exe was empty.");
            }

            File.Move(tempExe, finalExe, overwrite: true);
            lock (Known)
                Known.Remove(finalExe);
            progress?.Invoke("FFmpeg ready.");
            return finalExe;
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
        }
    }

    /// <summary>The first FFmpeg that can write AVIF, else the first that can write WebP, else null.</summary>
    public static string? Find(string configured)
    {
        string? webpOnly = null;
        foreach (var candidate in Candidates(configured))
        {
            if (!File.Exists(candidate))
                continue;
            var caps = Capabilities(candidate);
            if (caps.Av1 is not null)
                return candidate;
            if (caps.Webp)
                webpOnly ??= candidate;
        }

        return webpOnly;
    }

    /// <summary>The first existing FFmpeg binary (even without AV1/WebP encoders), e.g. for audio fallback.</summary>
    public static string? FindAny(string configured = "")
    {
        foreach (var candidate in Candidates(configured))
        {
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { /* ignore invalid paths */ }
        }
        return null;
    }

    private static IEnumerable<string> Candidates(string configured)
    {
        var normalized = PlatformInfo.Current.NormalizeHostPath(configured);
        if (normalized.Length > 0)
        {
            yield return normalized;
            yield break;
        }

        if (!string.IsNullOrWhiteSpace(PluginConfigDirectory))
            yield return ManagedPath(PluginConfigDirectory);

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = dir.Trim('"');
            if (clean.Length == 0) continue;
            yield return Path.Combine(clean, "ffmpeg.exe");
            if (PlatformInfo.Current.IsWine)
                yield return Path.Combine(clean, "ffmpeg");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (appData.Length > 0)
        {
            yield return Path.Combine(appData, "XIVLauncher", "pluginConfigs", "HachidoriFfxiv", "bin", "ffmpeg.exe");
            yield return Path.Combine(appData, "GameSentenceMiner", "ffmpeg", "ffmpeg.exe");
        }
        if (local.Length > 0)
        {
            var winget = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(winget))
            {
                IEnumerable<string> packages;
                try { packages = Directory.EnumerateDirectories(winget, "*FFmpeg*"); }
                catch { packages = []; }
                foreach (var package in packages)
                {
                    IEnumerable<string> exes;
                    try { exes = Directory.EnumerateFiles(package, "ffmpeg.exe", SearchOption.AllDirectories); }
                    catch { exes = []; }
                    foreach (var exe in exes)
                        yield return exe;
                }
            }
        }

        if (PlatformInfo.Current.IsWine)
        {
            // Host Linux / SteamOS / Flatpak / Nix / macOS FFmpeg via Wine's Z:\ root mount.
            if (PlatformInfo.Current.HostHomeWindows is { } hostHome)
                yield return Path.Combine(hostHome, ".local", "bin", "ffmpeg");
            yield return @"Z:\run\host\usr\bin\ffmpeg";
            yield return @"Z:\usr\bin\ffmpeg";
            yield return @"Z:\usr\local\bin\ffmpeg";
            yield return @"Z:\opt\homebrew\bin\ffmpeg";
            yield return @"Z:\opt\local\bin\ffmpeg";
            yield return @"Z:\app\bin\ffmpeg";
            yield return @"Z:\nix\var\nix\profiles\default\bin\ffmpeg";
        }
    }

    /// <summary>The software AV1 encoder (with the AVIF muxer) and animated WebP support of an FFmpeg. Cached per path.</summary>
    public static Caps Capabilities(string ffmpeg)
    {
        lock (Known)
        {
            if (Known.TryGetValue(ffmpeg, out var cached))
                return cached;
        }

        Caps caps = default;
        try
        {
            var encoders = Run(ffmpeg, "-hide_banner -encoders");
            var muxers = Run(ffmpeg, "-hide_banner -muxers");
            var av1 = muxers.Contains(" avif ", StringComparison.Ordinal)
                ? new[] { "libsvtav1", "libaom-av1", "librav1e" }.FirstOrDefault(e => encoders.Contains($" {e} ", StringComparison.Ordinal))
                : null;
            var webp = encoders.Contains(" libwebp_anim ", StringComparison.Ordinal) && muxers.Contains(" webp ", StringComparison.Ordinal);
            caps = new Caps(av1, webp);
        }
        catch
        {
            caps = default;
        }

        lock (Known)
            Known[ffmpeg] = caps;
        return caps;
    }

    /// <summary>Clears cached capability probes (e.g. after updating or replacing FFmpeg).</summary>
    public static void ClearCache()
    {
        lock (Known)
            Known.Clear();
    }

    private static string Run(string ffmpeg, string arguments)
    {
        var start = new ProcessStartInfo(ffmpeg, arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5_000))
        {
            try { process.Kill(true); } catch { }
            try { process.WaitForExit(1_000); } catch { }
            throw new TimeoutException("FFmpeg capability probe timed out.");
        }
        return stdoutTask.Wait(1_000) ? stdoutTask.Result : string.Empty;
    }
}
