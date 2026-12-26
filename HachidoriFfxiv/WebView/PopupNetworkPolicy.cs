namespace HachidoriFfxiv.WebView;

/// <summary>
/// Which sites the popup page may contact. Everything else it shows comes through the plugin, so the only thing it needs
/// from the network is pronunciation audio, and only from the sources set up in Hachidori.
/// </summary>
public sealed class PopupNetworkPolicy
{
    private sealed record Rules(IReadOnlySet<string> Sites, bool AnySite);
    private volatile Rules rules = new(new HashSet<string>(), false);

    public void Use(JsonObject options)
    {
        var sites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anySite = false;
        var profiles = (options["profiles"] as JsonArray ?? []).OfType<JsonObject>().Select(static p => p["options"] as JsonObject);
        foreach (var source in profiles.Prepend(options).SelectMany(static o => o?["audioSources"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!JsonUtil.Bool(source["enabled"], true) || SiteOf(JsonUtil.Str(source["url"])) is not { } site) continue;
            sites.Add(site);
            // This kind of source answers with a list of recordings, which can be on any site.
            anySite |= JsonUtil.Str(source["type"]) == "custom-json";
        }
        rules = new(sites, anySite);
    }

    /// <summary>
    /// <paramref name="origin"/> is the request's Origin header. The browser sends "null" only when an allowed site redirected
    /// the request to another one, as audio servers do: a script cannot set it, and the page may not open frames or workers.
    /// </summary>
    public bool Allows(string url, string method, string? origin = null)
    {
        if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return true;
        if (SiteOf(url) is not { } site) return false;
        if (site is $"https://{WebViewPopupHost.OverlayHost}:443" or $"https://{WebViewPopupHost.AssetHost}:443") return true;
        var current = rules;
        return method.ToUpperInvariant() is "GET" or "HEAD" && (current.AnySite || current.Sites.Contains(site) || origin == "null");
    }

    private static string? SiteOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.UserInfo.Length == 0
            ? $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}" : null;
}
