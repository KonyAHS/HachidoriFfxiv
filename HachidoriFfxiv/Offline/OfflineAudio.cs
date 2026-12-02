using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HachidoriFfxiv.Offline;

/// <summary>
/// Pronunciation audio without the host: the Audio URL (<c>custom</c>) and
/// Yomitan JSON (<c>custom-json</c>) sources from Hachidori's saved settings,
/// fetched directly, in their order (audio-repository.js). Browser speech
/// sources need Chrome and are skipped.
/// </summary>
public static partial class OfflineAudio
{
    private const int MaxAudioBytes = 16 * 1024 * 1024;
    private const int MaxAudioListBytes = 1 * 1024 * 1024;

    public static async Task<byte[]?> FetchAsync(HttpClient http, JsonNode? sources, string expression, string reading, CancellationToken ct) =>
        (await FetchFileAsync(http, sources, expression, reading, ct).ConfigureAwait(false))?.Data;

    /// <summary>A downloaded pronunciation with what Hachidori names its Anki file by: its bytes' type and URL.</summary>
    public sealed record AudioFile(byte[] Data, string? MediaType, string Url);

    public static async Task<AudioFile?> FetchFileAsync(HttpClient http, JsonNode? sources, string expression, string reading, CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var source in (sources as JsonArray ?? []).OfType<JsonObject>())
        {
            if (source["enabled"] is JsonValue e && e.TryGetValue<bool>(out var enabled) && !enabled) continue;
            var type = Str(source["type"]);
            var template = Str(source["url"]);
            if (template.Length == 0 || (type != "custom" && type != "custom-json" && type != "url")) continue;
            try
            {
                var url = SourceUrl(template, expression, reading);
                var allowPrivate = IsLocalOrPrivateUri(new Uri(url, UriKind.Absolute));
                var candidates = type is "custom" or "url" ? [url] : await ListAsync(http, url, allowPrivate, ct).ConfigureAwait(false);
                foreach (var candidate in candidates)
                {
                    if (await DownloadAsync(http, candidate, allowPrivate, ct).ConfigureAwait(false) is { Data.Length: > 0 } file)
                        return file;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OfflineEngineException or UriFormatException or TaskCanceledException
                                           && !ct.IsCancellationRequested)
            {
                errors.Add(ex.Message);
            }
        }
        if (errors.Count > 0) DiagnosticLog.Write("audio", $"Offline audio sources failed: {string.Join("; ", errors)}");
        return null;
    }

    /// <summary>audio-sources.js audioSourceUrl: {term}, {expression}, {reading} and {language} filled in, URL-encoded.</summary>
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
        var raw = await ReadBoundedBytesAsync(response.Content, MaxAudioListBytes, ct).ConfigureAwait(false)
            ?? throw new OfflineEngineException("The audio provider list exceeded the maximum allowed size.");
        var list = JsonNode.Parse(Encoding.UTF8.GetString(raw));
        if (Str(list?["type"]) != "audioSourceList" || list?["audioSources"] is not JsonArray candidates)
            throw new OfflineEngineException("The audio provider returned an invalid Yomitan audioSourceList.");
        var results = new List<string>();
        foreach (var c in candidates.OfType<JsonObject>())
        {
            var candidateUrl = HttpUrl(Str(c["url"]));
            if (!allowPrivateCandidates && IsLocalOrPrivateUri(new Uri(candidateUrl, UriKind.Absolute)))
                continue;
            results.Add(candidateUrl);
        }
        return results;
    }

    private static async Task<AudioFile?> DownloadAsync(HttpClient http, string url, bool allowPrivate, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        if (response.RequestMessage?.RequestUri is { } finalUri)
        {
            if (finalUri.Scheme is not ("http" or "https") || finalUri.UserInfo.Length > 0)
                return null;
            if (!allowPrivate && IsLocalOrPrivateUri(finalUri))
                return null;
        }
        var data = await ReadBoundedBytesAsync(response.Content, MaxAudioBytes, ct).ConfigureAwait(false);
        return data is { Length: > 0 } ? new AudioFile(data, response.Content.Headers.ContentType?.MediaType, url) : null;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            return null;
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    internal static bool IsLocalOrPrivateUri(Uri uri)
    {
        if (uri.IsLoopback)
            return true;
        var host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || b[0] == 127
                || b[0] == 0
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
        }
        return false;
    }

    private static string HttpUrl(string value)
    {
        if (value.Any(c => c < 0x20))
            throw new OfflineEngineException("Audio URLs must be absolute HTTP(S) URLs.");
        var uri = new Uri(value, UriKind.Absolute);
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
            throw new OfflineEngineException("Audio URLs must use HTTP(S) without a username or password.");
        return uri.AbsoluteUri;
    }

    // encodeURIComponent, plus !'()* as Hachidori's encodeValue escapes them.
    private static string Encode(string value)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~') builder.Append(c);
            else builder.Append('%').Append(b.ToString("X2"));
        }
        return builder.ToString();
    }

    private static string Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Placeholder();
}
