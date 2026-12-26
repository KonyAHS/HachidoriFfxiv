using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Offline;

/// <summary>Optional offline mode: local dictionaries and settings answered by the native engine when live Hachidori is unreachable.</summary>
public sealed class OfflineMode : IDisposable
{
    private static readonly TimeSpan SnapshotSaveDelay = TimeSpan.FromSeconds(2), SyncDelay = TimeSpan.FromSeconds(3);

    private readonly Configuration config;
    private readonly HachidoriLink link;
    private readonly string libraryDirectory;
    private readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly record struct SnapshotCacheKey(
        JsonObject? StoreSnapshot, OfflineManifest Manifest, bool CaptureScreenshot, string AnkiUrl, string AnkiKey,
        bool PreferStandalone, string Deck, string Model, string DupBehavior, string DupScope, string Tags, int FieldsHash, int FieldsCount);

    private readonly object engineGate = new(), gate = new(), snapshotCacheGate = new(), mirrorGate = new();
    private (JsonObject Live, JsonObject Saved, OfflineManifest Manifest, string HostVersion, bool Matches)? mirror;
    private readonly CancellationTokenSource lifetime = new();
    private NativeEngine? native;
    private volatile LocalEngine? engine;
    private volatile string? engineError;
    private bool loaded;
    private string? loadedState, syncedRevisions;
    private SnapshotCacheKey cachedSnapshotKey;
    private JsonObject? cachedEffectiveSnapshot;
    private CancellationTokenSource? pendingSave, pendingSync, activeImportCts;
    private Task? syncTask, importTask;
    private int importRunning;

    public OfflineMode(Configuration config, HachidoriLink link, string root, string libraryDirectory)
    {
        (this.config, this.link, this.libraryDirectory) = (config, link, libraryDirectory);
        Store = new OfflineStore(root);
        Sync = new OfflineSync(Store, http, () => new UriBuilder("http", config.RelayHost, config.ApiPort, "/").Uri, Engine()?.Version.DictionaryFormat ?? 0);
        try { Store.CleanUnreferenced(); } catch (Exception ex) { DiagnosticLog.Write("offline", $"Cleanup failed: {ex.Message}"); }
        link.ConnectionChanged += OnConnectionChanged;
        link.SnapshotChanged += OnSnapshotChanged;
        if (config.OfflineMode && Store.HasDictionaries) _ = Task.Run(WarmupBackground);
    }

    private void WarmupBackground()
    {
        try
        {
            if (lifetime.IsCancellationRequested || !config.OfflineMode || !Store.HasDictionaries) return;
            var local = Loaded();
            if (!lifetime.IsCancellationRequested) local.Warmup();
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            DiagnosticLog.Write("offline", $"Background dictionary warmup skipped: {ex.Message}", DiagLevel.Debug);
        }
    }

    public OfflineStore Store { get; }
    public OfflineSync Sync { get; }
    public event Action? Changed;
    public bool Enabled => config.OfflineMode;
    public bool Ready => Enabled && Store.HasDictionaries && Engine() is not null;
    public string? EngineError => engineError;

    /// <summary>Whether lookups can come from the synced copy while Hachidori is linked: same dictionaries, all loaded, and an engine as new as the host's.</summary>
    public bool Mirrors(JsonObject liveSnapshot, string hostVersion)
    {
        if (!Ready || LoadFailures.Count > 0) return false;
        var (saved, manifest) = (EffectiveSnapshot, Store.Manifest);
        lock (mirrorGate)
        {
            if (mirror is { } known && ReferenceEquals(known.Live, liveSnapshot) && ReferenceEquals(known.Saved, saved) && ReferenceEquals(known.Manifest, manifest) && known.HostVersion == hostVersion) return known.Matches;
            var matches = !OfflinePlan.IsNewer(hostVersion, EngineVersion?.Hachidori ?? "0") && OfflinePlan.Matches(Store, saved, liveSnapshot);
            if (mirror?.Matches != matches) DiagnosticLog.Milestone("offline", matches ? "The local dictionary copy matches Hachidori; lookups are read from it." : "The local dictionary copy differs from Hachidori; lookups go through the link.");
            mirror = (liveSnapshot, saved, manifest, hostVersion, matches);
            return matches;
        }
    }

    public string? LastSyncError { get; private set; }
    public SyncResult? LastSync { get; private set; }
    public bool Importing { get; private set; }
    public string? ImportProgress { get; private set; }
    public string? LastImportSummary { get; private set; }
    public string? LastImportError { get; private set; }
    public NativeVersion? EngineVersion => Engine()?.Version;
    public IReadOnlyList<(LocalDictionary Dictionary, string Error)> LoadFailures => engine?.Failures ?? [];
    public JsonObject EffectiveSnapshot
    {
        get
        {
            var sa = config.StandaloneAnki;
            var key = new SnapshotCacheKey(Store.Snapshot, Store.Manifest, config.CaptureScreenshot, config.AnkiConnectUrl, config.AnkiConnectApiKey,
                sa.PreferStandalone, sa.Deck, sa.Model, sa.DuplicateBehavior, sa.DuplicateScope, sa.Tags, ComputeFieldsHash(sa.Fields), sa.Fields.Count);
            lock (snapshotCacheGate)
            {
                if (cachedEffectiveSnapshot is not null && cachedSnapshotKey == key) return cachedEffectiveSnapshot;
                cachedSnapshotKey = key;
                return cachedEffectiveSnapshot = StandaloneDictionaries.BuildEffectiveSnapshot(Store, sa, config.CaptureScreenshot, config.AnkiConnectUrl, config.AnkiConnectApiKey);
            }
        }
    }

    private static int ComputeFieldsHash(Dictionary<string, string> fields)
    {
        var hash = 0;
        foreach (var kv in fields)
            hash ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(kv.Key), kv.Value is null ? 0 : StringComparer.Ordinal.GetHashCode(kv.Value));
        return hash;
    }

    private LocalEngine? Engine()
    {
        if (engine is { } ready) return ready;
        if (engineError is not null || lifetime.IsCancellationRequested) return null;
        lock (engineGate)
        {
            if (engine is not null || engineError is not null || lifetime.IsCancellationRequested) return engine;
            try { native = NativeEngine.LoadFrom(libraryDirectory); engine = new LocalEngine(native, () => KanjiFurigana.Shared); DiagnosticLog.Milestone("offline", $"Loaded {native.Version.Short}."); }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException or OfflineEngineException or IOException)
            { engineError = $"The offline engine could not load: {ex.Message}"; DiagnosticLog.Milestone("offline", engineError, DiagLevel.Warn); }
            return engine;
        }
    }

    public LocalEngine Loaded()
    {
        var local = Engine() ?? throw new OfflineEngineException(EngineError ?? "The offline engine is unavailable.");
        lock (gate)
        {
            var plan = OfflinePlan.For(Store, EffectiveSnapshot);
            var state = string.Join("\n", plan.Select(d => $"{d.Path}|{d.Enabled}"));
            if (loaded && state == loadedState) return local;
            var started = DateTime.UtcNow;
            local.Load(plan);
            (loaded, loadedState) = (true, state);
            DiagnosticLog.Milestone("offline", $"Loaded {local.Loaded.Count} dictionaries ({local.DictionaryCount} kinds) in {(DateTime.UtcNow - started).TotalMilliseconds:0} ms; {local.Failures.Count} failed.");
            foreach (var (d, err) in local.Failures) DiagnosticLog.Warn("offline", $"Offline dictionary {d.Title} did not load: {err}");
        }
        Changed?.Invoke();
        return local;
    }

    public void Invalidate() { lock (gate) { if (loaded) engine?.Unload(); (loaded, loadedState) = (false, null); } Changed?.Invoke(); }

    public Task SetUpAsync()
    {
        config.OfflineMode = true; config.Save();
        if (link.Snapshot.Count > 0) Store.SaveSnapshot(link.Snapshot);
        return SyncNowAsync();
    }

    public Task SyncNowAsync() { lock (gate) return syncTask is { IsCompleted: false } ? syncTask : syncTask = Task.Run(RunSyncAsync); }

    private async Task RunSyncAsync()
    {
        if (!link.Connected) { LastSyncError = "Hachidori is not linked. Open Chrome with Hachidori sharing, then sync."; return; }
        if (Engine() is null) { LastSyncError = EngineError; return; }
        try
        {
            LastSyncError = null;
            syncedRevisions = Revisions(link.Snapshot);
            var result = await Sync.SyncAsync(link.Snapshot.Count > 0 ? link.Snapshot : null, link.HostVersion, EngineVersion?.Hachidori ?? "", lifetime.Token).ConfigureAwait(false);
            LastSync = result;
            DiagnosticLog.Write("offline", $"Sync: {result}");
            if (result.Changed) { Invalidate(); foreach (var f in result.Retired) OfflineStore.TryDelete(f); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { LastSyncError = ex.Message; DiagnosticLog.Fault("offline", ex, "Offline dictionary sync failed"); }
    }

    public async Task RemoveAsync()
    {
        config.OfflineMode = false; config.Save();
        CancelPending();
        foreach (var t in new[] { syncTask, importTask }) if (t is not null) try { await t.ConfigureAwait(false); } catch { }
        Invalidate(); Store.Clear();
        LastSync = null; LastSyncError = LastImportError = LastImportSummary = null;
    }

    public Task ImportZipsAsync(IReadOnlyList<string> zipPaths) =>
        zipPaths.Count == 0 ? Task.CompletedTask : RunImportAsync("Standalone ZIP dictionary import failed", ct =>
        {
            var imported = new List<string>();
            for (var i = 0; i < zipPaths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                imported.Add(StandaloneDictionaries.ImportZip(native!, Store, zipPaths[i], msg => ImportProgress = zipPaths.Count > 1 ? $"[{i + 1}/{zipPaths.Count}] {msg}" : msg, beforeDeleteRetired: Invalidate).Title);
            }
            ct.ThrowIfCancellationRequested();
            if (config.YomitanDictionaries.Count > 0) StandaloneDictionaries.ApplyPriorityOrder(Store, config.YomitanDictionaries);
            return Task.FromResult(imported.Count == 1 ? $"Imported “{imported[0]}”." : $"Imported {imported.Count} dictionaries: {string.Join(", ", imported)}.");
        });

    public Task ImportFromUrlAsync(string url, string label) =>
        RunImportAsync($"Standalone URL import failed ({label})", async ct =>
        {
            var entry = await StandaloneDictionaries.ImportFromUrlAsync(native!, Store, http, url, label, msg => ImportProgress = msg, ct, beforeDeleteRetired: Invalidate).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return $"Installed “{entry.Title}” ({entry.Revision}).";
        });

    private Task RunImportAsync(string errorContext, Func<CancellationToken, Task<string>> work)
    {
        if (Interlocked.CompareExchange(ref importRunning, 1, 0) != 0) return Task.CompletedTask;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        Interlocked.Exchange(ref activeImportCts, cts);
        Importing = true;
        return importTask = Task.Run(async () =>
        {
            try
            {
                if (Engine() is null || native is null) { LastImportError = EngineError ?? "The offline dictionary engine could not load."; return; }
                LastImportError = LastImportSummary = null;
                var summary = await work(cts.Token).ConfigureAwait(false);
                config.OfflineMode = true; config.Save();
                Invalidate();
                LastImportSummary = summary;
                DiagnosticLog.Milestone("offline", $"Standalone import completed: {summary}");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LastImportError = ex.Message; DiagnosticLog.Fault("offline", ex, errorContext); }
            finally { ImportProgress = null; Importing = false; Interlocked.Exchange(ref importRunning, 0); Interlocked.CompareExchange(ref activeImportCts, null, cts); cts.Dispose(); }
        });
    }

    public bool RemoveLocalDictionary(string id)
    {
        if (!StandaloneDictionaries.RemoveLocal(Store, id, out var retired)) return false;
        Invalidate();
        if (retired is not null) OfflineStore.TryDelete(retired);
        return true;
    }

    public bool SetLocalDictionaryEnabled(string id, bool enabled) => MutateLocal(() => StandaloneDictionaries.SetLocalEnabled(Store, id, enabled));
    public bool MoveLocalDictionary(string id, int delta) => MutateLocal(() => StandaloneDictionaries.MoveLocal(Store, id, delta));

    public int ApplyYomitanDictionaryOrder()
    {
        var (matched, changed) = StandaloneDictionaries.ApplyPriorityOrder(Store, config.YomitanDictionaries);
        if (changed) Invalidate();
        return matched;
    }

    private bool MutateLocal(Func<bool> action) { if (!action()) return false; Invalidate(); return true; }
    private void OnConnectionChanged() { if (link.Connected && Enabled) Schedule(ref pendingSync, SyncDelay, () => _ = SyncNowAsync()); }

    private void OnSnapshotChanged()
    {
        if (!Enabled || !link.Connected) return;
        Schedule(ref pendingSave, SnapshotSaveDelay, () => { try { Store.SaveSnapshot(link.Snapshot); } catch (Exception ex) { DiagnosticLog.Write("offline", $"Saving the settings snapshot failed: {ex.Message}"); } });
        if (syncedRevisions is not null && Revisions(link.Snapshot) != syncedRevisions) Schedule(ref pendingSync, SyncDelay, () => _ = SyncNowAsync());
    }

    private static string Revisions(JsonObject snapshot) => string.Join('\n', OfflineSync.SnapshotRows(snapshot).Values.Select(r => $"{JsonUtil.Str(r["id"])}={JsonUtil.Str(r["revision"])}").Order(StringComparer.Ordinal));

    private void Schedule(ref CancellationTokenSource? pending, TimeSpan delay, Action action)
    {
        if (lifetime.IsCancellationRequested) return;
        CancellationTokenSource next;
        try { next = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); } catch (ObjectDisposedException) { return; }
        try { Interlocked.Exchange(ref pending, next)?.Cancel(); } catch (ObjectDisposedException) { }
        _ = Task.Delay(delay, next.Token).ContinueWith(t => { try { if (!t.IsCanceled && !lifetime.IsCancellationRequested) action(); } finally { next.Dispose(); } }, TaskScheduler.Default);
    }

    public IReadOnlyList<string> Warnings()
    {
        var warnings = new List<string>();
        if (EngineError is { } error) warnings.Add(error);
        var (engineVer, host) = (EngineVersion?.Hachidori, link.Connected ? link.HostVersion : Store.Manifest.HostVersion);
        if (engineVer is not null && OfflinePlan.IsNewer(host, engineVer))
            warnings.Add($"Hachidori {host} is newer than the offline engine (built from {engineVer}). Offline results may differ until the plugin is updated.");
        warnings.AddRange(Store.Manifest.Skipped.Select(s => $"Not available offline: {s.Title}. {s.Reason}"));
        warnings.AddRange(LoadFailures.Select(f => $"{f.Dictionary.Title} did not load offline: {f.Error}"));
        return warnings;
    }

    private void CancelPending()
    {
        try { Interlocked.Exchange(ref pendingSync, null)?.Cancel(); } catch (ObjectDisposedException) { }
        try { Interlocked.Exchange(ref pendingSave, null)?.Cancel(); } catch (ObjectDisposedException) { }
        try { Interlocked.Exchange(ref activeImportCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        link.ConnectionChanged -= OnConnectionChanged; link.SnapshotChanged -= OnSnapshotChanged;
        CancelPending(); lifetime.Cancel();
        foreach (var (t, name) in new[] { (syncTask, "Sync"), (importTask, "Import") })
            try { t?.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException ex) { DiagnosticLog.Fault("offline", ex.GetBaseException(), $"{name} task faulted during shutdown"); }
        lock (engineGate) lock (gate) { engine?.Dispose(); engine = null; }
        http.Dispose(); lifetime.Dispose();
    }
}

/// <summary>Offline dictionary backend delegating to <see cref="OfflineMode"/>'s native engine.</summary>
public sealed class LocalBackend(OfflineMode offline, HttpClient http, Func<JsonObject> options) : IOfflineDictionaryBackend
{
    private const int PendingStatsLimit = 1000;
    private readonly ConcurrentQueue<(string Term, string Reading)> pendingStats = new();

    public string Name => "Offline engine";
    public bool IsLive => false;
    public bool Ready => offline.Ready;
    public JsonObject? SavedSnapshot => offline.EffectiveSnapshot;
    public bool Mirrors(JsonObject liveSnapshot, string hostVersion) => offline.Mirrors(liveSnapshot, hostVersion);
    public event Action? Changed { add => offline.Changed += value; remove => offline.Changed -= value; }

    public Task<LookupReply> LookupAsync(JsonObject message, CancellationToken ct = default) => Run(e => HachidoriPayloads.LookupReply(e.Lookup(message), LookupResult.Str(message["text"])), ct);
    public Task<LookupReply> KanjiAsync(string character, CancellationToken ct = default) => Run(e => HachidoriPayloads.KanjiReply(e.Kanji(HachidoriPayloads.Kanji(character)), character), ct);
    public Task<IReadOnlyList<WordSpan>> SegmentAsync(JsonObject message, string text, CancellationToken ct = default) => Run(e => WordSpan.Parse(e.Segment(message), text), ct);
    public Task<byte[]?> MediaAsync(string dictionary, string path, long generation, CancellationToken ct = default) => Run(e => e.Media(dictionary, path), ct);

    public Task<int?> LookupStatsAsync(string term, string reading, bool record, CancellationToken ct = default)
    {
        if (record && pendingStats.Count < PendingStatsLimit) pendingStats.Enqueue((term, reading));
        return Task.FromResult<int?>(null);
    }

    public async Task FlushLookupStatsAsync(IDictionaryBackend live, CancellationToken ct)
    {
        while (pendingStats.TryDequeue(out var l))
            try { await live.LookupStatsAsync(l.Term, l.Reading, record: true, ct).ConfigureAwait(false); }
            catch (HachidoriException) { return; }
    }

    public Task<byte[]?> AudioAsync(string expression, string reading, CancellationToken ct = default) => OfflineAudio.FetchAsync(http, options()["audioSources"], expression, reading, ct);
    private Task<T> Run<T>(Func<LocalEngine, T> call, CancellationToken ct) => Task.Run(() => call(offline.Loaded()), ct);
}
