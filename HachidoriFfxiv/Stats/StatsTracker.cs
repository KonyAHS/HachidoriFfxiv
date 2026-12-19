using System.Text.Encodings.Web;
using System.Threading.Channels;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Stats;

public sealed class StatsTrackerOptions
{
    public Func<string>? GameTitle { get; init; }
    public Func<int>? DayStartHour { get; init; }
    public Func<bool>? UseRubiAdaptiveTime { get; init; }
    public Func<bool>? WriteHistoryCsv { get; init; }
    public Func<bool>? WriteTidepoolSqlite { get; init; }
}

/// <summary>Tracks Japanese reading immersion stats with debounced atomic persistence and ecosystem logging.</summary>
public sealed class StatsTracker : IDisposable
{
    private const int MaxMinedCards = 500, MaxRecentDialogue = 200, MaxWordsPerDay = 2500, MaxImportedKeys = 250_000, MaxPendingStoreRows = 50_000;
    private const double LegacyMaxReadingGapSeconds = 90.0, MinLineReadingSeconds = 2.0;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object sync = new(), ioSync = new(); // Lock order: ioSync before sync
    private readonly string? storageDir, filePath, historyCsvPath, tidepoolSqlitePath;
    private readonly Func<string, Task<IReadOnlyList<WordSpan>>>? segmenter;
    private readonly Func<DateTime> clock;
    private readonly StatsTrackerOptions options;
    private readonly Channel<(string Text, DateTime LogicalDay, bool TrackSession, long Epoch)> parseQueue;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task workerTask, saveLoopTask;
    private readonly List<EcosystemLine> pendingCsvLines = [], pendingSqliteLines = [];
    private readonly List<(long NoteId, string Title, long MinedAtMs)> pendingSqliteCards = [];

    private StatsData data;
    private DailyBucket session = new();
    private long clearEpoch, version, lineSequence;
    private double pendingSqliteActiveSeconds;
    private bool dirty, disposed;
    private DateTime lastLineUtc = DateTime.MinValue, lastDedupUtc = DateTime.MinValue, lastLookupUtc = DateTime.MinValue;
    private int lastLineChars;
    private ReadingTimeRule.SkimTracker skim;
    private string lastDedupKey = "", lastLookupKey = "";

    public StatsTracker(string? storageDirectory, Func<string, Task<IReadOnlyList<WordSpan>>>? segmenter = null, Func<DateTime>? utcNow = null, StatsTrackerOptions? options = null)
    {
        (this.segmenter, this.options, clock) = (segmenter, options ?? new(), utcNow ?? (() => DateTime.UtcNow));
        storageDir = string.IsNullOrWhiteSpace(storageDirectory) ? null : storageDirectory;
        (filePath, historyCsvPath, tidepoolSqlitePath) = storageDir is null ? (null, null, null) : (Path.Combine(storageDir, "stats.json"), Path.Combine(storageDir, "history.csv"), Path.Combine(storageDir, "hachidori-ffxiv-log.sqlite"));
        data = Load(filePath);
        EnsureArrayShapes(data);
        parseQueue = Channel.CreateBounded<(string, DateTime, bool, long)>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        (workerTask, saveLoopTask) = (Task.Run(() => ParseWorkerAsync(lifetime.Token)), Task.Run(() => SaveLoopAsync(lifetime.Token)));
    }

    public long Version => Interlocked.Read(ref version);
    public string? StorageDirectory => storageDir;
    public string? HistoryCsvPath => historyCsvPath;
    public string? TidepoolSqlitePath => tidepoolSqlitePath;

    public (int Days, int SessionLines, int SessionChars, int SessionLookups, int WordDetails, int ImportedKeys, int PendingCsvRows, int PendingSqliteRows, int PendingSqliteCards, bool Dirty) DiagnosticStats()
    {
        lock (sync) return (data.Days.Count, session.Lines, session.JapaneseChars, session.Lookups, data.WordDetails.Count, data.ImportedKeys.Count, pendingCsvLines.Count, pendingSqliteLines.Count, pendingSqliteCards.Count, dirty);
    }

    private string CurrentGameTitle() => options.GameTitle?.Invoke()?.Trim() is { Length: > 0 } t ? t : EcosystemStatsCodec.DefaultGameName;
    private int CurrentDayStartHour() => Math.Clamp(options.DayStartHour?.Invoke() ?? 0, 0, 12);
    private bool UseAdaptiveTime() => options.UseRubiAdaptiveTime?.Invoke() ?? true;
    private bool ShouldWriteHistoryCsv() => historyCsvPath is not null && (options.WriteHistoryCsv?.Invoke() ?? true);
    private bool ShouldWriteTidepoolSqlite() => tidepoolSqlitePath is not null && (options.WriteTidepoolSqlite?.Invoke() ?? true);

    public void RecordLine(string source, string speaker, string text, DateTime timeUtc)
    {
        if (source is not ("Talk" or "BattleTalk" or "Chat")) return;
        text = text?.Trim() ?? "";
        if (text.Length == 0) return;
        var (jpChars, kanjiChars, uniqueKanji) = NonTrivialWords.CountJapaneseChars(text);
        if (jpChars == 0) return;

        var nowUtc = timeUtc == default ? clock() : timeUtc.ToUniversalTime();
        var (local, logicalDay, ecoChars) = (nowUtc.ToLocalTime(), ReadingTimeRule.LogicalDate(nowUtc, CurrentDayStartHour()), ReadingTimeRule.CountEcosystemChars(text));
        speaker = (speaker ?? "").Trim();

        lock (sync)
        {
            var dedupKey = $"{source}\u0001{speaker}\u0001{text}";
            if (dedupKey == lastDedupKey && (nowUtc - lastDedupUtc).TotalSeconds < 3.0) return;
            (lastDedupKey, lastDedupUtc) = (dedupKey, nowUtc);

            double activeDelta = MinLineReadingSeconds; bool skippedBySkim = false;
            if (lastLineUtc != DateTime.MinValue && (nowUtc - lastLineUtc).TotalSeconds is > 0 and var gapSec)
            {
                if (UseAdaptiveTime())
                {
                    var (creditUs, nextPace) = ReadingTimeRule.AdaptiveCredit((long)Math.Round(gapSec * 1_000_000.0), Math.Max(lastLineChars, jpChars), data.AdaptivePace);
                    data.AdaptivePace = nextPace;
                    skippedBySkim = skim.Check(creditUs, jpChars);
                    activeDelta = skippedBySkim ? 0.0 : creditUs / 1_000_000.0;
                }
                else if (gapSec <= LegacyMaxReadingGapSeconds) activeDelta = Math.Max(1.0, gapSec);
            }
            (lastLineUtc, lastLineChars) = (nowUtc, jpChars);

            var bucket = GetOrCreateDayLocked(logicalDay);
            if (!skippedBySkim) { ApplyLineToBucket(bucket, source, speaker, jpChars, kanjiChars, uniqueKanji, activeDelta, local.Hour); ApplyLineToBucket(session, source, speaker, jpChars, kanjiChars, uniqueKanji, activeDelta, local.Hour); }

            if (source is "Talk" or "BattleTalk")
            {
                if (speaker.Length > 0)
                {
                    if (!data.NpcProfiles.TryGetValue(speaker, out var prof)) data.NpcProfiles[speaker] = prof = new NpcProfile { FirstSeenUtc = nowUtc };
                    (prof.LastSeenUtc, prof.LatestQuote) = (nowUtc, text);
                    if (jpChars > prof.LongestQuoteChars) (prof.LongestQuote, prof.LongestQuoteChars) = (text, jpChars);
                }
                data.RecentDialogue.Insert(0, new DialogueLogEntry { Source = source, Speaker = speaker, Text = text, JapaneseChars = jpChars, TimeUtc = nowUtc });
                if (data.RecentDialogue.Count > MaxRecentDialogue) data.RecentDialogue.RemoveRange(MaxRecentDialogue, data.RecentDialogue.Count - MaxRecentDialogue);
                if (data.LongestLine is null || jpChars > data.LongestLine.JapaneseChars) data.LongestLine = new LongestMonologueRecord { Speaker = speaker, Text = text, JapaneseChars = jpChars, RecordedAtUtc = nowUtc };
            }

            var unixSec = new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds() / 1000.0;
            var ecoLine = new EcosystemLine(EcosystemStatsCodec.DefaultGameUuid, $"hachidori-{(long)(unixSec * 1000)}-{Interlocked.Increment(ref lineSequence)}", CurrentGameTitle(), text, unixSec, ecoChars, "hook", speaker);
            if (ShouldWriteHistoryCsv()) pendingCsvLines.Add(ecoLine);
            if (ShouldWriteTidepoolSqlite()) { pendingSqliteLines.Add(ecoLine); pendingSqliteActiveSeconds += activeDelta; }

            var streak = StatsAggregator.ComputeCurrentStreak(data.Days, logicalDay);
            if (streak > data.BestStreakDays) data.BestStreakDays = streak;
            MarkDirtyLocked();
        }
        parseQueue.Writer.TryWrite((text, logicalDay, true, Interlocked.Read(ref clearEpoch)));
    }

    public void RecordLookup(LookupResult result)
    {
        var expression = NonTrivialWords.NormalizeToken(result.Term.Expression);
        if (expression.Length == 0) return;
        var nowUtc = clock();
        var (logicalDay, reading, shortMeaning) = (ReadingTimeRule.LogicalDate(nowUtc, CurrentDayStartHour()), result.Term.Reading ?? "", ExtractShortMeaning(result.Term));
        lock (sync)
        {
            var key = $"{expression}\u0001{reading}";
            if (key == lastLookupKey && (nowUtc - lastLookupUtc).TotalSeconds < 2.0) return;
            (lastLookupKey, lastLookupUtc) = (key, nowUtc);
            var bucket = GetOrCreateDayLocked(logicalDay);
            bucket.Lookups++; session.Lookups++;
            if (NonTrivialWords.IsNonTrivial(expression)) { IncrementWord(bucket.LookupWords, expression); IncrementWord(session.LookupWords, expression); }
            UpsertWordMetaLocked(expression, reading, shortMeaning, nowUtc);
            MarkDirtyLocked();
        }
    }

    public void RecordMinedCard(long noteId, LookupResult result, string sentence, string speaker, bool hasScreenshot, bool hasAudio, bool hasAnimation, bool hasTranslation)
    {
        var (nowUtc, term) = (clock(), result.Term);
        var (logicalDay, shortMeaning) = (ReadingTimeRule.LogicalDate(nowUtc, CurrentDayStartHour()), ExtractShortMeaning(term));
        var freq = term.Frequencies.FirstOrDefault()?.Values.FirstOrDefault().Display ?? "";
        var pitch = term.Pitches.FirstOrDefault()?.Pitches.FirstOrDefault() is { } p && (p.Position >= 0 || p.Pattern.Length > 0) ? $"[{Japanese.DownstepLabel(p)}]" : "";
        lock (sync)
        {
            GetOrCreateDayLocked(logicalDay).CardsMined++; session.CardsMined++;
            if (noteId > 0) data.MinedCards.RemoveAll(c => c.NoteId == noteId);
            data.MinedCards.Insert(0, new MinedCardEntry { NoteId = noteId, Expression = term.Expression, Reading = term.Reading, Sentence = sentence ?? "", Speaker = speaker, ShortMeaning = shortMeaning, Frequency = freq, Pitch = pitch, HasScreenshot = hasScreenshot, HasAudio = hasAudio, HasAnimation = hasAnimation, HasTranslation = hasTranslation, MinedAtUtc = nowUtc });
            if (data.MinedCards.Count > MaxMinedCards) data.MinedCards.RemoveRange(MaxMinedCards, data.MinedCards.Count - MaxMinedCards);
            if (ShouldWriteTidepoolSqlite()) pendingSqliteCards.Add((noteId, CurrentGameTitle(), new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds()));
            UpsertWordMetaLocked(term.Expression, term.Reading, shortMeaning, nowUtc);
            MarkDirtyLocked();
        }
    }

    public void RecordParsedWords(IEnumerable<string> words, DateTime? localTime = null, bool includeSession = true)
    {
        var logicalDay = (localTime ?? clock().ToLocalTime()).Date;
        var filtered = words.Select(NonTrivialWords.NormalizeToken).Where(NonTrivialWords.IsNonTrivial).ToList();
        if (filtered.Count == 0) return;
        lock (sync)
        {
            var bucket = GetOrCreateDayLocked(logicalDay);
            foreach (var w in filtered) { IncrementWord(bucket.ParsedWords, w); if (includeSession) IncrementWord(session.ParsedWords, w); }
            TrimMap(bucket.ParsedWords, MaxWordsPerDay, kv => kv.Value);
            MarkDirtyLocked();
        }
    }

    public StatsSnapshot GetSnapshot(StatsRange range, GoalSettings? goalSettings = null)
    {
        var today = ReadingTimeRule.LogicalDate(clock(), goalSettings?.DayStartHour ?? CurrentDayStartHour());
        lock (sync) return StatsAggregator.BuildSnapshot(data, session, range, today, goalSettings, version);
    }

    public void ResetSession() { lock (sync) { session = new DailyBucket(); Interlocked.Increment(ref version); } }

    public void ClearAll()
    {
        lock (ioSync)
        {
            lock (sync)
            {
                Interlocked.Increment(ref clearEpoch);
                while (parseQueue.Reader.TryRead(out _)) { }
                (data, session, pendingSqliteActiveSeconds, lastLineUtc, lastLineChars, lastDedupKey, lastLookupKey) = (new(), new(), 0, DateTime.MinValue, 0, "", "");
                pendingCsvLines.Clear(); pendingSqliteLines.Clear(); pendingSqliteCards.Clear(); skim.Reset();
                MarkDirtyLocked();
            }
            var failures = new List<string>();
            if (historyCsvPath is not null && File.Exists(historyCsvPath)) try { File.Delete(historyCsvPath); } catch (Exception ex) { failures.Add($"history.csv: {ex.Message}"); }
            if (tidepoolSqlitePath is not null) try { EcosystemStatsCodec.ClearTidepoolSqlite(tidepoolSqlitePath); } catch (Exception ex) { failures.Add($"SQLite log: {ex.Message}"); }
            FlushLocked();
            if (failures.Count > 0) throw new IOException("Stats were cleared, but these files could not be emptied: " + string.Join("; ", failures));
        }
    }

    public string ExportToFile(string directory) { var path = ExportPath(directory, "hachidori-stats", "json"); string json; lock (sync) json = JsonSerializer.Serialize(data, PrettyJsonOptions); File.WriteAllText(path, json, new UTF8Encoding(false)); return path; }

    public string ExportExStaticLinesCsv(string directory)
    {
        var path = ExportPath(directory, "hachidori-ffxiv-exstatic-lines", "csv");
        lock (ioSync) { FlushLocked(); if (ShouldWriteHistoryCsv() && historyCsvPath is not null && File.Exists(historyCsvPath) && new FileInfo(historyCsvPath).Length > 0) { File.Copy(historyCsvPath, path, overwrite: true); return path; } }
        EcosystemStatsCodec.WriteExStaticLinesCsv(path, SnapshotRecentLines("recent", out _));
        return path;
    }

    public string ExportExStaticStatsCsv(string directory) => ExportDailyCsv(directory, "hachidori-ffxiv-exstatic-stats", (p, days, title) => EcosystemStatsCodec.WriteExStaticStatsCsv(p, days, title));
    public IReadOnlyList<KechimochiDayTotal> DailyTotals()
    {
        lock (sync) return data.Days.Select(kv => new KechimochiDayTotal(kv.Key, kv.Value.JapaneseChars, kv.Value.Lines, kv.Value.ActiveSeconds, kv.Value.CardsMined)).ToList();
    }

    public string ExportKechimochiCsv(string directory, string activityType = "Playing") => ExportDailyCsv(directory, "hachidori-ffxiv-kechimochi", (p, days, title) => EcosystemStatsCodec.WriteKechimochiCsv(p, days, title, activityType));

    private string ExportDailyCsv(string directory, string prefix, Action<string, IReadOnlyDictionary<string, DailyBucket>, string> writer)
    {
        var path = ExportPath(directory, prefix, "csv");
        Dictionary<string, DailyBucket> copy; string title;
        lock (sync) (copy, title) = (new(data.Days, StringComparer.Ordinal), CurrentGameTitle());
        writer(path, copy, title);
        return path;
    }

    public string ExportTidepoolSqlite(string directory)
    {
        if (!NativeSqlite.IsAvailable) throw new PlatformNotSupportedException("Native SQLite (e_sqlite3) is unavailable on this platform.");
        var path = ExportPath(directory, "hachidori-ffxiv-tidepool", "sqlite");
        lock (ioSync) { FlushLocked(); if (ShouldWriteTidepoolSqlite() && tidepoolSqlitePath is not null && File.Exists(tidepoolSqlitePath)) { EcosystemStatsCodec.BackupSqlite(tidepoolSqlitePath, path); return path; } }
        var lines = SnapshotRecentLines("export", out var totalActive);
        EcosystemStatsCodec.AppendTidepoolSqlite(path, lines, totalActive);
        return path;
    }

    private List<EcosystemLine> SnapshotRecentLines(string idTag, out double totalActive)
    {
        lock (sync)
        {
            var title = CurrentGameTitle();
            totalActive = data.Days.Values.Sum(d => d.ActiveSeconds);
            return data.RecentDialogue.OrderBy(d => d.TimeUtc).Select((d, idx) =>
            {
                var unixSec = new DateTimeOffset(d.TimeUtc).ToUnixTimeMilliseconds() / 1000.0;
                return new EcosystemLine(EcosystemStatsCodec.DefaultGameUuid, $"hachidori-{idTag}-{(long)(unixSec * 1000)}-{idx}", title, d.Text, unixSec, ReadingTimeRule.CountEcosystemChars(d.Text), "hook", d.Speaker);
            }).ToList();
        }
    }

    public async Task<(bool Ok, string Message)> PushToGsmAsync(string gsmBaseUrl, CancellationToken ct = default)
    {
        var csvPath = ExportExStaticLinesCsv(Path.Combine(storageDir ?? Path.GetTempPath(), "exports"));
        try { return await EcosystemStatsCodec.PushToGsmAsync(gsmBaseUrl, csvPath, ct).ConfigureAwait(false); }
        finally { SafeIo.TryDeleteFile(csvPath); }
    }

    public EcosystemImportResult ImportFromFile(string filePath, string? titleFilter = null)
    {
        var (format, lines, daily) = EcosystemStatsCodec.ReadImportFile(filePath, titleFilter);
        var dayStartHour = CurrentDayStartHour();
        int importedLines = 0, importedDays = 0, skippedDupes = 0; long totalJpChars = 0;

        if (lines.Count > 0)
        {
            lines.Sort((a, b) => a.UnixSeconds.CompareTo(b.UnixSeconds));
            var (creditsSec, skippedSkim) = ReadingTimeRule.CreditSequence(lines.Select(l => (l.UnixSeconds, l.Characters > 0 ? l.Characters : ReadingTimeRule.CountEcosystemChars(l.Text), l.GameUuid)).ToList());
            lock (sync)
            {
                var touchedDays = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < lines.Count; i++)
                {
                    if (skippedSkim[i]) continue;
                    var l = lines[i];
                    if (!data.ImportedKeys.Add($"L:{l.GameUuid}:{l.LineId}")) { skippedDupes++; continue; }
                    var (jpChars, kanjiChars, uniqueKanji) = NonTrivialWords.CountJapaneseChars(l.Text);
                    if (jpChars == 0) jpChars = l.Characters;
                    if (jpChars == 0) continue;
                    var utc = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(l.UnixSeconds * 1000.0)).UtcDateTime;
                    var logicalDay = ReadingTimeRule.LogicalDate(utc, dayStartHour);
                    ApplyLineToBucket(GetOrCreateDayLocked(logicalDay), "Talk", l.Speaker, jpChars, kanjiChars, uniqueKanji, creditsSec[i], utc.ToLocalTime().Hour);
                    touchedDays.Add(StatsAggregator.DayKey(logicalDay));
                    importedLines++; totalJpChars += jpChars;
                }
                importedDays = touchedDays.Count; FinalizeImportLocked();
            }
        }
        else if (daily.Count > 0)
        {
            lock (sync)
            {
                var touchedDays = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in daily)
                {
                    if (!data.ImportedKeys.Add($"D:{e.SourceKind}:{e.DateKey}:{e.Title}:{e.Characters}:{(int)Math.Round(e.ActiveSeconds)}")) { skippedDupes++; continue; }
                    if (!StatsAggregator.TryParseDayKey(e.DateKey, out var date)) continue;
                    var b = GetOrCreateDayLocked(date);
                    b.JapaneseChars += Math.Max(0, e.Characters); b.Lines += Math.Max(0, e.Lines); b.TalkLines += Math.Max(0, e.Lines);
                    b.ActiveSeconds += Math.Max(0.0, e.ActiveSeconds); b.CardsMined += Math.Max(0, e.CardsMined);
                    touchedDays.Add(e.DateKey); totalJpChars += Math.Max(0, e.Characters);
                }
                importedDays = touchedDays.Count; FinalizeImportLocked();
            }
        }
        Flush();
        return new(format, importedLines, importedDays, skippedDupes, totalJpChars);
    }

    private void FinalizeImportLocked()
    {
        if (data.ImportedKeys.Count > MaxImportedKeys) data.ImportedKeys = data.ImportedKeys.Skip(data.ImportedKeys.Count - (MaxImportedKeys - 20_000)).ToHashSet(StringComparer.Ordinal);
        var (_, best) = StatsAggregator.ComputeStreaks(data.Days, DateTime.Today, b => b.JapaneseChars > 0);
        if (best > data.BestStreakDays) data.BestStreakDays = best;
        MarkDirtyLocked();
    }

    public void Flush() { lock (ioSync) FlushLocked(); }

    private void FlushLocked()
    {
        string? json = null; List<EcosystemLine>? csvBatch = null, sqliteBatch = null; List<(long NoteId, string Title, long MinedAtMs)>? sqliteCards = null; double sqliteActiveSec = 0;
        lock (sync)
        {
            if (filePath is not null && dirty) { json = JsonSerializer.Serialize(data, JsonOptions); dirty = false; }
            if (historyCsvPath is not null && pendingCsvLines.Count > 0) { csvBatch = [.. pendingCsvLines]; pendingCsvLines.Clear(); }
            if (tidepoolSqlitePath is not null && (pendingSqliteLines.Count > 0 || pendingSqliteCards.Count > 0))
                { sqliteBatch = [.. pendingSqliteLines]; pendingSqliteLines.Clear(); sqliteCards = [.. pendingSqliteCards]; pendingSqliteCards.Clear(); sqliteActiveSec = pendingSqliteActiveSeconds; pendingSqliteActiveSeconds = 0; }
        }

        if (json is not null && filePath is not null)
            try { SafeIo.WriteAtomically(filePath, json); }
            catch (Exception ex) { DiagnosticLog.Write("stats", $"Could not save stats: {ex.Message}"); lock (sync) dirty = true; }

        if (csvBatch is { Count: > 0 } && historyCsvPath is not null)
            try { EcosystemStatsCodec.AppendExStaticLines(historyCsvPath, csvBatch); }
            catch (Exception ex) { DiagnosticLog.Write("stats", $"Could not append history.csv (will retry {csvBatch.Count} lines): {ex.Message}"); lock (sync) RequeueLocked(pendingCsvLines, csvBatch, "history.csv"); }

        if (tidepoolSqlitePath is not null && (sqliteBatch is { Count: > 0 } || sqliteCards is { Count: > 0 }))
            try { EcosystemStatsCodec.AppendTidepoolSqlite(tidepoolSqlitePath, sqliteBatch ?? [], sqliteActiveSec, sqliteCards); }
            catch (Exception ex)
            {
                DiagnosticLog.Write("stats", $"Could not update Tidepool SQLite log (will retry): {ex.Message}");
                lock (sync) { if (sqliteBatch is { Count: > 0 }) RequeueLocked(pendingSqliteLines, sqliteBatch, "SQLite log"); if (sqliteCards is { Count: > 0 }) RequeueLocked(pendingSqliteCards, sqliteCards, "SQLite card log"); pendingSqliteActiveSeconds += sqliteActiveSec; }
            }
    }

    private static void RequeueLocked<T>(List<T> pending, List<T> failed, string store)
    {
        pending.InsertRange(0, failed);
        if (pending.Count - MaxPendingStoreRows is > 0 and var excess) { pending.RemoveRange(0, excess); DiagnosticLog.Write("stats", $"Dropped the {excess} oldest unsaved {store} rows after repeated write failures."); }
    }

    private async Task ParseWorkerAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (text, logicalDay, includeSession, epoch) in parseQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (epoch != Interlocked.Read(ref clearEpoch)) continue;
                IReadOnlyList<string> words;
                try
                {
                    var spans = segmenter is not null ? await segmenter(text).ConfigureAwait(false) : [];
                    words = spans.Count > 0 ? spans.Where(s => s.Start >= 0 && s.Length > 0 && s.Start + s.Length <= text.Length).Select(s => text.Substring(s.Start, s.Length)).ToList() : NonTrivialWords.ExtractFallbackWords(text);
                }
                catch { words = NonTrivialWords.ExtractFallbackWords(text); }
                if (epoch != Interlocked.Read(ref clearEpoch)) continue;
                lock (sync) if (epoch != Interlocked.Read(ref clearEpoch)) continue;
                RecordParsedWords(words, logicalDay, includeSession);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SaveLoopAsync(CancellationToken ct)
    {
        try { while (!ct.IsCancellationRequested) { await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); Flush(); } }
        catch (OperationCanceledException) { }
    }

    private static string ExportPath(string directory, string prefix, string ext) { Directory.CreateDirectory(directory); return Path.Combine(directory, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}"); }
    private void MarkDirtyLocked() { dirty = true; Interlocked.Increment(ref version); }

    private DailyBucket GetOrCreateDayLocked(DateTime logicalDate)
    {
        var key = StatsAggregator.DayKey(logicalDate.Date);
        if (!data.Days.TryGetValue(key, out var b)) data.Days[key] = b = new DailyBucket();
        else if (b.HourlyChars is not { Length: 24 }) b.HourlyChars = new int[24];
        return b;
    }

    private static void ApplyLineToBucket(DailyBucket b, string source, string speaker, int jpChars, int kanjiChars, HashSet<int> uniqueKanji, double activeDelta, int hour)
    {
        b.Lines++;
        if (source == "Talk") b.TalkLines++; else if (source == "BattleTalk") b.BattleTalkLines++; else if (source == "Chat") b.ChatLines++;
        b.JapaneseChars += jpChars; b.KanjiChars += kanjiChars; b.ActiveSeconds += activeDelta;
        if (b.HourlyChars is { Length: 24 } && hour is >= 0 and < 24) b.HourlyChars[hour] += jpChars;
        if (uniqueKanji.Count > 0) b.UniqueKanji = MergeUniqueKanji(b.UniqueKanji, uniqueKanji);
        if (speaker.Length > 0 && source is "Talk" or "BattleTalk") { if (!b.Npcs.TryGetValue(speaker, out var npc)) b.Npcs[speaker] = npc = new NpcDailyStats(); npc.Lines++; npc.JapaneseChars += jpChars; }
    }

    private static string MergeUniqueKanji(string existing, HashSet<int> incoming)
    {
        var set = new HashSet<int>();
        if (!string.IsNullOrEmpty(existing)) foreach (var r in existing.EnumerateRunes()) set.Add(r.Value);
        var before = set.Count;
        foreach (var cp in incoming) set.Add(cp);
        if (set.Count == before) return existing;
        var sb = new StringBuilder(set.Count * 2);
        foreach (var cp in set) sb.Append(char.ConvertFromUtf32(cp));
        return sb.ToString();
    }

    private static void IncrementWord(Dictionary<string, int> map, string word) => map[word] = map.GetValueOrDefault(word) + 1;
    private static void TrimMap<TValue, TKey>(Dictionary<string, TValue> map, int limit, Func<KeyValuePair<string, TValue>, TKey> orderBy, int? keepTarget = null) { if (map.Count > limit) foreach (var k in map.OrderBy(orderBy).Take(map.Count - (keepTarget ?? limit)).Select(kv => kv.Key).ToList()) map.Remove(k); }

    private void UpsertWordMetaLocked(string word, string reading, string shortMeaning, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(word)) return;
        if (!data.WordDetails.TryGetValue(word, out var meta)) data.WordDetails[word] = meta = new WordMeta();
        if (!string.IsNullOrWhiteSpace(reading)) meta.Reading = reading;
        if (!string.IsNullOrWhiteSpace(shortMeaning)) meta.ShortMeaning = shortMeaning;
        meta.LastSeenUtc = nowUtc;
        TrimMap(data.WordDetails, 4000, kv => kv.Value.LastSeenUtc, 3500);
    }

    private static string ExtractShortMeaning(TermInfo term)
    {
        foreach (var g in term.Glossaries)
            foreach (var b in GlossaryBuilder.Build(g.Content, 0, false, g.Dictionary))
                if (b.Image is null && b.ScanText.Trim().Replace('\n', ' ').Replace('\r', ' ') is { Length: > 0 } t) return t.Length > 72 ? t[..71] + "…" : t;
        return "";
    }

    private static StatsData Load(string? path)
    {
        if (path is null || !File.Exists(path)) return new StatsData();
        try { return JsonSerializer.Deserialize<StatsData>(File.ReadAllText(path), JsonOptions) ?? new StatsData(); }
        catch (Exception ex) { DiagnosticLog.Write("stats", $"Could not read stats file, starting fresh: {ex.Message}"); return new StatsData(); }
    }

    private static void EnsureArrayShapes(StatsData d)
    {
        d.Days ??= new(StringComparer.Ordinal); d.NpcProfiles ??= new(StringComparer.Ordinal); d.WordDetails ??= new(StringComparer.Ordinal);
        d.MinedCards ??= []; d.RecentDialogue ??= []; d.ImportedKeys ??= new(StringComparer.Ordinal);
        foreach (var b in d.Days.Values) { if (b.HourlyChars is not { Length: 24 }) b.HourlyChars = new int[24]; b.Npcs ??= new(StringComparer.Ordinal); b.ParsedWords ??= new(StringComparer.Ordinal); b.LookupWords ??= new(StringComparer.Ordinal); b.UniqueKanji ??= ""; }
    }

    public void Dispose()
    {
        if (disposed) return; disposed = true;
        parseQueue.Writer.TryComplete(); lifetime.Cancel();
        try { workerTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        try { saveLoopTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        Flush(); lifetime.Dispose();
    }
}
