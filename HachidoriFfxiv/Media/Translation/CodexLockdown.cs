namespace HachidoriFfxiv.Media;

/// <summary>
/// Codex is a coding agent that can run commands and read files, and a sentence to translate can be chat written by another
/// player. These options leave it nothing to act with: no commands, files, web, browser or apps, and none of the MCP servers
/// or rules from the user's own Codex setup.
/// </summary>
internal static class CodexLockdown
{
    private static readonly string[] Tools =
    [
        "shell_tool", "unified_exec", "shell_snapshot", "view_image", "code_mode", "code_mode_host", "apps", "plugins", "remote_plugin", "hooks", "browser_use", "browser_use_external",
        "browser_use_full_cdp_access", "in_app_browser", "computer_use", "multi_agent", "memories", "image_generation", "tool_suggest", "skill_mcp_dependency_install", "goals", "sleep_tool", "workspace_dependencies",
    ];
    private static readonly string[][] Options = [["--ignore-user-config"], ["--ignore-rules"], ["--web-search", "disabled"], ["--no-read-memories"], ["--no-subagents"]];
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<string>>> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The options this Codex version supports, asked for once per session.</summary>
    public static async Task<IReadOnlyList<string>> OptionsAsync(string exe, CancellationToken ct)
    {
        try { return await Known.GetOrAdd(exe, AskAsync).WaitAsync(ct).ConfigureAwait(false); }
        catch { Forget(exe); throw; }
    }

    /// <summary>Codex may have been updated in the meantime.</summary>
    public static void Forget(string exe) => Known.TryRemove(exe, out _);

    private static async Task<IReadOnlyList<string>> AskAsync(string exe)
    {
        var help = ProcessRunner.RunAsync(exe, ["exec", "--help"], TimeSpan.FromSeconds(20), label: "Codex");
        var features = ProcessRunner.RunAsync(exe, ["features", "list"], TimeSpan.FromSeconds(20), label: "Codex");
        return For((await help.ConfigureAwait(false)).StdoutText, (await features.ConfigureAwait(false)).StdoutText);
    }

    internal static IReadOnlyList<string> For(string help, string features)
    {
        var offered = features.Split('\n').Select(static l => l.Split(' ', 2)[0].Trim()).ToHashSet(StringComparer.Ordinal);
        if (!offered.Contains("shell_tool") || !help.Contains("--ignore-user-config", StringComparison.Ordinal))
            throw new InvalidOperationException("this Codex version cannot switch off its tools, so it could read your files. Update Codex or choose another translation provider.");
        return [.. Options.Where(o => help.Contains(o[0], StringComparison.Ordinal)).SelectMany(static o => o), .. Tools.Where(offered.Contains).SelectMany(static t => new[] { "--disable", t })];
    }
}
