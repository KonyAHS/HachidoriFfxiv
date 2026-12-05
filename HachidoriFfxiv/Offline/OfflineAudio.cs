using System.Net;
using System.Net.Sockets;

namespace HachidoriFfxiv.Offline;

/// <summary>Direct pronunciation audio fetching for offline mode (custom and custom-json Yomitan audio sources).</summary>
public static partial class OfflineAudio
{
    private const int MaxAudioBytes = 16 * 1024 * 1024, MaxAudioListBytes = 1 * 1024 * 1024;

    public sealed record AudioFile(byte[] Data, string? MediaType, string Url);

    public static async Task<byte[]?> FetchAsync(HttpClient http, JsonNode? sources, string expression, string reading, CancellationToken ct) =>
        (await FetchFileAsync(http, sources, expression, reading, ct).ConfigureAwait(false))?.Data;

    public static async Task<AudioFile?> FetchFileAsync(HttpClient http, JsonNode? sources, string expression, string reading, CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var source in (sources as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!JsonUtil.Bool(source["enabled"], true)) continue;
            var type = JsonUtil.Str(source["type"]);
            var template = JsonUtil.Str(source["url"]);
            if (template.Length == 0 || type is not ("custom" or "custom-json" or "url")) continue;
            try
            {
                var url = SourceUrl(template, expression, reading);
                var allowPrivate = IsLocalOrPrivateUri(new Uri(url, UriKind.Absolute));
                var candidates = type is "custom" or "url" ? [url] : await ListAsync(http, url, allowPrivate, ct).ConfigureAwait(false);
                foreach (var candidate in candidates)
                    if (await DownloadAsync(http, candidate, allowPrivate, ct).ConfigureAwait(false) is { Data.Length: > 0 } file)
                        return file;
            }
            catch (Exception ex) when (ex is HttpRequestException or OfflineEngineException or UriFormatException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                errors.Add(ex.Message);
            }
        }
        if (errors.Count > 0) DiagnosticLog.Write("audio", $"Offline audio sources failed: {string.Join("; ", errors)}");
        return null;
    }

    public static string SourceUrl(string template, string expression, string reading, string language = "ja")
    {
        HttpUrl(template);
        var term = Encode(expression);
        var values = new Dictionary<string, string>
        {
            ["term"] = term, ["expression"] = term, ["reading"] = Encode(reading), ["language"] = Encode(language),
        };
        return HttpUrl(Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value));
    }

    private static async Task<IReadOnlyList<string>> ListAsync(HttpClient http, string url, bool allowPrivateCandidates, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new OfflineEngineException($"The pronunciation list returned HTTP {(int)response.StatusCode}.");
        byte[] raw;
        try { raw = await SafeIo.ReadBoundedBytesAsync(response, MaxAudioListBytes, ct: ct).ConfigureAwait(false); }
        catch (InvalidDataException) { throw new OfflineEngineException("The audio provider list exceeded the maximum allowed size."); }
        var list = JsonNode.Parse(Encoding.UTF8.GetString(raw));
        if (JsonUtil.Str(list?["type"]) != "audioSourceList" || list?["audioSources"] is not JsonArray candidates)
            throw new OfflineEngineException("The audio provider returned an invalid Yomitan audioSourceList.");
        var results = new List<string>();
        foreach (var c in candidates.OfType<JsonObject>())
        {
            var candidateUrl = HttpUrl(JsonUtil.Str(c["url"]));
            if (!allowPrivateCandidates && IsLocalOrPrivateUri(new Uri(candidateUrl, UriKind.Absolute))) continue;
            results.Add(candidateUrl);
        }
        return results;
    }

    private static async Task<AudioFile?> DownloadAsync(HttpClient http, string url, bool allowPrivate, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        if (response.RequestMessage?.RequestUri is { } finalUri
            && (finalUri.Scheme is not ("http" or "https") || finalUri.UserInfo.Length > 0 || (!allowPrivate && IsLocalOrPrivateUri(finalUri))))
            return null;
        try
        {
            var data = await SafeIo.ReadBoundedBytesAsync(response, MaxAudioBytes, ct: ct).ConfigureAwait(false);
            return data.Length > 0 ? new AudioFile(data, response.Content.Headers.ContentType?.MediaType, url) : null;
        }
        catch (InvalidDataException) { return null; }
    }

    internal static bool IsLocalOrPrivateUri(Uri uri)
    {
        if (uri.IsLoopback) return true;
        var host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily switch
        {
            AddressFamily.InterNetwork => b[0] is 0 or 10 or 127 || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and <= 127),
            AddressFamily.InterNetworkV6 => ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC,
            _ => false,
        };
    }

    private static string HttpUrl(string value)
    {
        if (value.Any(c => c < 0x20)) throw new OfflineEngineException("Audio URLs must be absolute HTTP(S) URLs.");
        var uri = new Uri(value, UriKind.Absolute);
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
            throw new OfflineEngineException("Audio URLs must use HTTP(S) without a username or password.");
        return uri.AbsoluteUri;
    }

    private static string Encode(string value)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
            if (char.IsAsciiLetterOrDigit((char)b) || (char)b is '-' or '_' or '.' or '~') sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2"));
        return sb.ToString();
    }

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Placeholder();
}
