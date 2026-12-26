using Dalamud.Game;
using Lumina.Data.Structs.Excel;
using Lumina.Excel;
using Lumina.Text.ReadOnly;

namespace HachidoriFfxiv.Capture;

/// <summary>
/// Looks up lines on screen in the game's own text sheets: the lines that follow, the official text in another
/// language, and the voice file. The index is built on the first story line after a game update and then kept on disk.
/// </summary>
public sealed partial class StoryText(string cachePath) : IDisposable
{
    private static readonly string[] StoryFolders = ["quest/", "cut_scene/", "custom/", "opening/", "dungeon/", "raid/", "content/", "transport/", "leve/", "shop/", "warp/"];
    private static readonly string[] TalkSheets = ["DefaultTalk", "NpcYell", "InstanceContentTextData", "Balloon", "PublicContentTextData", "ContentTalk"];
    private static readonly TimeSpan BuildWait = TimeSpan.FromSeconds(12);

    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private Task<StoryTextIndex?>? loading;
    private StoryLocation? current;

    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();

    /// <summary>Follows the story, so a line that several quests share resolves to the right one.</summary>
    public async Task<IReadOnlyList<string>> AdvanceAsync(string line, int upcoming)
    {
        if (await LocateAsync(line).ConfigureAwait(false) is not { } at) return [];
        lock (gate) current = at;
        return at.Column == 1 && at.Sheet.Contains('/') ? Following(at, upcoming) : [];
    }

    private static List<string> Following(StoryLocation at, int count)
    {
        var lines = new List<string>(count);
        if (Sheet(at.Sheet, ClientLanguage.Japanese) is not { } sheet) return lines;
        for (uint row = at.Row + 1, end = at.Row + (uint)count * 3; row <= end && lines.Count < count; row++)
        {
            if (sheet.GetRowOrDefault(row) is not { } next) continue;
            if (StoryKey.IsSpoken(next.ReadStringColumn(0).ExtractText()) && next.ReadStringColumn(1).ExtractText() is { Length: > 1 } text) lines.Add(text);
        }
        return lines;
    }

    /// <summary>The published text of a line in <paramref name="language"/>, with names and pronouns filled in for this character. Null when the line is not story text.</summary>
    public async Task<string?> OfficialAsync(string line, string language)
    {
        if (LanguageFor(language) is not { } target || await LocateAsync(line).ConfigureAwait(false) is not { } at) return null;
        if (Sheet(at.Sheet, target)?.GetRowOrDefault(at.Row) is not { } row) return null;
        var text = await DalamudServices.Framework.RunOnFrameworkThread(() => DalamudServices.SeStringEvaluator.Evaluate(row.ReadStringColumn(at.Column), default, target).ExtractText()).ConfigureAwait(false);
        text = Whitespace().Replace(text.Replace("\u00AD", string.Empty, StringComparison.Ordinal), " ").Trim();
        return text.Length > 0 ? text : null;
    }

    /// <summary>The Japanese voice file of a cutscene line. Its name follows from the line's text key.</summary>
    public async Task<string?> VoiceFileAsync(string line)
    {
        if (await LocateAsync(line).ConfigureAwait(false) is not { } at || Sheet(at.Sheet, ClientLanguage.Japanese)?.GetRowOrDefault(at.Row) is not { } row) return null;
        return at.Sheet.Contains('/') ? StoryKey.VoiceFiles(row.ReadStringColumn(0).ExtractText()).FirstOrDefault(DalamudServices.DataManager.FileExists) : null;
    }

    private static ClientLanguage? LanguageFor(string name) => name.Trim().ToLowerInvariant() switch
    {
        "english" or "en" or "en-us" or "en-gb" => ClientLanguage.English,
        "german" or "deutsch" or "de" => ClientLanguage.German,
        "french" or "français" or "fr" => ClientLanguage.French,
        _ => null,
    };

    private static ExcelSheet<RawRow>? Sheet(string name, ClientLanguage language)
    {
        try { return DalamudServices.DataManager.GetExcelSheet<RawRow>(language, name); }
        catch (Exception ex) { DiagnosticLog.Write("story", $"Could not read {name} ({language}): {ex.Message}", DiagLevel.Debug); return null; }
    }

    private async Task<StoryLocation?> LocateAsync(string line)
    {
        if (StoryTextIndex.Hash(line) is null || lifetime.IsCancellationRequested) return null;
        Task<StoryTextIndex?> pending;
        StoryLocation? previous;
        lock (gate) (pending, previous) = (loading ??= Task.Factory.StartNew(LoadOrBuild, lifetime.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default), current);
        try { return (await pending.WaitAsync(BuildWait, lifetime.Token).ConfigureAwait(false))?.Locate(line, previous); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return null; }
    }

    private StoryTextIndex? LoadOrBuild()
    {
        try
        {
            var version = string.Join(',', DalamudServices.DataManager.GameData.Repositories.OrderBy(static r => r.Key, StringComparer.Ordinal).Select(static r => $"{r.Key}={r.Value.Version}"));
            if (File.Exists(cachePath))
            {
                using var saved = File.OpenRead(cachePath);
                if (StoryTextIndex.TryLoad(saved, version) is { } known) return known;
            }
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            var started = DiagnosticLog.Now();
            var index = Build();
            using var output = new MemoryStream();
            index.Save(output, version);
            SafeIo.WriteAtomically(cachePath, output.ToArray());
            DiagnosticLog.Milestone("story", $"Indexed {index.Count:N0} lines of game text in {PerfTelemetry.ElapsedMs(started):0} ms.");
            return index;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) { DiagnosticLog.Fault("story", ex, "Could not index the game's story text"); return null; }
    }

    private StoryTextIndex Build()
    {
        var builder = new StoryTextIndex.Builder();
        var names = DalamudServices.DataManager.GameData.Excel.SheetNames;
        var story = names.Where(static n => StoryFolders.Any(f => n.StartsWith(f, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.OrdinalIgnoreCase).Concat(TalkSheets);
        // A module keeps every sheet it opened, so a fresh one per batch lets the text go again instead of staying in the game's memory.
        foreach (var batch in story.Chunk(500))
        {
            var module = new ExcelModule(DalamudServices.DataManager.GameData);
            foreach (var name in batch)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                try { AddSheet(builder, name, module.GetSheet<RawRow>(Lumina.Data.Language.Japanese, name), keyed: name.Contains('/')); }
                catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Write("story", $"Skipped {name}: {ex.Message}", DiagLevel.Debug); }
            }
        }
        return builder.Build();
    }

    /// <summary>Story sheets hold a key and a text. The shared talk sheets hold text in any of their string columns.</summary>
    private static void AddSheet(StoryTextIndex.Builder builder, string name, ExcelSheet<RawRow> sheet, bool keyed)
    {
        builder.AddSheet(name);
        var columns = keyed ? [1] : Enumerable.Range(0, Math.Min(16, sheet.Columns.Count)).Where(c => sheet.Columns[c].Type == ExcelColumnDataType.String).ToArray();
        foreach (var row in sheet)
            foreach (var column in columns)
                builder.Add(row.RowId, column, row.ReadStringColumn(column).ExtractText());
    }

    public void Dispose()
    {
        lifetime.Cancel();
        // The build reads the game's files; let it leave before the plugin unloads.
        try { loading?.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        lifetime.Dispose();
    }
}
