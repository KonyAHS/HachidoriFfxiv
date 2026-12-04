using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace HachidoriFfxiv.Stats;

/// <summary>Builds a live <see cref="MsqQuestIndex"/> from installed FFXIV Excel sheets and detects live MSQ position via <see cref="QuestManager"/>.</summary>
public sealed class FfxivMsqResolver(IDataManager dataManager)
{
    private readonly object sync = new();
    private MsqQuestIndex? index;
    private bool loading;
    private string? loadError;

    public MsqQuestIndex? Index => index;
    public bool IsLoading => loading;
    public string? LoadError => loadError;

    public void EnsureLoaded()
    {
        if (index is not null || loading) return;
        lock (sync) { if (index is not null || loading) return; loading = true; }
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
            finally { loading = false; }
        });
    }

    public unsafe MsqLivePosition? DetectLivePosition()
    {
        var idx = index;
        if (idx is null || idx.Quests.Count == 0 || DalamudServices.PlayerState is not { IsLoaded: true }) return null;
        var qm = QuestManager.Instance();
        if (qm == null) return null;

        int acceptedIdx = -1, lastCompletedIdx = -1;
        for (var i = 0; i < idx.Quests.Count; i++)
        {
            var id = idx.Quests[i].RowId;
            var complete = QuestManager.IsQuestComplete(id);
            if (complete) lastCompletedIdx = i;
            else if (qm->IsQuestAccepted(id)) acceptedIdx = i;
        }
        if (acceptedIdx >= 0)
        {
            var q = idx.Quests[acceptedIdx];
            return new MsqLivePosition(q, true, false, acceptedIdx, idx.Quests.Count, q.CumulativeBeforeChars);
        }
        if (lastCompletedIdx < 0) return null;
        if (lastCompletedIdx + 1 < idx.Quests.Count)
        {
            var next = idx.Quests[lastCompletedIdx + 1];
            return new MsqLivePosition(next, false, false, lastCompletedIdx + 1, idx.Quests.Count, next.CumulativeBeforeChars);
        }
        return new MsqLivePosition(idx.Quests[lastCompletedIdx], false, true, idx.Quests.Count, idx.Quests.Count, idx.TotalMsqChars);
    }

    public (MsqQuestEntry? Quest, bool IsAccepted) DetectCurrentMsq() =>
        DetectLivePosition() is { } pos ? (pos.Quest, pos.IsAccepted) : (null, false);

    private MsqQuestIndex BuildIndex()
    {
        var qJa = dataManager.GetExcelSheet<Quest>(ClientLanguage.Japanese);
        if (qJa is null) return new MsqQuestIndex([]);
        var qEn = dataManager.GetExcelSheet<Quest>(ClientLanguage.English);
        var exJa = dataManager.GetExcelSheet<ExVersion>(ClientLanguage.Japanese);
        var exEn = dataManager.GetExcelSheet<ExVersion>(ClientLanguage.English);
        var catEn = dataManager.GetExcelSheet<JournalCategory>(ClientLanguage.English);
        var genEn = dataManager.GetExcelSheet<JournalGenre>(ClientLanguage.English);

        var raw = new List<(uint RowId, uint Exp, uint GenreId, ushort SortKey, string GenreJa, string GenreEn, string Ja, string En, int Chars, int Lines)>();
        foreach (var q in qJa)
        {
            var id = q.Id.ExtractText();
            if (string.IsNullOrEmpty(id)) continue;
            var gid = q.JournalGenre.RowId;
            var genre = q.JournalGenre.ValueNullable;
            var catRef = genre?.JournalCategory;
            var catJa = catRef?.ValueNullable?.Name.ExtractText() ?? "";
            var catEnName = catRef is { RowId: > 0 } cat ? catEn?.GetRowOrDefault(cat.RowId)?.Name.ExtractText() : null;
            if (!MsqQuestIndex.IsMsqGenre(gid, catJa, catEnName)) continue;

            var us = id.LastIndexOf('_');
            var folder = (us >= 0 && int.TryParse(id[(us + 1)..], out var num) ? num / 100 : (int)(q.RowId / 100 % 1000)).ToString("D3");
            int jpChars = 0, jpLines = 0;
            try
            {
                if (dataManager.GetExcelSheet<RawRow>(ClientLanguage.Japanese, $"quest/{folder}/{id}") is { } sheet)
                    foreach (var row in sheet)
                    {
                        var key = row.ReadStringColumn(0).ExtractText();
                        var val = row.ReadStringColumn(1).ExtractText();
                        if (string.IsNullOrWhiteSpace(val) || key.Contains("_SEQ_", StringComparison.Ordinal) || key.Contains("_TODO_", StringComparison.Ordinal) || key.Contains("_SYSTEM_", StringComparison.Ordinal)) continue;
                        var (c, _, _) = NonTrivialWords.CountJapaneseChars(val);
                        if (c > 0) { jpChars += c; jpLines++; }
                    }
            }
            catch { }

            raw.Add((q.RowId, q.Expansion.RowId, gid, q.SortKey, genre?.Name.ExtractText() ?? "",
                genEn?.GetRowOrDefault(gid)?.Name.ExtractText() ?? "", q.Name.ExtractText(),
                qEn?.GetRowOrDefault(q.RowId)?.Name.ExtractText() ?? "", jpChars, jpLines));
        }

        raw.Sort((a, b) =>
        {
            int c;
            return (c = a.Exp.CompareTo(b.Exp)) != 0 ? c
                : (c = a.GenreId.CompareTo(b.GenreId)) != 0 ? c
                : (c = a.SortKey.CompareTo(b.SortKey)) != 0 ? c : a.RowId.CompareTo(b.RowId);
        });

        var entries = new List<MsqQuestEntry>(raw.Count);
        long cumulative = 0;
        var expCumulative = new Dictionary<uint, long>();
        var expLines = new Dictionary<uint, int>();
        foreach (var item in raw)
        {
            expCumulative.TryGetValue(item.Exp, out var expBefore);
            expLines.TryGetValue(item.Exp, out var linesBefore);
            entries.Add(new MsqQuestEntry(item.RowId, MsqQuestIndex.ExpansionIdFromIndex(item.Exp), MsqQuestIndex.ExpansionShortCodeFromIndex(item.Exp),
                item.Ja, item.En, item.GenreJa, item.Chars, cumulative, expBefore, item.GenreId, item.GenreEn));
            cumulative += item.Chars;
            expCumulative[item.Exp] = expBefore + item.Chars;
            expLines[item.Exp] = linesBefore + item.Lines;
        }

        var liveExpansions = new List<FfxivExpansion>();
        foreach (var expGroup in raw.GroupBy(r => r.Exp).OrderBy(g => g.Key))
        {
            var expIdx = expGroup.Key;
            var shortCode = MsqQuestIndex.ExpansionShortCodeFromIndex(expIdx);
            var enName = exEn?.GetRowOrDefault(expIdx)?.Name.ExtractText();
            var jaName = exJa?.GetRowOrDefault(expIdx)?.Name.ExtractText();
            var msqChars = Math.Max(1L, expCumulative[expIdx]);
            var firstGenre = true;
            var arcs = new List<FfxivStoryArc>();
            foreach (var gg in expGroup.GroupBy(r => r.GenreId).OrderBy(g => g.Key))
            {
                var first = gg.First();
                var label = MsqQuestIndex.PatchLabelForGenre(gg.Key, expIdx, firstGenre);
                var arcEn = !string.IsNullOrWhiteSpace(first.GenreEn) ? first.GenreEn : (!string.IsNullOrWhiteSpace(first.GenreJa) ? first.GenreJa : label);
                arcs.Add(new FfxivStoryArc(gg.Key, label, arcEn, !string.IsNullOrWhiteSpace(first.GenreJa) ? first.GenreJa : arcEn, gg.Sum(r => (long)r.Chars), gg.Count(), !firstGenre));
                firstGenre = false;
            }
            liveExpansions.Add(new FfxivExpansion(MsqQuestIndex.ExpansionIdFromIndex(expIdx), shortCode,
                !string.IsNullOrWhiteSpace(enName) ? enName : $"Expansion {shortCode}",
                !string.IsNullOrWhiteSpace(jaName) ? jaName : shortCode,
                msqChars, msqChars * 3, Math.Max(1, expLines[expIdx]), 0xFF7FD4E6, arcs));
        }

        if (liveExpansions.Count > 0) ExpansionEstimates.ApplyLiveExpansions(liveExpansions);
        return new MsqQuestIndex(entries);
    }
}
