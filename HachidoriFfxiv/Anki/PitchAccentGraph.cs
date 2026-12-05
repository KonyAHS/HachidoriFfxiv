namespace HachidoriFfxiv.Anki;

/// <summary>Generates inline SVG pitch accent step graphs for {pitch-accent-graphs} and {pitch-accent-graphs-jj}.</summary>
public static class PitchAccentGraph
{
    private static readonly HashSet<string> SmallKana = "ゃゅょぁぃぅぇぉゎャュョァィゥェォヮ".Select(c => c.ToString()).ToHashSet();

    public static List<string> SplitMorae(string reading)
    {
        var morae = new List<string>();
        foreach (var rune in reading.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            var text = rune.ToString();
            var mark = CharUnicodeInfo.GetUnicodeCategory(rune.Value) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            if (morae.Count > 0 && (SmallKana.Contains(text) || mark)) morae[^1] += text;
            else morae.Add(text);
        }
        return morae;
    }

    public static string Render(string reading, IReadOnlyList<JsonObject> groups, bool showMoraText)
    {
        if (string.IsNullOrWhiteSpace(reading) || groups.Count == 0) return "";
        var morae = SplitMorae(reading);
        if (morae.Count == 0) return "";
        static string WrapList(List<string> xs) => xs.Count == 1 ? xs[0] : $"<ol>{string.Concat(xs.Select(x => $"<li>{x}</li>"))}</ol>";

        var items = new List<string>();
        foreach (var group in groups)
        {
            var svgs = (group["pitches"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(p => RenderSingleSvg(morae, p, showMoraText)).Where(s => s.Length > 0).ToList();
            if (svgs.Count > 0) items.Add(WrapList(svgs));
        }
        return items.Count == 0 ? "" : WrapList(items);
    }

    private static string RenderSingleSvg(List<string> morae, JsonObject pitch, bool showMoraText)
    {
        var high = ComputeHighPattern(morae.Count, pitch);
        if (high is null || high.Length < morae.Count + 1) return "";
        var nasal = (pitch["nasal"] as JsonArray ?? []).Select(n => (int)JsonUtil.Number(n, 0)).ToHashSet();
        var devoice = (pitch["devoice"] as JsonArray ?? []).Select(n => (int)JsonUtil.Number(n, 0)).ToHashSet();

        const int step = 35, padX = 18, highY = 18, lowY = 48;
        int count = morae.Count, width = padX * 2 + count * step, height = showMoraText ? 84 : 66;
        int Y(int i) => high[i] ? highY : lowY;

        var sb = new StringBuilder(512);
        sb.Append($"<svg class=\"pronunciation-graph\" xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {height}\" width=\"{width}\" height=\"{height}\"><path class=\"pronunciation-graph-line\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"3\" d=\"");
        for (var i = 0; i < count; i++) sb.Append(i == 0 ? $"M{padX} {Y(0)}" : $" L{padX + i * step} {Y(i)}");
        int lastX = padX + (count - 1) * step, nextX = padX + count * step;
        sb.Append($"\"/>" + $"<path class=\"pronunciation-graph-line-tail\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-dasharray=\"4 3\" d=\"M{lastX} {Y(count - 1)} L{nextX} {Y(count)}\"/>");

        for (var i = 0; i < count; i++)
        {
            int x = padX + i * step, y = Y(i);
            if (devoice.Contains(i + 1))
                sb.Append($"<circle class=\"pronunciation-graph-dot-devoiced\" cx=\"{x}\" cy=\"{y}\" r=\"5\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-dasharray=\"2 2\"/>");
            else if (high[i] && !high[i + 1])
                sb.Append($"<circle class=\"pronunciation-graph-dot-downstep\" cx=\"{x}\" cy=\"{y}\" r=\"6\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2.5\"/><circle cx=\"{x}\" cy=\"{y}\" r=\"3\" fill=\"currentColor\"/>");
            else
                sb.Append($"<circle class=\"pronunciation-graph-dot\" cx=\"{x}\" cy=\"{y}\" r=\"5\" fill=\"currentColor\"/>");
            if (nasal.Contains(i + 1))
                sb.Append($"<circle class=\"pronunciation-graph-dot-nasal\" cx=\"{x + 7}\" cy=\"{y - 7}\" r=\"2.5\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.5\"/>");
            if (showMoraText)
                sb.Append($"<text x=\"{x}\" y=\"76\" text-anchor=\"middle\" font-size=\"14\" fill=\"currentColor\">{AnkiFields.EscapeHtml(morae[i])}</text>");
        }
        return sb.Append($"<circle class=\"pronunciation-graph-dot-tail\" cx=\"{nextX}\" cy=\"{Y(count)}\" r=\"4.5\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"/></svg>").ToString();
    }

    internal static bool[]? ComputeHighPattern(int moraCount, JsonObject pitch)
    {
        if (moraCount <= 0) return null;
        var pattern = JsonUtil.Str(pitch["pattern"]).Trim();
        if (pattern.Length > 0)
        {
            var res = new bool[moraCount + 1];
            for (var i = 0; i < res.Length; i++) res[i] = (i < pattern.Length ? pattern[i] : pattern[^1]) is 'H' or 'h';
            return res;
        }
        var pos = (int)Math.Round(JsonUtil.Number(pitch["position"], -1));
        if (pos < 0) return null;
        var high = new bool[moraCount + 1];
        if (pos == 1) high[0] = true;
        else for (var i = 1; i < (pos == 0 ? high.Length : Math.Min(pos, high.Length)); i++) high[i] = true;
        return high;
    }
}
