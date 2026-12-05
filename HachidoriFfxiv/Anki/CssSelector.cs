namespace HachidoriFfxiv.Anki;

/// <summary>Element.matches for Yomitan's structured-content-style.json selectors on detached fragments.</summary>
public static class CssSelector
{
    private sealed record Step(string Compound, char Combinator);

    public static bool Matches(HtmlElement element, string selectorList)
    {
        var selectors = AnkiInternal.SplitTopLevel(selectorList, ',', brackets: true);
        return !selectors.Any(s => s.Contains("::", StringComparison.Ordinal))
            && selectors.Any(s => { var steps = Parse(s); return MatchFrom(element, steps, steps.Count - 1); });
    }

    private static List<Step> Parse(string selector)
    {
        var steps = new List<Step>();
        char combinator = '\0'; int depth = 0;
        var cur = new StringBuilder();
        void Flush() { if (cur.Length > 0) { steps.Add(new(cur.ToString(), combinator)); cur.Clear(); combinator = ' '; } }
        foreach (var c in selector)
        {
            if (c is '(' or '[') depth++;
            if (c is ')' or ']') depth--;
            if (depth == 0 && c is ' ' or '>' or '~' or '+') { Flush(); if (c != ' ') combinator = c; continue; }
            cur.Append(c);
        }
        Flush();
        if (steps.Count > 0) steps[0] = steps[0] with { Combinator = '\0' };
        return steps;
    }

    private static bool MatchFrom(HtmlElement element, List<Step> steps, int index) =>
        MatchesCompound(element, steps[index].Compound) && (index == 0 || steps[index].Combinator switch
        {
            '>' => element.Parent is { } p && MatchFrom(p, steps, index - 1),
            '~' => PreviousSiblings(element).Any(s => MatchFrom(s, steps, index - 1)),
            '+' => PreviousSiblings(element).FirstOrDefault() is { } prev && MatchFrom(prev, steps, index - 1),
            _ => Ancestors(element).Any(a => MatchFrom(a, steps, index - 1)),
        });

    private static IEnumerable<HtmlElement> Ancestors(HtmlElement el) { for (var p = el.Parent; p is not null; p = p.Parent) yield return p; }

    private static IEnumerable<HtmlElement> PreviousSiblings(HtmlElement el)
    {
        if (el.Parent is null) yield break;
        var siblings = el.Parent.Children.OfType<HtmlElement>().ToList();
        for (var i = siblings.IndexOf(el) - 1; i >= 0; i--) yield return siblings[i];
    }

    private static bool MatchesCompound(HtmlElement el, string compound)
    {
        var i = 0;
        while (i < compound.Length && (char.IsAsciiLetterOrDigit(compound[i]) || compound[i] is '-' or '_' or '*')) i++;
        if (i > 0 && compound[..i] != "*" && !compound[..i].Equals(el.Tag, StringComparison.OrdinalIgnoreCase)) return false;
        while (i < compound.Length)
        {
            var c = compound[i];
            if (c == '.') { if (!el.ClassList.Contains(ReadIdent(compound, ref i))) return false; }
            else if (c == '#') { if (el.GetAttribute("id") != ReadIdent(compound, ref i)) return false; }
            else if (c == '[') { var end = compound.IndexOf(']', i); if (end < 0 || !MatchesAttribute(el, compound[(i + 1)..end])) return false; i = end + 1; }
            else if (c == ':')
            {
                var start = ++i;
                while (i < compound.Length && (char.IsAsciiLetterOrDigit(compound[i]) || compound[i] == '-')) i++;
                string name = compound[start..i]; string? arg = null;
                if (i < compound.Length && compound[i] == '(')
                {
                    int depth = 0, open = i;
                    for (; i < compound.Length; i++) if (compound[i] == '(') depth++; else if (compound[i] == ')' && --depth == 0) break;
                    arg = compound[(open + 1)..i++];
                }
                if (name != "not" || arg is null || MatchesCompound(el, arg.Trim())) return false;
            }
            else return false;
        }
        return true;
    }

    private static string ReadIdent(string text, ref int i)
    {
        var start = ++i;
        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '-' or '_' || text[i] > 0x7f)) i++;
        return text[start..i];
    }

    private static bool MatchesAttribute(HtmlElement el, string test)
    {
        var (name, op, raw) = AnkiInternal.SplitAttribute(test);
        if (op is null) return el.HasAttribute(name);
        if (el.GetAttribute(name) is not { } actual) return false;
        var expected = raw!.Trim('"', '\'');
        return op switch
        {
            "^=" => expected.Length > 0 && actual.StartsWith(expected, StringComparison.Ordinal),
            "$=" => expected.Length > 0 && actual.EndsWith(expected, StringComparison.Ordinal),
            "*=" => expected.Length > 0 && actual.Contains(expected, StringComparison.Ordinal),
            "~=" => actual.Split(' ').Contains(expected),
            "|=" => actual == expected || actual.StartsWith(expected + "-", StringComparison.Ordinal),
            _ => actual == expected,
        };
    }
}

/// <summary>Yomitan's CssStyleApplier.applyClassStyles with bundled structured-content-style.json.</summary>
public static class StructuredContentStyle
{
    private sealed record Rule(string Selectors, string CssText);
    private static readonly Lazy<List<Rule>> Rules = new(() =>
    {
        using var stream = typeof(StructuredContentStyle).Assembly.GetManifestResourceStream("HachidoriFfxiv.Anki.structured-content-style.json")
            ?? throw new InvalidOperationException("The bundled structured-content-style.json is missing.");
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.EnumerateArray().Select(r => new Rule(
            string.Join(',', r.GetProperty("selectors").EnumerateArray().Select(s => s.GetString())),
            string.Concat(r.GetProperty("styles").EnumerateArray().Select(s => $"{s[0].GetString()}:{s[1].GetString()};")))).ToList();
    });
    private static readonly Dictionary<string, List<Rule>> Candidates = [];

    private static List<Rule> RulesForClass(string className)
    {
        lock (Candidates)
        {
            if (Candidates.TryGetValue(className, out var rules)) return rules;
            var tokens = className.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries);
            return Candidates[className] = Rules.Value.Where(rule => tokens.Any(token =>
            {
                for (var s = rule.Selectors.IndexOf('.' + token, StringComparison.Ordinal); s >= 0; s = rule.Selectors.IndexOf('.' + token, s + 1, StringComparison.Ordinal))
                    if (s + token.Length + 1 is var next && (next >= rule.Selectors.Length || !(char.IsAsciiLetterOrDigit(rule.Selectors[next]) || rule.Selectors[next] is '_' or '-'))) return true;
                return false;
            })).ToList();
        }
    }

    public static void Apply(HtmlElement root)
    {
        var styled = new List<(HtmlElement, string)>();
        foreach (var el in root.Descendants().Where(e => e.HasAttribute("class")))
            if (string.Concat(RulesForClass(el.ClassName).Where(r => CssSelector.Matches(el, r.Selectors)).Select(r => r.CssText)) is { Length: > 0 } css)
                styled.Add((el, css + el.Style.CssText));
        foreach (var (el, cssText) in styled) el.SetAttribute("style", cssText);
    }
}
