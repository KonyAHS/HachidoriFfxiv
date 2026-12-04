namespace HachidoriFfxiv;

/// <summary>Compact JSON node readers and shared HTTP URL validation helpers.</summary>
internal static class JsonUtil
{
    public static string Str(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString().Trim('"'),
        _ => string.Empty,
    };

    public static string? OptStr(JsonNode? node)
    {
        var s = Str(node);
        return s.Length > 0 ? s : null;
    }

    public static bool Bool(JsonNode? node, bool fallback = false)
    {
        if (node is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<int>(out var i)) return i != 0;
        return v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed) ? parsed : fallback;
    }

    public static int Int(JsonNode? node, int fallback = 0) =>
        TryDouble(node, out var d) ? (int)Math.Round(d) : fallback;

    public static long Long(JsonNode? node, long fallback = 0) =>
        node is JsonValue v && v.TryGetValue<long>(out var l) ? l
        : TryDouble(node, out var d) ? (long)Math.Round(d) : fallback;

    public static float Float(JsonNode? node, float fallback = 0f) =>
        TryDouble(node, out var d) ? (float)d : fallback;

    public static double Double(JsonNode? node, double fallback = 0) =>
        TryDouble(node, out var d) ? d : fallback;

    public static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return double.IsFinite(value);
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        return v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number
            && el.TryGetDouble(out value) && double.IsFinite(value);
    }

    public static double Number(JsonNode? node, double fallback = 0) =>
        TryNumber(node, out var d) ? d : fallback;

    public static bool TryDouble(JsonNode? node, out double value)
    {
        if (TryNumber(node, out value)) return true;
        return node is JsonValue v && v.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    public static int Count(JsonNode? node) => node switch
    {
        JsonArray a => a.Count,
        JsonObject o => o.Count,
        _ => 0,
    };

    /// <summary>Validates and normalizes an http/https URL, rejecting embedded credentials and optionally requiring HTTPS for remote hosts.</summary>
    public static string? NormalizeHttpUrl(string? raw, bool allowImplicitHttp = true, bool requireHttpsForRemote = false)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        if (allowImplicitHttp && !text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        var isHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!isHttp && !isHttps) return null;
        if (requireHttpsForRemote && isHttp && !uri.IsLoopback) return null;
        return uri.AbsoluteUri.TrimEnd('/');
    }
}
