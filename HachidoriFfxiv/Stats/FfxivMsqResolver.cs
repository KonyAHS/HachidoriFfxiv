using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace HachidoriFfxiv.Stats;

/// <summary>
/// Builds a live <see cref="MsqQuestIndex"/> from the player's installed FFXIV Excel sheets
/// (so current patches and future expansions work automatically) and detects the character's
/// real MSQ position via <see cref="QuestManager"/>.
/// </summary>
public sealed class FfxivMsqResolver
{
    private readonly IDataManager dataManager;
    private readonly object sync = new();

    private MsqQuestIndex? index;
    private bool loading;
    private string? loadError;

    public FfxivMsqResolver(IDataManager dataManager)
    {
        this.dataManager = dataManager;
    }

    public MsqQuestIndex? Index => index;
    public bool IsLoading => loading;
    public string? LoadError => loadError;

    /// <summary>Starts loading the MSQ quest index on a background thread once (safe to call every frame).</summary>
    public void EnsureLoaded()
    {
        if (index is not null || loading)
            return;

        lock (sync)
        {
            if (index is not null || loading)
                return;
            loading = true;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var built = BuildIndex();
                index = built;
                loadError = null;
                DiagnosticLog.Milestone("stats", $"Indexed {built.Quests.Count} live FFXIV MSQ quests ({built.TotalMsqChars:N0} Japanese dialogue chars across {ExpansionEstimates.All.Count} expansions).");
            }
            catch (Exception ex)
            {
                loadError = ex.Message;
                DiagnosticLog.Write("stats", $"Failed to index FFXIV MSQ quests: {ex.Message}");
            }
            finally
            {
                loading = false;
            }
        });
    }

    /// <summary>
    /// Detects the logged-in character's exact MSQ position from <see cref="QuestManager"/>,
    /// ignoring New Game+ replays of already-completed quests and distinguishing caught-up
    /// completion from an active quest. Must be called on the main game/UI thread.
    /// </summary>
    public unsafe MsqLivePosition? DetectLivePosition()
    {
        var idx = index;
        if (idx is null || idx.Quests.Count == 0)
            return null;

        if (DalamudServices.PlayerState is not { IsLoaded: true })
            return null;

        var qm = QuestManager.Instance();
        if (qm == null)
            return null;

        // 1. Prefer an actively accepted, not-yet-completed MSQ quest (ignoring New Game+ replays).
        var acceptedIdx = -1;
        for (var i = 0; i < idx.Quests.Count; i++)
        {
            var q = idx.Quests[i];
            if (qm->IsQuestAccepted(q.RowId) && !QuestManager.IsQuestComplete(q.RowId))
                acceptedIdx = i;
        }
        if (acceptedIdx >= 0)
        {
            var accepted = idx.Quests[acceptedIdx];
            return new MsqLivePosition(
                Quest: accepted,
                IsAccepted: true,
                AllCompleted: false,
                CompletedQuests: acceptedIdx,
                TotalQuests: idx.Quests.Count,
                PositionChars: accepted.CumulativeBeforeChars);
        }

        // 2. Otherwise find the highest completed MSQ quest and point to the next uncompleted quest.
        var lastCompletedIdx = -1;
        for (var i = 0; i < idx.Quests.Count; i++)
        {
            if (QuestManager.IsQuestComplete(idx.Quests[i].RowId))
                lastCompletedIdx = i;
        }

        if (lastCompletedIdx < 0)
            return null;

        if (lastCompletedIdx + 1 < idx.Quests.Count)
        {
            var next = idx.Quests[lastCompletedIdx + 1];
            return new MsqLivePosition(
                Quest: next,
                IsAccepted: false,
                AllCompleted: false,
                CompletedQuests: lastCompletedIdx + 1,
                TotalQuests: idx.Quests.Count,
                PositionChars: next.CumulativeBeforeChars);
        }

        // Player has completed every MSQ quest currently in the game!
        return new MsqLivePosition(
            Quest: idx.Quests[lastCompletedIdx],
            IsAccepted: false,
            AllCompleted: true,
            CompletedQuests: idx.Quests.Count,
            TotalQuests: idx.Quests.Count,
            PositionChars: idx.TotalMsqChars);
    }

    /// <summary>
    /// Detects the logged-in character's current MSQ quest from <see cref="QuestManager"/>.
    /// Must be called on the main game/UI thread.
    /// </summary>
    public unsafe (MsqQuestEntry? Quest, bool IsAccepted) DetectCurrentMsq()
    {
        var pos = DetectLivePosition();
        return pos is null ? (null, false) : (pos.Quest, pos.IsAccepted);
    }

    private MsqQuestIndex BuildIndex()
    {
        var qJa = dataManager.GetExcelSheet<Quest>(ClientLanguage.Japanese);
        var qEn = dataManager.GetExcelSheet<Quest>(ClientLanguage.English);
        var exJa = dataManager.GetExcelSheet<ExVersion>(ClientLanguage.Japanese);
        var exEn = dataManager.GetExcelSheet<ExVersion>(ClientLanguage.English);
        var catEn = dataManager.GetExcelSheet<JournalCategory>(ClientLanguage.English);
        var genEn = dataManager.GetExcelSheet<JournalGenre>(ClientLanguage.English);
        if (qJa is null)
            return new MsqQuestIndex([]);

        var raw = new List<(uint RowId, uint Exp, uint GenreId, ushort SortKey, string GenreJa, string GenreEn, string Ja, string En, int Chars, int Lines)>();

        foreach (var q in qJa)
        {
            var id = q.Id.ExtractText();
            if (string.IsNullOrEmpty(id))
                continue;

            var gid = q.JournalGenre.RowId;
            var genre = q.JournalGenre.ValueNullable;
            var catRef = genre?.JournalCategory;
            var catNameJa = catRef?.ValueNullable?.Name.ExtractText() ?? string.Empty;
            var catNameEn = catRef is { RowId: > 0 } cat ? catEn?.GetRowOrDefault(cat.RowId)?.Name.ExtractText() : null;
            if (!MsqQuestIndex.IsMsqGenre(gid, catNameJa, catNameEn))
                continue;

            var folder = (q.RowId / 100 % 1000).ToString("D3");
            var us = id.LastIndexOf('_');
            if (us >= 0 && int.TryParse(id[(us + 1)..], out var num))
                folder = (num / 100).ToString("D3");

            var jpChars = 0;
            var jpLines = 0;
            try
            {
                var sheet = dataManager.GetExcelSheet<RawRow>(ClientLanguage.Japanese, $"quest/{folder}/{id}");
                if (sheet is not null)
                {
                    foreach (var row in sheet)
                    {
                        var key = row.ReadStringColumn(0).ExtractText();
                        var val = row.ReadStringColumn(1).ExtractText();
                        if (string.IsNullOrWhiteSpace(val))
                            continue;
                        if (key.Contains("_SEQ_", StringComparison.Ordinal)
                            || key.Contains("_TODO_", StringComparison.Ordinal)
                            || key.Contains("_SYSTEM_", StringComparison.Ordinal))
                            continue;
                        var (c, _, _) = NonTrivialWords.CountJapaneseChars(val);
                        if (c > 0)
                        {
                            jpChars += c;
                            jpLines++;
                        }
                    }
                }
            }
            catch
            {
                // Ignore missing/unreadable quest text sheets cleanly.
            }

            var jaName = q.Name.ExtractText();
            var enName = qEn?.GetRowOrDefault(q.RowId)?.Name.ExtractText() ?? string.Empty;
            var genreJa = genre?.Name.ExtractText() ?? string.Empty;
            var genreEn = genEn?.GetRowOrDefault(gid)?.Name.ExtractText() ?? string.Empty;

            raw.Add((q.RowId, q.Expansion.RowId, gid, q.SortKey, genreJa, genreEn, jaName, enName, jpChars, jpLines));
        }

        // Order chronologically across all expansions and patch arcs.
        raw.Sort((a, b) =>
        {
            var c = a.Exp.CompareTo(b.Exp);
            if (c != 0) return c;
            c = a.GenreId.CompareTo(b.GenreId);
            if (c != 0) return c;
            c = a.SortKey.CompareTo(b.SortKey);
            if (c != 0) return c;
            return a.RowId.CompareTo(b.RowId);
        });

        var entries = new List<MsqQuestEntry>(raw.Count);
        long cumulative = 0;
        var expCumulative = new Dictionary<uint, long>();
        var expLines = new Dictionary<uint, int>();

        foreach (var item in raw)
        {
            expCumulative.TryGetValue(item.Exp, out var expBefore);
            expLines.TryGetValue(item.Exp, out var linesBefore);
            var expId = MsqQuestIndex.ExpansionIdFromIndex(item.Exp);
            var shortCode = MsqQuestIndex.ExpansionShortCodeFromIndex(item.Exp);

            entries.Add(new MsqQuestEntry(
                RowId: item.RowId,
                ExpansionId: expId,
                ExpansionShortCode: shortCode,
                JapaneseName: item.Ja,
                EnglishName: item.En,
                GenreName: item.GenreJa,
                QuestChars: item.Chars,
                CumulativeBeforeChars: cumulative,
                ExpansionBeforeChars: expBefore,
                GenreId: item.GenreId,
                GenreEnglishName: item.GenreEn));

            cumulative += item.Chars;
            expCumulative[item.Exp] = expBefore + item.Chars;
            expLines[item.Exp] = linesBefore + item.Lines;
        }

        var built = new MsqQuestIndex(entries);

        // Build live expansion + patch-arc definitions from the installed game sheets for EVERY
        // expansion (2.x–7.x and any future 8.0+ expansions) so patch quests are always accounted for.
        var liveExpansions = new List<FfxivExpansion>();
        foreach (var expGroup in raw.GroupBy(r => r.Exp).OrderBy(g => g.Key))
        {
            var expIndex = expGroup.Key;
            var expId = MsqQuestIndex.ExpansionIdFromIndex(expIndex);
            var shortCode = MsqQuestIndex.ExpansionShortCodeFromIndex(expIndex);
            var enName = exEn?.GetRowOrDefault(expIndex)?.Name.ExtractText();
            var jaName = exJa?.GetRowOrDefault(expIndex)?.Name.ExtractText();
            var msqChars = Math.Max(1L, expCumulative[expIndex]);
            var lines = Math.Max(1, expLines[expIndex]);

            var arcs = new List<FfxivStoryArc>();
            var firstGenre = true;
            foreach (var genreGroup in expGroup.GroupBy(r => r.GenreId).OrderBy(g => g.Key))
            {
                var first = genreGroup.First();
                var arcChars = genreGroup.Sum(r => (long)r.Chars);
                var arcCount = genreGroup.Count();
                var patchLabel = MsqQuestIndex.PatchLabelForGenre(genreGroup.Key, expIndex, firstGenre);
                var arcEn = !string.IsNullOrWhiteSpace(first.GenreEn) ? first.GenreEn : (!string.IsNullOrWhiteSpace(first.GenreJa) ? first.GenreJa : patchLabel);
                var arcJa = !string.IsNullOrWhiteSpace(first.GenreJa) ? first.GenreJa : arcEn;
                arcs.Add(new FfxivStoryArc(
                    GenreId: genreGroup.Key,
                    PatchLabel: patchLabel,
                    Name: arcEn,
                    JapaneseName: arcJa,
                    EstimatedMsqChars: arcChars,
                    QuestCount: arcCount,
                    IsPostPatch: !firstGenre));
                firstGenre = false;
            }

            liveExpansions.Add(new FfxivExpansion(
                Id: expId,
                ShortCode: shortCode,
                Name: !string.IsNullOrWhiteSpace(enName) ? enName : $"Expansion {shortCode}",
                JapaneseName: !string.IsNullOrWhiteSpace(jaName) ? jaName : shortCode,
                EstimatedMsqChars: msqChars,
                EstimatedAllQuestsChars: msqChars * 3,
                EstimatedMsqLines: lines,
                AccentRgba: 0xFF7FD4E6,
                Arcs: arcs));
        }

        if (liveExpansions.Count > 0)
            ExpansionEstimates.ApplyLiveExpansions(liveExpansions);

        return built;
    }
}
