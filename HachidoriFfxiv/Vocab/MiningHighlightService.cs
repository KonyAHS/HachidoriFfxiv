using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.Vocab;

public sealed class MiningHighlightSettings
{
    public Func<bool> Enabled { get; init; } = static () => false;
    public Func<VocabHighlightSource> Source { get; init; } = static () => VocabHighlightSource.Jiten;
    public Func<string> JitenApiUrl { get; init; } = static () => JitenClient.DefaultApiUrl;
    public Func<string> JitenApiKey { get; init; } = static () => string.Empty;
    public Func<VocabHighlightMode> Mode { get; init; } = static () => VocabHighlightMode.IPlusOneAndUnknown;
    public Func<HighlightDrawStyle> Style { get; init; } = static () => HighlightDrawStyle.Underline;
    public Func<uint> IPlusOneColor { get; init; } = static () => 0xFF38D4FFu;
    public Func<uint> UnknownColor { get; init; } = static () => 0xFF7B6BFFu;
    public Func<uint> DueColor { get; init; } = static () => 0xFF4BA8FFu;
    public Func<uint> LearningColor { get; init; } = static () => 0xFFE8C456u;
    public Func<bool> HighlightDueAndLeeches { get; init; } = static () => false;
    public Func<bool> HighlightLearning { get; init; } = static () => false;
    public Func<bool> IgnoreProperNouns { get; init; } = static () => false;
    public Func<bool> IgnoreKatakana { get; init; } = static () => false;
    public Func<int> MaxFrequencyRank { get; init; } = static () => 0;
    public Func<string> AnkiKnownWordsQuery { get; init; } = static () => string.Empty;
    public Func<bool> SyncKnownToJiten { get; init; } = static () => true;
    public Func<bool> SyncIgnoreToJiten { get; init; } = static () => false;
    public Func<IReadOnlyList<string>>? InitialKnownWords { get; init; }
    public Action<IReadOnlyList<string>>? OnKnownWordsChanged { get; init; }
    public Func<IReadOnlyList<string>>? InitialIgnoredWords { get; init; }
    public Action<IReadOnlyList<string>>? OnIgnoredWordsChanged { get; init; }
}

/// <summary>
/// Batched, cached vocabulary &amp; i+1 highlight service supporting Jiten.moe, AnkiConnect, or both.
/// Draw-thread lookups are lock-free/O(1) cache reads; parsing runs asynchronously in debounced batches.
/// </summary>
public sealed class MiningHighlightService : IDisposable
{
    private const int MaxBatchItems = 32;
    private const int MaxBatchChars = 24_000;
    private const int BatchDebounceMs = 80;
    private const int MaxRawCacheEntries = 512;

    private sealed record RawParseEntry(IReadOnlyList<ParsedWord> Words, bool FromJiten, int AnkiVersion);
    private sealed record RenderedEntry(int EvalVersion, HighlightResult Result);

    private readonly MiningHighlightSettings settings;
    private readonly Func<string, Task<IReadOnlyList<WordSpan>>> segmentAsync;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object queueGate = new();
    private readonly object wordsGate = new();
    private readonly Queue<string> pendingQueue = new();
    private readonly HashSet<string> pendingSet = new(StringComparer.Ordinal);
    private readonly List<string> ignoredList = new();
    private readonly List<string> knownList = new();
    private readonly ConcurrentDictionary<string, (int WordId, byte ReadingIndex)> jitenWordIds = new(StringComparer.Ordinal);
    private readonly LruCache<string, RawParseEntry> rawCache;
    private readonly LruCache<string, RenderedEntry> renderedCache;
    private readonly HttpClient jitenHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private volatile HashSet<string> ignoredSet = new(StringComparer.Ordinal);
    private volatile string[] ignoredSnapshot = [];
    private volatile HashSet<string> knownSet = new(StringComparer.Ordinal);
    private volatile string[] knownSnapshot = [];
    private int evalVersion = 1;
    private int ankiVersion = 1;
    private int batchScheduled;
    private volatile bool disposed;

    public MiningHighlightService(MiningHighlightSettings settings, AnkiConnect anki, Func<string, Task<IReadOnlyList<WordSpan>>> segmentAsync)
    {
        this.settings = settings;
        this.segmentAsync = segmentAsync;
        Jiten = new JitenClient(jitenHttp, settings.JitenApiUrl, settings.JitenApiKey);
        Anki = new AnkiKnownWords(anki, settings.AnkiKnownWordsQuery);
        Anki.Changed += OnAnkiKnownChanged;
        rawCache = new(() => MaxRawCacheEntries, StringComparer.Ordinal);
        renderedCache = new(() => MaxRawCacheEntries, StringComparer.Ordinal);
        LoadInitialWordLists(settings.InitialKnownWords?.Invoke(), settings.InitialIgnoredWords?.Invoke());
    }

    public JitenClient Jiten { get; }
    public AnkiKnownWords Anki { get; }
    public int CachedParseCount => rawCache.Count;
    public int IgnoredWordCount => ignoredSnapshot.Length;
    public int KnownWordCount => knownSnapshot.Length;
    public event Action? IgnoredWordsChanged;
    public event Action? UserWordListsChanged;

    public IReadOnlyList<string> GetIgnoredWords() => ignoredSnapshot;
    public IReadOnlyList<string> GetKnownWords() => knownSnapshot;

    public bool IsWordIgnored(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        return norm.Length > 0 && ignoredSet.Contains(norm);
    }

    public bool IsWordMarkedKnown(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        return norm.Length > 0 && knownSet.Contains(norm);
    }

    public bool IgnoreWord(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        if (norm.Length == 0) return false;
        string[] ignSnap;
        string[]? knownSnap = null;
        lock (wordsGate)
        {
            if (ignoredSet.Contains(norm)) return false;
            ignoredList.Add(norm);
            var kIdx = knownList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
            if (kIdx >= 0) { knownList.RemoveAt(kIdx); knownSnap = RebuildKnownSnapshotsLocked(); }
            ignSnap = RebuildIgnoredSnapshotsLocked();
        }
        OnWordListUpdated(knownSnap, ignSnap, norm, reading, isKnownList: false, added: true);
        return true;
    }

    public bool UnignoreWord(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        if (norm.Length == 0) return false;
        string[] ignSnap;
        lock (wordsGate)
        {
            var idx = ignoredList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
            if (idx < 0) return false;
            ignoredList.RemoveAt(idx);
            ignSnap = RebuildIgnoredSnapshotsLocked();
        }
        OnWordListUpdated(null, ignSnap, norm, reading, isKnownList: false, added: false);
        return true;
    }

    public bool ToggleIgnoreWord(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        if (norm.Length == 0) return false;
        bool nowIgnored;
        string[] ignSnap;
        string[]? knownSnap = null;
        lock (wordsGate)
        {
            var idx = ignoredList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
            if (idx >= 0)
            {
                ignoredList.RemoveAt(idx);
                nowIgnored = false;
            }
            else
            {
                ignoredList.Add(norm);
                nowIgnored = true;
                var kIdx = knownList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
                if (kIdx >= 0) { knownList.RemoveAt(kIdx); knownSnap = RebuildKnownSnapshotsLocked(); }
            }
            ignSnap = RebuildIgnoredSnapshotsLocked();
        }
        OnWordListUpdated(knownSnap, ignSnap, norm, reading, isKnownList: false, added: nowIgnored);
        return nowIgnored;
    }

    public bool MarkWordKnown(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        if (norm.Length == 0) return false;
        string[] knownSnap;
        string[]? ignSnap = null;
        lock (wordsGate)
        {
            if (knownSet.Contains(norm)) return false;
            knownList.Add(norm);
            var iIdx = ignoredList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
            if (iIdx >= 0) { ignoredList.RemoveAt(iIdx); ignSnap = RebuildIgnoredSnapshotsLocked(); }
            knownSnap = RebuildKnownSnapshotsLocked();
        }
        OnWordListUpdated(knownSnap, ignSnap, norm, reading, isKnownList: true, added: true);
        return true;
    }

    public bool UnmarkWordKnown(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        if (norm.Length == 0) return false;
        string[] knownSnap;
        lock (wordsGate)
        {
            var idx = knownList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
            if (idx < 0) return false;
            knownList.RemoveAt(idx);
            knownSnap = RebuildKnownSnapshotsLocked();
        }
        OnWordListUpdated(knownSnap, null, norm, reading, isKnownList: true, added: false);
        return true;
    }

    public bool ToggleKnownWord(string? expression, string? reading = null)
    {
        var norm = NormalizeIgnoredWord(expression);
        if (norm.Length == 0) return false;
        bool nowKnown;
        string[] knownSnap;
        string[]? ignSnap = null;
        lock (wordsGate)
        {
            var idx = knownList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
            if (idx >= 0)
            {
                knownList.RemoveAt(idx);
                nowKnown = false;
            }
            else
            {
                knownList.Add(norm);
                nowKnown = true;
                var iIdx = ignoredList.FindIndex(w => string.Equals(w, norm, StringComparison.Ordinal));
                if (iIdx >= 0) { ignoredList.RemoveAt(iIdx); ignSnap = RebuildIgnoredSnapshotsLocked(); }
            }
            knownSnap = RebuildKnownSnapshotsLocked();
        }
        OnWordListUpdated(knownSnap, ignSnap, norm, reading, isKnownList: true, added: nowKnown);
        return nowKnown;
    }

    public void ClearIgnoredWords()
    {
        string[] snapshot;
        lock (wordsGate)
        {
            if (ignoredList.Count == 0) return;
            ignoredList.Clear();
            snapshot = RebuildIgnoredSnapshotsLocked();
        }
        Interlocked.Increment(ref evalVersion);
        renderedCache.Clear();
        try { settings.OnIgnoredWordsChanged?.Invoke(snapshot); } catch { }
        IgnoredWordsChanged?.Invoke();
        UserWordListsChanged?.Invoke();
    }

    public void ClearKnownWords()
    {
        string[] snapshot;
        lock (wordsGate)
        {
            if (knownList.Count == 0) return;
            knownList.Clear();
            snapshot = RebuildKnownSnapshotsLocked();
        }
        Interlocked.Increment(ref evalVersion);
        renderedCache.Clear();
        try { settings.OnKnownWordsChanged?.Invoke(snapshot); } catch { }
        IgnoredWordsChanged?.Invoke();
        UserWordListsChanged?.Invoke();
    }

    public bool Active => settings.Enabled() && settings.Source() switch
    {
        VocabHighlightSource.Jiten => Jiten.HasApiKey && !Jiten.IsKeyRejected(),
        VocabHighlightSource.Anki => true,
        VocabHighlightSource.JitenAndAnki => Jiten.HasApiKey && !Jiten.IsKeyRejected() || Anki.SyncedCount > 0,
        _ => false,
    };

    public void NotifySettingsChanged()
    {
        Jiten.ResetErrorState();
        Interlocked.Increment(ref evalVersion);
        renderedCache.Clear();
    }

    public void ClearCache()
    {
        Jiten.ResetErrorState();
        rawCache.Clear();
        renderedCache.Clear();
        jitenWordIds.Clear();
        lock (queueGate) { pendingQueue.Clear(); pendingSet.Clear(); }
        Interlocked.Increment(ref evalVersion);
    }

    public void RecordMined(string? expression, string? reading = null)
    {
        Anki.RecordMined(expression, reading);
    }

    public void Prewarm(string? text)
    {
        if (disposed || !Active || string.IsNullOrWhiteSpace(text)) return;
        if (!HighlightAnalysis.HasHighlightableJapanese(text, settings.IgnoreKatakana())) return;
        EnsureQueued(text);
    }

    /// <summary>Returns cached highlights immediately without blocking; queues uncached Japanese text for background analysis.</summary>
    public IReadOnlyList<TextHighlightSpan> GetHighlights(string? text)
    {
        if (disposed || !Active || string.IsNullOrWhiteSpace(text) || text.Length > 2048) return [];
        if (!HighlightAnalysis.HasHighlightableJapanese(text, settings.IgnoreKatakana())) return [];

        var source = settings.Source();
        if (source is VocabHighlightSource.Anki or VocabHighlightSource.JitenAndAnki)
            Anki.SyncIfStale(TimeSpan.FromMinutes(15));

        var ev = Volatile.Read(ref evalVersion);
        if (renderedCache.TryGet(text, out var rendered) && rendered.EvalVersion == ev)
            return rendered.Result.Spans;

        if (rawCache.TryGet(text, out var raw))
        {
            var usesJiten = source is VocabHighlightSource.Jiten or VocabHighlightSource.JitenAndAnki;
            if (raw.FromJiten == (usesJiten && Jiten.HasApiKey && !Jiten.IsKeyRejected()))
            {
                var adjusted = ApplyLocalKnownOverrides(text, raw.Words);
                var analyzed = HighlightAnalysis.Analyze(text, adjusted, CurrentOptions());
                renderedCache.Set(text, new RenderedEntry(ev, analyzed));
                return analyzed.Spans;
            }
        }

        EnsureQueued(text);
        return [];
    }

    public bool IsPending(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        lock (queueGate) return pendingSet.Contains(text);
    }

    private void OnAnkiKnownChanged()
    {
        Interlocked.Increment(ref ankiVersion);
        Interlocked.Increment(ref evalVersion);
        renderedCache.Clear();
    }

    private HighlightOptions CurrentOptions() => new(
        settings.Mode(),
        settings.Style(),
        settings.IPlusOneColor(),
        settings.UnknownColor(),
        settings.DueColor(),
        settings.LearningColor(),
        settings.HighlightDueAndLeeches(),
        settings.HighlightLearning(),
        settings.IgnoreProperNouns(),
        settings.MaxFrequencyRank(),
        settings.IgnoreKatakana());

    private IReadOnlyList<ParsedWord> ApplyLocalKnownOverrides(string text, IReadOnlyList<ParsedWord> words)
    {
        var checkAnki = settings.Source() is VocabHighlightSource.Anki or VocabHighlightSource.JitenAndAnki;
        var hasSession = Anki.SessionMinedCount > 0;
        var ignored = ignoredSet;
        var ignoredArr = ignoredSnapshot;
        var known = knownSet;
        if (!checkAnki && !hasSession && ignored.Count == 0 && known.Count == 0) return words;

        List<(int Start, int End)>? ignoredSpans = null;
        var computedSpans = false;
        List<ParsedWord>? updated = null;
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.State == ParsedWordState.Ignored) continue;
            ParsedWordState? nextState = null;

            if (ignored.Count > 0)
            {
                if (IsDirectlyInSet(ignored, w.Surface, w.Spelling))
                {
                    nextState = ParsedWordState.Ignored;
                }
                else
                {
                    if (!computedSpans)
                    {
                        ignoredSpans = FindIgnoredPhraseSpans(text, ignoredArr);
                        computedSpans = true;
                    }
                    if (ignoredSpans is { Count: > 0 } && IsCoveredBySpan(ignoredSpans, w.Start, w.End))
                        nextState = ParsedWordState.Ignored;
                }
            }

            if (nextState is null && known.Count > 0 && IsDirectlyInSet(known, w.Surface, w.Spelling))
                nextState = ParsedWordState.Known;

            if (nextState is null && w.State != ParsedWordState.Known)
            {
                if (hasSession && Anki.IsSessionMined(w.Surface, w.Spelling)) nextState = ParsedWordState.Learning;
                else if (checkAnki && Anki.IsKnownInAnki(w.Surface, w.Spelling)) nextState = ParsedWordState.Known;
            }
            if (nextState is null || nextState == w.State) continue;
            updated ??= new List<ParsedWord>(words);
            updated[i] = w with { State = nextState.Value };
        }
        return updated ?? words;
    }

    private void LoadInitialWordLists(IReadOnlyList<string>? initialKnown, IReadOnlyList<string>? initialIgnored)
    {
        lock (wordsGate)
        {
            var seenKnown = new HashSet<string>(StringComparer.Ordinal);
            if (initialKnown is { Count: > 0 })
            {
                for (var i = 0; i < initialKnown.Count; i++)
                {
                    var norm = NormalizeIgnoredWord(initialKnown[i]);
                    if (norm.Length > 0 && seenKnown.Add(norm)) knownList.Add(norm);
                }
                RebuildKnownSnapshotsLocked();
            }
            if (initialIgnored is { Count: > 0 })
            {
                var seenIgn = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < initialIgnored.Count; i++)
                {
                    var norm = NormalizeIgnoredWord(initialIgnored[i]);
                    if (norm.Length > 0 && !seenKnown.Contains(norm) && seenIgn.Add(norm)) ignoredList.Add(norm);
                }
                RebuildIgnoredSnapshotsLocked();
            }
        }
    }

    private string[] RebuildIgnoredSnapshotsLocked()
    {
        var arr = ignoredList.Count == 0 ? [] : ignoredList.ToArray();
        ignoredSet = new HashSet<string>(arr, StringComparer.Ordinal);
        ignoredSnapshot = arr;
        return arr;
    }

    private string[] RebuildKnownSnapshotsLocked()
    {
        var arr = knownList.Count == 0 ? [] : knownList.ToArray();
        knownSet = new HashSet<string>(arr, StringComparer.Ordinal);
        knownSnapshot = arr;
        return arr;
    }

    private void OnWordListUpdated(string[]? knownSnap, string[]? ignoredSnap, string normExpr, string? reading, bool isKnownList, bool added)
    {
        Interlocked.Increment(ref evalVersion);
        renderedCache.Clear();
        if (knownSnap is not null) try { settings.OnKnownWordsChanged?.Invoke(knownSnap); } catch { }
        if (ignoredSnap is not null) try { settings.OnIgnoredWordsChanged?.Invoke(ignoredSnap); } catch { }
        IgnoredWordsChanged?.Invoke();
        UserWordListsChanged?.Invoke();

        var shouldSync = isKnownList ? settings.SyncKnownToJiten() : settings.SyncIgnoreToJiten();
        if (!disposed && shouldSync
            && settings.Source() is VocabHighlightSource.Jiten or VocabHighlightSource.JitenAndAnki
            && Jiten.HasApiKey && !Jiten.IsKeyRejected() && !Jiten.IsRateLimited
            && TryResolveJitenWordId(normExpr, reading, out var wordId, out var readingIdx))
        {
            var state = isKnownList
                ? (added ? "neverForget-add" : "neverForget-remove")
                : (added ? "blacklist-add" : "blacklist-remove");
            _ = Task.Run(() => Jiten.SetVocabularyStateAsync(wordId, readingIdx, state, lifetime.Token));
        }
    }

    private bool TryResolveJitenWordId(string normExpr, string? reading, out int wordId, out byte readingIndex)
    {
        var normRead = NormalizeIgnoredWord(reading);
        if (normRead.Length > 0 && jitenWordIds.TryGetValue($"{normExpr}\u0001{normRead}", out var exact))
        {
            (wordId, readingIndex) = exact;
            return true;
        }
        if (jitenWordIds.TryGetValue(normExpr, out var bySpelling))
        {
            (wordId, readingIndex) = bySpelling;
            return true;
        }
        (wordId, readingIndex) = (0, 0);
        return false;
    }

    internal static string NormalizeIgnoredWord(string? raw) => string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();

    private static bool IsDirectlyInSet(HashSet<string> set, string surface, string spelling)
    {
        var sp = NormalizeIgnoredWord(spelling);
        if (sp.Length > 0 && set.Contains(sp)) return true;
        var sf = NormalizeIgnoredWord(surface);
        return sf.Length > 0 && set.Contains(sf);
    }

    private static List<(int Start, int End)>? FindIgnoredPhraseSpans(string text, string[] ignoredTerms)
    {
        if (string.IsNullOrEmpty(text) || ignoredTerms.Length == 0) return null;
        string searchText = text;
        int[]? toSource = null;
        if (text.IndexOfAny(['\r', '\n']) >= 0)
            (searchText, toSource) = Japanese.CollapseSingleWraps(text, '\n');

        List<(int Start, int End)>? spans = null;
        for (var i = 0; i < ignoredTerms.Length; i++)
        {
            var term = ignoredTerms[i];
            if (term.Length < 2 || term.Length > searchText.Length) continue;
            var pos = 0;
            while ((pos = searchText.IndexOf(term, pos, StringComparison.Ordinal)) >= 0)
            {
                var start = toSource is not null ? toSource[pos] : pos;
                var end = toSource is not null ? toSource[pos + term.Length - 1] + 1 : pos + term.Length;
                spans ??= new List<(int, int)>(4);
                spans.Add((start, end));
                pos += term.Length;
            }
        }
        return spans;
    }

    private static bool IsCoveredBySpan(List<(int Start, int End)> spans, int start, int end)
    {
        for (var i = 0; i < spans.Count; i++)
        {
            var (s, e) = spans[i];
            if (s <= start && e >= end) return true;
        }
        return false;
    }

    private void EnsureQueued(string text)
    {
        var shouldSchedule = false;
        lock (queueGate)
        {
            if (pendingSet.Count >= 128 || !pendingSet.Add(text)) return;
            pendingQueue.Enqueue(text);
            shouldSchedule = Interlocked.CompareExchange(ref batchScheduled, 1, 0) == 0;
        }
        if (shouldSchedule) _ = Task.Run(() => ProcessQueueLoopAsync(lifetime.Token));
    }

    private async Task ProcessQueueLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!disposed && !ct.IsCancellationRequested)
            {
                await Task.Delay(BatchDebounceMs, ct).ConfigureAwait(false);
                var batch = DrainBatch();
                if (batch.Count == 0) break;

                try
                {
                    var useJiten = settings.Source() is VocabHighlightSource.Jiten or VocabHighlightSource.JitenAndAnki
                        && Jiten.HasApiKey && !Jiten.IsKeyRejected() && !Jiten.IsRateLimited;
                    if (useJiten) await ProcessJitenBatchAsync(batch, ct).ConfigureAwait(false);
                    else await ProcessLocalBatchAsync(batch, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { DiagnosticLog.Write("vocab", $"Highlight batch failed: {ex.Message}", DiagLevel.Debug); }
                finally
                {
                    lock (queueGate)
                        for (var i = 0; i < batch.Count; i++) pendingSet.Remove(batch[i]);
                }

                lock (queueGate)
                {
                    if (pendingQueue.Count == 0) break;
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.Exchange(ref batchScheduled, 0);
            var hasMore = false;
            lock (queueGate) hasMore = !disposed && pendingQueue.Count > 0;
            if (hasMore && Interlocked.CompareExchange(ref batchScheduled, 1, 0) == 0)
                _ = Task.Run(() => ProcessQueueLoopAsync(lifetime.Token));
        }
    }

    private List<string> DrainBatch()
    {
        var batch = new List<string>(Math.Min(MaxBatchItems, 16));
        var totalChars = 0;
        lock (queueGate)
        {
            while (pendingQueue.Count > 0 && batch.Count < MaxBatchItems)
            {
                var next = pendingQueue.Peek();
                if (batch.Count > 0 && totalChars + next.Length > MaxBatchChars) break;
                pendingQueue.Dequeue();
                batch.Add(next);
                totalChars += next.Length;
            }
        }
        return batch;
    }

    private async Task ProcessJitenBatchAsync(List<string> batch, CancellationToken ct)
    {
        var prepared = new (string Original, string Collapsed, int[]? ToSource)[batch.Count];
        var paragraphs = new string[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            var orig = batch[i];
            if (orig.IndexOfAny(['\r', '\n']) >= 0)
            {
                var (collapsed, toSource) = Japanese.CollapseSingleWraps(orig, '\n');
                prepared[i] = (orig, collapsed, toSource);
                paragraphs[i] = collapsed;
            }
            else
            {
                prepared[i] = (orig, orig, null);
                paragraphs[i] = orig;
            }
        }

        var reply = await Jiten.ParseBatchAsync(paragraphs, ct).ConfigureAwait(false);
        if (reply is null) return;

        var av = Volatile.Read(ref ankiVersion);
        var ev = Volatile.Read(ref evalVersion);
        var opts = CurrentOptions();
        for (var i = 0; i < prepared.Length && i < reply.Tokens.Count; i++)
        {
            var (orig, collapsed, toSource) = prepared[i];
            var rawTokens = reply.Tokens[i];
            var words = new List<ParsedWord>(rawTokens.Count);
            for (var t = 0; t < rawTokens.Count; t++)
            {
                var tok = rawTokens[t];
                if (tok.Start < 0 || tok.End > collapsed.Length || tok.End <= tok.Start) continue;
                var srcStart = toSource is not null ? toSource[tok.Start] : tok.Start;
                var srcEnd = toSource is not null ? toSource[tok.End - 1] + 1 : tok.End;
                if (srcStart < 0 || srcEnd > orig.Length || srcEnd <= srcStart) continue;

                var surface = collapsed[tok.Start..tok.End];
                reply.Vocabulary.TryGetValue((tok.WordId, tok.ReadingIndex), out var vocab);
                var state = HighlightAnalysis.ClassifyJitenStates(vocab?.KnownStates);
                var trivial = HighlightAnalysis.IsTrivialJitenToken(surface, vocab?.PartsOfSpeech);
                var proper = HighlightAnalysis.IsProperNounPos(vocab?.PartsOfSpeech);
                var spelling = vocab?.Spelling ?? surface;
                var reading = vocab?.Reading ?? string.Empty;
                var normSp = NormalizeIgnoredWord(spelling);
                if (normSp.Length > 0 && jitenWordIds.Count < 8192)
                {
                    jitenWordIds[normSp] = (tok.WordId, tok.ReadingIndex);
                    var normRd = NormalizeIgnoredWord(reading);
                    if (normRd.Length > 0) jitenWordIds[$"{normSp}\u0001{normRd}"] = (tok.WordId, tok.ReadingIndex);
                }
                var normSf = NormalizeIgnoredWord(surface);
                if (normSf.Length > 0 && jitenWordIds.Count < 8192) jitenWordIds.TryAdd(normSf, (tok.WordId, tok.ReadingIndex));

                var key = $"{tok.WordId}:{tok.ReadingIndex}";
                words.Add(new ParsedWord(
                    srcStart, srcEnd, key, surface,
                    spelling, reading,
                    state, vocab?.FrequencyRank ?? 0, vocab?.IsLeech ?? false, proper, trivial));
            }
            rawCache.Set(orig, new RawParseEntry(words, FromJiten: true, av));
            var analyzed = HighlightAnalysis.Analyze(orig, ApplyLocalKnownOverrides(orig, words), opts);
            renderedCache.Set(orig, new RenderedEntry(ev, analyzed));
        }
    }

    private async Task ProcessLocalBatchAsync(List<string> batch, CancellationToken ct)
    {
        var av = Volatile.Read(ref ankiVersion);
        var ev = Volatile.Read(ref evalVersion);
        var opts = CurrentOptions();
        for (var i = 0; i < batch.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var text = batch[i];
            IReadOnlyList<WordSpan> spans;
            try { spans = await segmentAsync(text).ConfigureAwait(false); }
            catch { spans = []; }

            var words = new List<ParsedWord>(spans.Count);
            for (var s = 0; s < spans.Count; s++)
            {
                var sp = spans[s];
                if (sp.Start < 0 || sp.End > text.Length || sp.Length <= 0) continue;
                var surface = text.Substring(sp.Start, sp.Length);
                var norm = NonTrivialWords.NormalizeToken(surface);
                var trivial = !NonTrivialWords.IsNonTrivial(surface);
                var state = trivial ? ParsedWordState.Ignored
                    : Anki.IsKnownInAnki(norm) || Anki.IsSessionMined(norm) ? ParsedWordState.Known
                    : ParsedWordState.Unknown;
                words.Add(new ParsedWord(sp.Start, sp.End, norm.Length > 0 ? norm : surface, surface, norm, string.Empty, state, 0, false, false, trivial));
            }

            rawCache.Set(text, new RawParseEntry(words, FromJiten: false, av));
            var analyzed = HighlightAnalysis.Analyze(text, ApplyLocalKnownOverrides(text, words), opts);
            renderedCache.Set(text, new RenderedEntry(ev, analyzed));
        }
    }

    public void Dispose()
    {
        disposed = true;
        Anki.Changed -= OnAnkiKnownChanged;
        try { lifetime.Cancel(); } catch { }
        lifetime.Dispose();
        jitenHttp.Dispose();
    }
}
