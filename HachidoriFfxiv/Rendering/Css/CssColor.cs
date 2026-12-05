namespace HachidoriFfxiv.Rendering.Css;

/// <summary>CSS colour parser (hex, named, rgb, hsl, oklch, oklab, light-dark, color-mix) as straight-alpha RGBA (0..1).</summary>
public static class CssColor
{
    public static readonly Vector4 Transparent = Vector4.Zero;

    public static Vector4? Parse(string? value, bool dark)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim().ToLowerInvariant();
        if (v.StartsWith('#')) return Hex(v[1..]);
        if (Named.TryGetValue(v, out var named)) return named;

        var open = v.IndexOf('(');
        if (open <= 0 || !v.EndsWith(')')) return null;
        var name = v[..open].Trim();
        var inner = v[(open + 1)..^1];
        return name switch
        {
            "light-dark" => CssText.SplitTopLevel(inner, ',') is { Count: 2 } p ? Parse(p[dark ? 1 : 0], dark) : null,
            "color-mix" => Mix(inner, dark),
            "rgb" or "rgba" => ParseChannels(inner, static c => new Vector4(Num(c[0], 255) / 255f, Num(c[1], 255) / 255f, Num(c[2], 255) / 255f, Alpha(c))),
            "hsl" or "hsla" => ParseChannels(inner, static c => FromHsl(c)),
            "oklch" => ParseChannels(inner, static c =>
            {
                float l = Num(c[0]), chroma = Num(c[1], 0.4f), hue = Num(c[2]) * MathF.PI / 180f;
                return FromOkLab(l, chroma * MathF.Cos(hue), chroma * MathF.Sin(hue), Alpha(c));
            }),
            "oklab" => ParseChannels(inner, static c => FromOkLab(Num(c[0]), Num(c[1], 0.4f), Num(c[2], 0.4f), Alpha(c))),
            _ => null,
        };
    }

    public static uint ToAbgr(Vector4 c)
    {
        static uint B(float f) => (uint)Math.Clamp(MathF.Round(f * 255f), 0, 255);
        return (B(c.W) << 24) | (B(c.Z) << 16) | (B(c.Y) << 8) | B(c.X);
    }

    public static Vector4 Mix(Vector4 a, float pa, Vector4 b, float pb)
    {
        var total = pa + pb;
        if (total <= 0) return Transparent;
        float wa = pa / total, wb = pb / total, alpha = a.W * wa + b.W * wb;
        if (alpha <= 0) return Transparent;
        return new Vector4((new Vector3(a.X, a.Y, a.Z) * a.W * wa + new Vector3(b.X, b.Y, b.Z) * b.W * wb) / alpha, alpha);
    }

    private static Vector4? Mix(string inner, bool dark)
    {
        var parts = CssText.SplitTopLevel(inner, ',');
        if (parts.Count != 3 || !parts[0].TrimStart().StartsWith("in ")
            || !MixStop(parts[1], dark, out var a, out var pa) || !MixStop(parts[2], dark, out var b, out var pb))
            return null;
        if (pa is null && pb is null) (pa, pb) = (0.5f, 0.5f);
        else if (pa is null) pa = 1 - pb!.Value;
        else if (pb is null) pb = 1 - pa.Value;
        var sum = pa.Value + pb!.Value;
        var mixed = Mix(a, pa.Value, b, pb.Value);
        return sum < 1 ? mixed with { W = mixed.W * sum } : mixed;
    }

    private static bool MixStop(string text, bool dark, out Vector4 color, out float? percent)
    {
        color = default; percent = null;
        string? colorText = null;
        foreach (var token in CssText.SplitTopLevel(text.Trim(), ' '))
        {
            if (token.EndsWith('%') && float.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                percent = Math.Clamp(p / 100f, 0, 1);
            else colorText = colorText is null ? token : colorText + " " + token;
        }
        if (colorText is null || Parse(colorText, dark) is not { } c) return false;
        color = c;
        return true;
    }

    private static Vector4? Hex(string hex)
    {
        if (hex.Length is 3 or 4) hex = string.Concat(Array.ConvertAll(hex.ToCharArray(), ch => $"{ch}{ch}"));
        if (hex.Length is not (6 or 8) || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n)) return null;
        if (hex.Length == 6) n = (n << 8) | 0xFF;
        return new Vector4(((n >> 24) & 255) / 255f, ((n >> 16) & 255) / 255f, ((n >> 8) & 255) / 255f, (n & 255) / 255f);
    }

    private static Vector4? ParseChannels(string inner, Func<List<string>, Vector4> convert)
    {
        try
        {
            var slash = inner.Split('/');
            var list = new List<string>(inner.Contains(',') && slash.Length == 1
                ? CssText.SplitTopLevel(inner, ',') : CssText.SplitTopLevel(slash[0], ' '));
            if (slash.Length == 2) list.Add(slash[1]);
            for (var i = 0; i < list.Count; i++) list[i] = list[i].Trim();
            list.RemoveAll(s => s.Length == 0);
            return list.Count >= 3 ? convert(list) : null;
        }
        catch (FormatException) { return null; }
    }

    private static float Num(string s, float percentOf = 1f)
    {
        s = s.Trim();
        if (s == "none") return 0;
        if (s.EndsWith('%')) return float.Parse(s[..^1], CultureInfo.InvariantCulture) / 100f * percentOf;
        if (s.EndsWith("deg")) return float.Parse(s[..^3], CultureInfo.InvariantCulture);
        return float.Parse(s, CultureInfo.InvariantCulture);
    }

    private static float Alpha(List<string> c) => c.Count > 3 ? Math.Clamp(Num(c[3]), 0, 1) : 1;

    private static Vector4 FromHsl(List<string> c)
    {
        var h = Num(c[0]) % 360 / 360f;
        if (h < 0) h += 1;
        float s = Num(c[1].EndsWith('%') ? c[1] : c[1] + "%"), l = Num(c[2].EndsWith('%') ? c[2] : c[2] + "%");
        float Hue(float t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            float q = l < 0.5f ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            return t < 1 / 6f ? p + (q - p) * 6 * t : t < 0.5f ? q : t < 2 / 3f ? p + (q - p) * (2 / 3f - t) * 6 : p;
        }
        return new Vector4(Hue(h + 1 / 3f), Hue(h), Hue(h - 1 / 3f), Alpha(c));
    }

    private static Vector4 FromOkLab(float l, float a, float b, float alpha)
    {
        float l_ = l + 0.3963377774f * a + 0.2158037573f * b;
        float m_ = l - 0.1055613458f * a - 0.0638541728f * b;
        float s_ = l - 0.0894841775f * a - 1.2914855480f * b;
        float lc = l_ * l_ * l_, mc = m_ * m_ * m_, sc = s_ * s_ * s_;
        static float Gamma(float x) { x = Math.Clamp(x, 0, 1); return x <= 0.0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1 / 2.4f) - 0.055f; }
        return new Vector4(
            Gamma(4.0767416621f * lc - 3.3077115913f * mc + 0.2309699292f * sc),
            Gamma(-1.2684380046f * lc + 2.6097574011f * mc - 0.3413193965f * sc),
            Gamma(-0.0041960863f * lc - 0.7034186147f * mc + 1.7076147010f * sc), alpha);
    }

    private static Vector4 Rgb(uint hex) => new(((hex >> 16) & 255) / 255f, ((hex >> 8) & 255) / 255f, (hex & 255) / 255f, 1);

    private static readonly Dictionary<string, Vector4> Named = new()
    {
        ["transparent"] = Transparent, ["black"] = Rgb(0x000000), ["white"] = Rgb(0xFFFFFF), ["red"] = Rgb(0xFF0000),
        ["green"] = Rgb(0x008000), ["blue"] = Rgb(0x0000FF), ["yellow"] = Rgb(0xFFFF00), ["gray"] = Rgb(0x808080),
        ["grey"] = Rgb(0x808080), ["silver"] = Rgb(0xC0C0C0), ["darkgray"] = Rgb(0xA9A9A9), ["darkgrey"] = Rgb(0xA9A9A9),
        ["lightgray"] = Rgb(0xD3D3D3), ["lightgrey"] = Rgb(0xD3D3D3), ["dimgray"] = Rgb(0x696969), ["dimgrey"] = Rgb(0x696969),
        ["gainsboro"] = Rgb(0xDCDCDC), ["whitesmoke"] = Rgb(0xF5F5F5), ["slategray"] = Rgb(0x708090), ["orange"] = Rgb(0xFFA500),
        ["orangered"] = Rgb(0xFF4500), ["gold"] = Rgb(0xFFD700), ["goldenrod"] = Rgb(0xDAA520), ["chocolate"] = Rgb(0xD2691E),
        ["brown"] = Rgb(0xA52A2A), ["maroon"] = Rgb(0x800000), ["darkred"] = Rgb(0x8B0000), ["crimson"] = Rgb(0xDC143C),
        ["tomato"] = Rgb(0xFF6347), ["coral"] = Rgb(0xFF7F50), ["salmon"] = Rgb(0xFA8072), ["pink"] = Rgb(0xFFC0CB),
        ["hotpink"] = Rgb(0xFF69B4), ["deeppink"] = Rgb(0xFF1493), ["magenta"] = Rgb(0xFF00FF), ["fuchsia"] = Rgb(0xFF00FF),
        ["violet"] = Rgb(0xEE82EE), ["plum"] = Rgb(0xDDA0DD), ["orchid"] = Rgb(0xDA70D6), ["purple"] = Rgb(0x800080),
        ["rebeccapurple"] = Rgb(0x663399), ["indigo"] = Rgb(0x4B0082), ["lavender"] = Rgb(0xE6E6FA), ["navy"] = Rgb(0x000080),
        ["darkblue"] = Rgb(0x00008B), ["midnightblue"] = Rgb(0x191970), ["royalblue"] = Rgb(0x4169E1), ["dodgerblue"] = Rgb(0x1E90FF),
        ["steelblue"] = Rgb(0x4682B4), ["skyblue"] = Rgb(0x87CEEB), ["deepskyblue"] = Rgb(0x00BFFF), ["lightblue"] = Rgb(0xADD8E6),
        ["lightsteelblue"] = Rgb(0xB0C4DE), ["cyan"] = Rgb(0x00FFFF), ["aqua"] = Rgb(0x00FFFF), ["teal"] = Rgb(0x008080),
        ["turquoise"] = Rgb(0x40E0D0), ["lime"] = Rgb(0x00FF00), ["limegreen"] = Rgb(0x32CD32), ["seagreen"] = Rgb(0x2E8B57),
        ["forestgreen"] = Rgb(0x228B22), ["darkgreen"] = Rgb(0x006400), ["olive"] = Rgb(0x808000), ["khaki"] = Rgb(0xF0E68C),
        ["beige"] = Rgb(0xF5F5DC), ["ivory"] = Rgb(0xFFFFF0), ["wheat"] = Rgb(0xF5DEB3), ["tan"] = Rgb(0xD2B48C),
        ["canvas"] = Rgb(0x1E1E1E), ["canvastext"] = Rgb(0xFFFFFF),
    };
}
