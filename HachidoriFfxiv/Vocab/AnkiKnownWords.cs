using System.Net;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.Vocab;

/// <summary>Local Anki known-word cache (via AnkiConnect) plus immediate session-mined word tracking.</summary>
public sealed partial class AnkiKnownWords
{
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex HtmlTagRegex();
    [GeneratedRegex(@"\[[^\]]*\]")] private static partial Regex BracketReadingRegex();
    [GeneratedRegex(@"^(word|expression|vocab|term|front|kanji|target)", RegexOptions.IgnoreCase)] private static partial Regex WordFieldRegex();
    [GeneratedRegex(@"\s+")] private static partial Regex SpaceRegex();

    private readonly AnkiConnect anki;
    private readonly Func<string> getQuery;
    private readonly ConcurrentDictionary<string, byte> sessionMined = new(StringComparer.Ordinal);
    private readonly object syncGate = new();
    private volatile HashSet<string> syncedWords = new(StringComparer.Ordinal);
    private Task? activeSync;

    public AnkiKnownWords(AnkiConnect anki, Func<string> getQuery) => (this.anki, this.getQuery) = (anki, getQuery);

    public int SyncedCount => syncedWords.Count;
    public int SessionMinedCount => sessionMined.Count;
    public DateTime? LastSyncedUtc { get; private set; }
    public string? LastError { get; private set; }
    public bool Syncing => activeSync is { IsCompleted: false };

    public event Action? Changed;

    public void RecordMined(string? expression, string? reading = null)
    {
        var added = false;
        if (NormalizeWord(expression) is { Length: > 0 } expr) added |= sessionMined.TryAdd(expr, 1);
        if (NormalizeWord(reading) is { Length: > 0 } read && read.Length >= 2) added |= sessionMined.TryAdd(read, 1);
        if (added) Changed?.Invoke();
    }

    public bool IsSessionMined(string? surface, string? spelling = null)
    {
        if (sessionMined.IsEmpty) return false;
        if (NormalizeWord(spelling) is { Length: > 0 } sp && sessionMined.ContainsKey(sp)) return true;
        return NormalizeWord(surface) is { Length: > 0 } sf && sessionMined.ContainsKey(sf);
    }

    public bool IsKnownInAnki(string? surface, string? spelling = null)
    {
        var set = syncedWords;
        if (set.Count == 0) return false;
        if (NormalizeWord(spelling) is { Length: > 0 } sp && set.Contains(sp)) return true;
        return NormalizeWord(surface) is { Length: > 0 } sf && set.Contains(sf);
    }

    public void SyncIfStale(TimeSpan maxAge)
    {
        if (Syncing) return;
        if (LastSyncedUtc is { } last && DateTime.UtcNow - last < maxAge) return;
        StartSync();
    }

    public Task StartSync(CancellationToken ct = default)
    {
        lock (syncGate)
        {
            if (activeSync is { IsCompleted: false } existing) return existing;
            return activeSync = SyncInternalAsync(ct);
        }
    }

    private async Task SyncInternalAsync(CancellationToken ct)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var query = (getQuery() ?? string.Empty).Trim();
            var idsNode = await anki.InvokeAsync("findNotes", new() { ["query"] = query }, ct).ConfigureAwait(false);
            var ids = (idsNode as JsonArray ?? []).Select(static n => JsonUtil.Long(n)).Where(static id => id > 0).ToArray();
            var next = new HashSet<string>(StringComparer.Ordinal);
            const int BatchSize = 500;
            for (var offset = 0; offset < ids.Length; offset += BatchSize)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(BatchSize, ids.Length - offset);
                var batch = new JsonArray();
                for (var i = 0; i < count; i++) batch.Add(ids[offset + i]);
                var info = await anki.InvokeAsync("notesInfo", new() { ["notes"] = batch }, ct).ConfigureAwait(false);
                if (info is not JsonArray arr) continue;
                foreach (var item in arr.OfType<JsonObject>())
                {
                    if (ExtractWord(item) is { Length: > 0 } word) next.Add(word);
                }
            }

            syncedWords = next;
            LastSyncedUtc = DateTime.UtcNow;
            LastError = null;
            PerfTelemetry.RecordOp("vocab.anki_sync", PerfTelemetry.ElapsedMs(started), ok: true);
            DiagnosticLog.Write("vocab", $"Synced {next.Count} known words from Anki ({ids.Length} notes).", DiagLevel.Info);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LastError = ex.Message;
            PerfTelemetry.RecordOp("vocab.anki_sync", PerfTelemetry.ElapsedMs(started), ok: false);
            DiagnosticLog.Write("vocab", $"Anki known-words sync failed: {ex.Message}", DiagLevel.Warn);
        }
    }

    internal static string ExtractWord(JsonObject note)
    {
        if (note["fields"] is not JsonObject { Count: > 0 } fields) return string.Empty;
        string? fallback = null;
        var fallbackOrder = int.MaxValue;
        string? matched = null;
        var matchedOrder = int.MaxValue;
        foreach (var kv in fields)
        {
            var order = JsonUtil.Int(kv.Value?["order"]);
            var cleaned = NormalizeWord(kv.Value?["value"]?.ToString());
            if (cleaned.Length == 0) continue;
            if (WordFieldRegex().IsMatch(kv.Key) && order < matchedOrder) { matched = cleaned; matchedOrder = order; }
            if (order < fallbackOrder) { fallback = cleaned; fallbackOrder = order; }
        }
        return matched ?? fallback ?? string.Empty;
    }

    internal static string NormalizeWord(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = WebUtility.HtmlDecode(HtmlTagRegex().Replace(raw, string.Empty));
        s = BracketReadingRegex().Replace(s, string.Empty);
        s = SpaceRegex().Replace(s, string.Empty);
        return NonTrivialWords.NormalizeToken(s);
    }
}
