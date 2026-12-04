using System.IO.Compression;
using System.Security.Cryptography;

namespace HachidoriFfxiv;

public static class Ffmpeg
{
    public const string ManagedDownloadUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    public const string ManagedChecksumUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256";
    private const long MaxBytes = 256 * 1024 * 1024;
    private static readonly string[] AllowedHosts = ["www.gyan.dev", "gyan.dev", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];
    private static readonly string[] Av1Encoders = ["libsvtav1", "libaom-av1", "librav1e"];
    private static readonly Dictionary<string, Caps> Known = new(StringComparer.OrdinalIgnoreCase);

    public readonly record struct Caps(string? Av1, bool Webp);
    internal static string? PluginConfigDirectory { get; set; }
    public static string ManagedPath(string configDirectory) => Path.Combine(configDirectory, "bin", "ffmpeg.exe");
    public static void ClearCache() { lock (Known) Known.Clear(); }

    internal static bool IsAllowedDownloadUri(Uri? uri) =>
        uri is not null && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo)
        && uri.IsDefaultPort && AllowedHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase));

    internal static string ParseSha256Hex(string raw)
    {
        var token = (raw ?? string.Empty).Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new InvalidDataException("FFmpeg SHA-256 checksum file had an unexpected format.");
        return token.ToLowerInvariant();
    }

    public static async Task<string> DownloadManagedAsync(string configDirectory, Action<string>? progress = null, CancellationToken ct = default)
    {
        var binDir = Path.Combine(configDirectory, "bin");
        Directory.CreateDirectory(binDir);
        string tempZip = Path.Combine(binDir, $"ffmpeg-dl-{Guid.NewGuid():N}.zip"), tempExe = Path.Combine(binDir, $"ffmpeg-{Guid.NewGuid():N}.exe"), finalExe = ManagedPath(configDirectory);

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HachidoriFfxiv/2.0");

            progress?.Invoke("Fetching FFmpeg SHA-256 checksum…");
            string expectedSha256;
            using (var resp = await http.GetAsync(ManagedChecksumUrl, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                if (!IsAllowedDownloadUri(resp.RequestMessage?.RequestUri)) throw new InvalidOperationException("Refused FFmpeg checksum redirect to an untrusted host.");
                expectedSha256 = ParseSha256Hex(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }

            progress?.Invoke("Downloading FFmpeg essentials (~90 MB)…");
            var (_, actualSha256) = await SafeIo.DownloadToFileAsync(http, ManagedDownloadUrl, tempZip, MaxBytes, validateFinalUri: IsAllowedDownloadUri, computeSha256: true,
                onProgress: (read, total) => { if (total is > 0) progress?.Invoke($"Downloading FFmpeg… {read * 100 / total.Value}% ({read / (1024 * 1024)} / {total.Value / (1024 * 1024)} MB)"); },
                sizeLimitError: "FFmpeg archive exceeds maximum allowed size.", ct: ct).ConfigureAwait(false);

            progress?.Invoke("Verifying FFmpeg SHA-256 checksum…");
            if (actualSha256 is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualSha256), Encoding.ASCII.GetBytes(expectedSha256)))
                throw new InvalidDataException("Downloaded FFmpeg archive failed SHA-256 verification.");

            progress?.Invoke("Extracting ffmpeg.exe…");
            using (var zip = ZipFile.OpenRead(tempZip))
            {
                var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(e.FullName), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("Downloaded archive did not contain ffmpeg.exe.");
                using var src = entry.Open();
                using var dst = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                var header = new byte[2];
                if (src.ReadAtLeast(header, 2, throwOnEndOfStream: false) < 2) throw new InvalidDataException("Extracted ffmpeg.exe was empty.");
                if (header[0] != 'M' || header[1] != 'Z') throw new InvalidDataException("Extracted ffmpeg.exe is not a valid Windows executable.");
                dst.Write(header);
                SafeIo.CopyStreamBounded(src, dst, MaxBytes - 2, "Extracted ffmpeg.exe exceeds maximum allowed size.");
            }

            File.Move(tempExe, finalExe, overwrite: true);
            lock (Known) Known.Remove(finalExe);
            progress?.Invoke("FFmpeg ready.");
            return finalExe;
        }
        finally { SafeIo.TryDeleteFile(tempZip); SafeIo.TryDeleteFile(tempExe); }
    }

    public static string? Find(string configured)
    {
        string? webpOnly = null;
        foreach (var c in Candidates(configured))
        {
            if (!File.Exists(c)) continue;
            var caps = Capabilities(c);
            if (caps.Av1 is not null) return c;
            if (caps.Webp) webpOnly ??= c;
        }
        return webpOnly;
    }

    public static string? FindAny(string configured = "") => Candidates(configured).FirstOrDefault(c => { try { return File.Exists(c); } catch { return false; } });

    private static IEnumerable<string> Candidates(string configured)
    {
        var extras = new List<string>();
        if (!string.IsNullOrWhiteSpace(PluginConfigDirectory)) extras.Add(ManagedPath(PluginConfigDirectory));
        if (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is { Length: > 0 } appData)
        {
            extras.Add(Path.Combine(appData, "XIVLauncher", "pluginConfigs", "HachidoriFfxiv", "bin", "ffmpeg.exe"));
            extras.Add(Path.Combine(appData, "GameSentenceMiner", "ffmpeg", "ffmpeg.exe"));
        }
        if (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local && Path.Combine(local, "Microsoft", "WinGet", "Packages") is var winget && Directory.Exists(winget))
            try { foreach (var pkg in Directory.EnumerateDirectories(winget, "*FFmpeg*")) extras.AddRange(Directory.EnumerateFiles(pkg, "ffmpeg.exe", SearchOption.AllDirectories)); } catch { }
        return PlatformInfo.Current.EnumerateExecutableCandidates("ffmpeg", configured, extras, preferExtrasBeforePath: true);
    }

    public static Caps Capabilities(string ffmpeg)
    {
        lock (Known) if (Known.TryGetValue(ffmpeg, out var cached)) return cached;
        Caps caps = default;
        try
        {
            var encoders = ProcessRunner.RunStdoutSync(ffmpeg, "-hide_banner -encoders", 5_000, "FFmpeg capability probe");
            var muxers = ProcessRunner.RunStdoutSync(ffmpeg, "-hide_banner -muxers", 5_000, "FFmpeg capability probe");
            var av1 = muxers.Contains(" avif ", StringComparison.Ordinal) ? Av1Encoders.FirstOrDefault(e => encoders.Contains($" {e} ", StringComparison.Ordinal)) : null;
            caps = new Caps(av1, encoders.Contains(" libwebp_anim ", StringComparison.Ordinal) && muxers.Contains(" webp ", StringComparison.Ordinal));
        }
        catch { caps = default; }
        lock (Known) Known[ffmpeg] = caps;
        return caps;
    }
}
