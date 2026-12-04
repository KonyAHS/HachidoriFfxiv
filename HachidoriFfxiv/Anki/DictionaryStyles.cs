using System.Security.Cryptography;

namespace HachidoriFfxiv.Anki;

/// <summary>Sanitizes, renames custom properties, and scopes per-dictionary stylesheets for Anki note fields.</summary>
public static partial class DictionaryStyles
{
    private const int MaxDictionaryStyleBytes = 256 * 1024, MaxDictionaryStylesBytes = 2 * 1024 * 1024;
    private static readonly HashSet<string> StyleVariables = ["--text-color", "--background-color", "--fg", "--canvas", "--font-size-no-units"];
    private static readonly HashSet<string> GroupRules = ["media", "supports", "container"];
    private static readonly HashSet<string> FontFamilies =
    [
        "serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "ui-serif", "ui-sans-serif", "ui-monospace",
        "ui-rounded", "math", "fangsong", "inherit", "initial", "unset", "revert", "revert-layer",
    ];

    [GeneratedRegex(@"""[^""]*""|'[^']*'|/\*[\s\S]*?\*/|\bvar\(\s*(--[A-Za-z0-9_\u0080-\uFFFF-]+)|(?<![A-Za-z0-9_\u0080-\uFFFF-])--[A-Za-z0-9_\u0080-\uFFFF-]+|[()]", RegexOptions.IgnoreCase)]
    private static partial Regex VariableTokens();
    [GeneratedRegex(@"/\*[\s\S]*?\*/")] private static partial Regex CommentRegex();
    [GeneratedRegex(@"</style", RegexOptions.IgnoreCase)] private static partial Regex CloseStyleRegex();
    [GeneratedRegex(@"\s+")] private static partial Regex SpaceRegex();

    private abstract record CssRule;
    private sealed record StyleRule(string Selector, List<(string Property, string Value)> Declarations, List<CssRule> Children) : CssRule { public string Selector { get; set; } = Selector; }
    private sealed record GroupRule(string Name, string Condition, List<CssRule> Rules) : CssRule;

    public static void Apply(HtmlElement host, long generation, IEnumerable<(string Dictionary, string Styles)> entries, Func<string, string> scope)
    {
        var prefix = "--hd" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + "-";
        var seen = new HashSet<string>();
        var total = 0;
        foreach (var (dictionary, styles) in entries)
        {
            var bytes = Encoding.UTF8.GetByteCount(styles);
            if (dictionary.Length == 0 || styles.Length == 0 || !seen.Add(dictionary) || bytes > MaxDictionaryStyleBytes || total + bytes > MaxDictionaryStylesBytes) continue;
            total += bytes;
            var rules = Filter(Parse(CommentRegex().Replace(styles, "")), prefix);
            Prefix(rules, NormalizeSelector(scope(dictionary)));
            var style = new HtmlElement("style");
            style.SetData("hoshidictsDictionaryStyle", dictionary);
            style.SetData("hoshidictsGeneration", generation.ToString(CultureInfo.InvariantCulture));
            style.Append(CloseStyleRegex().Replace(string.Join("\n", rules.Select(Serialize)), m => @"<\/" + m.Value[2..]));
            host.Append(style);
        }
    }

    public static string GlossaryScope(string dictionary) => $".yomitan-glossary [data-dictionary={CssEscape(dictionary)}]";

    private static List<CssRule> Parse(string css)
    {
        var rules = new List<CssRule>();
        for (var i = 0; i < css.Length;)
        {
            while (i < css.Length && char.IsWhiteSpace(css[i])) i++;
            if (i >= css.Length) break;
            var (stop, at) = AnkiInternal.ScanTo(css, i, '{', ';');
            var prelude = css[i..Math.Min(stop, css.Length)].Trim();
            if (stop >= css.Length) break;
            if (at == ';') { i = stop + 1; continue; }
            var end = AnkiInternal.MatchingBrace(css, stop);
            var body = css[(stop + 1)..Math.Min(end, css.Length)];
            i = end + 1;
            if (prelude.StartsWith('@'))
            {
                var n = 1;
                while (n < prelude.Length && (char.IsAsciiLetterOrDigit(prelude[n]) || prelude[n] == '-')) n++;
                var name = prelude[1..n].ToLowerInvariant();
                if (GroupRules.Contains(name))
                    rules.Add(new GroupRule(name, Collapse(prelude[n..].Trim()), Parse(body)));
            }
            else if (prelude.Length > 0)
            {
                var (decls, children) = StyleBody(body);
                rules.Add(new StyleRule(prelude, decls, children));
            }
        }
        return rules;
    }

    private static (List<(string, string)>, List<CssRule>) StyleBody(string body)
    {
        var decls = new StringBuilder();
        var children = new List<CssRule>();
        for (var i = 0; i < body.Length;)
        {
            var (stop, found) = AnkiInternal.ScanTo(body, i, '{', ';');
            if (found == '{') { var end = AnkiInternal.MatchingBrace(body, stop); children.AddRange(Parse(body[i..Math.Min(end + 1, body.Length)])); i = end + 1; continue; }
            decls.Append(body[i..Math.Min(stop + 1, body.Length)]);
            i = stop + 1;
        }
        return (Declarations(decls.ToString()), children);
    }

    private static List<(string, string)> Declarations(string body)
    {
        var list = new List<(string, string)>();
        foreach (var part in CssValues.SplitDeclarations(body))
        {
            if (part.Contains('{')) continue;
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            string prop = part[..colon].Trim(), val = part[(colon + 1)..].Trim();
            if (val.Length == 0) continue;
            if (!prop.StartsWith("--", StringComparison.Ordinal)) { prop = prop.ToLowerInvariant(); val = CssValues.Normalize(prop, val) ?? val; }
            list.RemoveAll(d => d.Item1 == prop);
            list.Add((prop, val));
        }
        return list;
    }

    private static List<CssRule> Filter(List<CssRule> rules, string prefix)
    {
        var kept = new List<CssRule>();
        foreach (var rule in rules)
        {
            if (rule is StyleRule style && IsSafe(style))
            {
                RenameVariables(style, prefix);
                var children = Filter(style.Children, prefix);
                style.Children.Clear();
                style.Children.AddRange(children);
                kept.Add(style);
            }
            else if (rule is GroupRule group) kept.Add(group with { Rules = Filter(group.Rules, prefix) });
        }
        return kept;
    }

    private static bool IsSafe(StyleRule rule)
    {
        var text = Block(rule.Declarations);
        return !text.Contains('\\') && !AnkiInternal.UnsafeStyleFunction().IsMatch(text)
            && rule.Declarations.Where(d => d.Property == "font-family").All(d => d.Value.Split(',').All(f => FontFamilies.Contains(f.Trim().ToLowerInvariant())));
    }

    private static void RenameVariables(StyleRule rule, string prefix)
    {
        var text = Block(rule.Declarations);
        if (!text.Contains("--", StringComparison.Ordinal)) return;
        var suffixes = new Stack<string>();
        var renamed = VariableTokens().Replace(text, m =>
        {
            var tok = m.Value;
            var variable = m.Groups[1].Success ? m.Groups[1].Value : null;
            var name = variable ?? (tok.StartsWith("--", StringComparison.Ordinal) ? tok : null);
            if (name is not null && !StyleVariables.Contains(name))
            {
                if (variable is not null) suffixes.Push("");
                var at = tok.IndexOf(name, StringComparison.Ordinal);
                return tok[..at] + prefix + name[2..] + tok[(at + name.Length)..];
            }
            if (variable is not null)
            {
                var numeric = variable == "--font-size-no-units";
                suffixes.Push(numeric ? " * 1)" : " 100%, transparent)");
                return (numeric ? "calc(" : "color-mix(in srgb, ") + tok;
            }
            if (tok == "(") suffixes.Push("");
            return tok == ")" ? tok + (suffixes.Count > 0 ? suffixes.Pop() : "") : tok;
        });
        rule.Declarations.Clear();
        rule.Declarations.AddRange(Declarations(renamed));
    }

    private static void Prefix(List<CssRule> rules, string? scope)
    {
        foreach (var rule in rules)
        {
            if (rule is StyleRule s)
            {
                s.Selector = string.Join(", ", AnkiInternal.SplitTopLevel(s.Selector, ',', brackets: true, escapes: true)
                    .Select(sel => scope is null ? NormalizeSelector(sel) : $"{scope} {NormalizeSelector(sel)}"));
                Prefix(s.Children, null);
            }
            else if (rule is GroupRule g) Prefix(g.Rules, scope);
        }
    }

    private static string Block(List<(string Property, string Value)> decls) => string.Join(' ', decls.Select(d => $"{d.Property}: {d.Value};"));

    private static string Serialize(CssRule rule) => rule switch
    {
        StyleRule { Children.Count: > 0 } n => $"{n.Selector} {{\n{(n.Declarations.Count > 0 ? $"  {Block(n.Declarations)}\n" : "")}{string.Concat(n.Children.Select(c => "  " + Serialize(c).Replace("\n", "\n  ") + "\n"))}}}",
        StyleRule s => s.Declarations.Count == 0 ? $"{s.Selector} {{ }}" : $"{s.Selector} {{ {Block(s.Declarations)} }}",
        GroupRule g => $"@{g.Name} {g.Condition} {{\n{string.Concat(g.Rules.Select(r => "  " + Serialize(r) + "\n"))}}}",
        _ => "",
    };

    public static string NormalizeSelector(string selector)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < selector.Length; i++)
        {
            var c = selector[i];
            if (c == '[')
            {
                var end = AnkiInternal.ScanTo(selector, i + 1, ']').Index;
                sb.Append(NormalizeAttribute(selector[(i + 1)..Math.Min(end, selector.Length)]));
                i = end;
            }
            else if (c is '>' or '+' or '~')
            {
                while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
                sb.Append(' ').Append(c).Append(' ');
                while (i + 1 < selector.Length && char.IsWhiteSpace(selector[i + 1])) i++;
            }
            else if (char.IsWhiteSpace(c)) { if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' '); }
            else sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string NormalizeAttribute(string test)
    {
        var (name, op, raw) = AnkiInternal.SplitAttribute(test);
        if (op is null) return $"[{name}]";
        var flag = "";
        if (raw!.Length > 2 && raw[^2] == ' ' && raw[^1] is 'i' or 's') { flag = " " + raw[^1]; raw = raw[..^2].Trim(); }
        var val = raw.Length >= 2 && raw[0] is '"' or '\'' && raw[^1] == raw[0] ? raw[1..^1] : CssUnescape(raw);
        return $"[{name}{op}\"{val.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"{flag}]";
    }

    private static string CssUnescape(string value)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 >= value.Length) { sb.Append(value[i]); continue; }
            var j = i + 1;
            while (j < value.Length && j - i - 1 < 6 && char.IsAsciiHexDigit(value[j])) j++;
            if (j > i + 1)
            {
                sb.Append(char.ConvertFromUtf32(Convert.ToInt32(value[(i + 1)..j], 16)));
                if (j < value.Length && value[j] == ' ') j++;
                i = j - 1;
            }
            else sb.Append(value[++i]);
        }
        return sb.ToString();
    }

    public static string CssEscape(string value)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\0') sb.Append('\uFFFD');
            else if (c is >= '\u0001' and <= '\u001f' or '\u007f' || (i == 0 && char.IsAsciiDigit(c)) || (i == 1 && char.IsAsciiDigit(c) && value[0] == '-'))
                sb.Append('\\').Append(((int)c).ToString("x")).Append(' ');
            else if (i == 0 && c == '-' && value.Length == 1) sb.Append("\\-");
            else if (c >= 0x80 || c is '-' or '_' || char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else sb.Append('\\').Append(c);
        }
        return sb.ToString();
    }

    private static string Collapse(string text) => SpaceRegex().Replace(text, " ").Replace("( ", "(").Replace(" )", ")").Replace(":", ": ").Replace(":  ", ": ");
}
