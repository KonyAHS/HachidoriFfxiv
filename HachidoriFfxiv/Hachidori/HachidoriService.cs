namespace HachidoriFfxiv.Hachidori;

/// <summary>Everything the plugin asks Hachidori for, on top of <see cref="HachidoriLink"/>.</summary>
public sealed class HachidoriService : IDisposable, INpcPictureHost
{
    private const string EngineTarget = LiveBackend.EngineTarget, AnkiTarget = "hachidori-anki";

    private readonly Configuration config;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly LruCache<string, Task<LookupReply>> cache;
    private readonly LruCache<string, Task<byte[]?>> audioCache;
    private readonly LruCache<string, Task<IReadOnlyList<WordSpan>>> segmentCache;
    private readonly LiveBackend live;
    private IOfflineDictionaryBackend? local;
    private IOfflineAnkiMiner? offlineAnki;
    private string? lastCacheKey;
    private long localRetryAt;

    public HachidoriService(Configuration config)
    {
        this.config = config;
        cache = new(() => Math.Clamp(config.LookupCacheSize, 0, PerformanceModel.MaxLookupCache), StringComparer.Ordinal, static t => !t.IsFaulted && !t.IsCanceled);
        segmentCache = new(() => Math.Clamp(config.SegmentCacheSize, 0, 512), StringComparer.Ordinal, static t => !t.IsFaulted && !t.IsCanceled);
        audioCache = new(() => Math.Clamp(config.AudioCacheSize, 0, 256), StringComparer.Ordinal, static t => !t.IsFaulted && !t.IsCanceled && !(t.IsCompletedSuccessfully && t.Result is null));
        Link = new HachidoriLink(() => new UriBuilder("ws", config.RelayHost, config.RelayPort, "/link").Uri, ex => DiagnosticLog.Fault("relay", ex, "Dropped a sharing frame"));
        Link.SnapshotChanged += OnSnapshotChanged;
        Link.ConnectionChanged += OnConnectionChanged;
        live = new LiveBackend(Link, http, () =>
        {
            var host = (config.RelayHost ?? string.Empty).Trim();
            host = host.Length == 0 ? "127.0.0.1" : host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
            return $"http://{host}:{config.ApiPort}/";
        });
    }

    public int LookupCacheCount => cache.Count;
    public int SegmentCacheCount => segmentCache.Count;
    public int AudioCacheCount => audioCache.Count;
    public (CacheMetric Lookup, CacheMetric Segment, CacheMetric Audio) CacheMetrics() => (cache.Metrics(), segmentCache.Metrics(), audioCache.Metrics());

    internal HttpClient Http => http;
    public HachidoriLink Link { get; }
    public event Action? CacheCleared;
    public event Action<string, string>? WordMined;
    public void NotifyWordMined(string expression, string reading) { if (!string.IsNullOrWhiteSpace(expression)) WordMined?.Invoke(expression, reading ?? string.Empty); }

    public void AttachOffline(IOfflineDictionaryBackend? localBackend, IOfflineAnkiMiner? ankiMiner)
    {
        if (local is not null) local.Changed -= ClearCache;
        local = localBackend;
        if (local is not null) local.Changed += ClearCache;
        offlineAnki = ankiMiner;
    }

    public IDictionaryBackend Backend => (config.DictionarySource == DictionarySource.BuiltIn || !Link.Connected) && local is { Ready: true } ? local : live;
    public bool UsingOffline => !Backend.IsLive;

    /// <summary>
    /// While Hachidori is linked, dictionary reads still come from the synced copy when it holds the same dictionaries:
    /// that skips the relay and the browser. Settings, statistics, audio and cards stay with the host.
    /// </summary>
    public bool ReadsLocally => config.PreferLocalDictionaries && Environment.TickCount64 >= Interlocked.Read(ref localRetryAt)
        && local is { Ready: true } copy && !UsingOffline && copy.Mirrors(Link.Snapshot, Link.HostVersion);

    public void DistrustLocal(Exception ex)
    {
        Interlocked.Exchange(ref localRetryAt, Environment.TickCount64 + 60_000);
        DiagnosticLog.Write("offline", $"Reading the local dictionary copy failed ({ex.Message}); lookups go through the link for a minute.", DiagLevel.Warn);
    }

    public Task<JsonObject> ForHostAsync(JsonObject request, CancellationToken ct = default) => live.ForHostAsync(request, ct);

    private async Task<T> ReadAsync<T>(Func<IDictionaryBackend, Task<T>> read)
    {
        if (!ReadsLocally || local is not { } copy) return await read(Backend).ConfigureAwait(false);
        try { return await read(copy).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { DistrustLocal(ex); return await read(Backend).ConfigureAwait(false); }
    }
    public JsonObject Snapshot => !UsingOffline && Link.Connected ? Link.Snapshot : local?.SavedSnapshot ?? Link.Snapshot;
    public JsonObject Options => Snapshot["options"] as JsonObject ?? new JsonObject();
    public string? AnkiApiKey => NullIfBlank(JsonUtil.Str((Options["anki"] as JsonObject)?["apiKey"])?.Trim());
    public IEnumerable<JsonObject> Dictionaries => (Snapshot["dictionaryState"]?["dictionaries"] as JsonArray)?.OfType<JsonObject>() ?? [];
    public bool OptionBool(string name, bool fallback) => JsonUtil.Bool(Options[name], fallback);
    public double OptionNumber(string name, double fallback) => JsonUtil.Double(Options[name], fallback);
    public string OptionString(string name, string fallback) => JsonUtil.OptStr(Options[name]) ?? fallback;

    public void ClearCache() { cache.Clear(); segmentCache.Clear(); audioCache.Clear(); offlineAnki?.InvalidateCache(); CacheCleared?.Invoke(); }
    public void TrimCaches() { cache.Trim(); segmentCache.Trim(); audioCache.Trim(); }

    private void OnSnapshotChanged()
    {
        var key = $"{Link.Snapshot["dictionaryState"]?.ToJsonString()}\u0001{Link.Snapshot["options"]?.ToJsonString()}";
        if (string.Equals(key, lastCacheKey, StringComparison.Ordinal)) return;
        lastCacheKey = key;
        ClearCache();
    }

    private void OnConnectionChanged()
    {
        lastCacheKey = null;
        ClearCache();
        if (Link.Connected && local is not null) _ = local.FlushLookupStatsAsync(live, CancellationToken.None);
    }

    private static async Task<T> TrackAsync<T>(string op, Func<Task<T>> work, Action<T, double>? onOk = null, Func<T, long>? bytes = null)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var result = await work().ConfigureAwait(false);
            var ms = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp(op, ms, ok: true, bytes: bytes?.Invoke(result) ?? 0);
            onOk?.Invoke(result, ms);
            return result;
        }
        catch { PerfTelemetry.RecordOp(op, PerfTelemetry.ElapsedMs(started), ok: false); throw; }
    }

    private static Task<T> GetOrCreateCached<T>(LruCache<string, Task<T>> lru, string key, Func<Task<T>> factory)
    {
        if (lru.TryGet(key, out var existing)) return existing;
        var created = factory();
        lru.Set(key, created);
        return created;
    }

    public Task<IReadOnlyList<WordSpan>> SegmentAsync(string text) => text.IndexOfAny(['\r', '\n']) < 0 ? SegmentUnwrappedAsync(text)
        : GetOrCreateCached(segmentCache, $"wrapped|{config.ScanLength}|{config.UsePersonalDictionary}|{text}", () => SegmentWrappedAsync(text));

    private Task<IReadOnlyList<WordSpan>> SegmentUnwrappedAsync(string text) =>
        GetOrCreateCached(segmentCache, $"{config.ScanLength}|{config.UsePersonalDictionary}|{text}", () =>
        {
            var personal = config.UsePersonalDictionary && OptionBool("personalDictionaryEnabled", true);
            return TrackAsync("segment", () => ReadAsync(b => b.SegmentAsync(HachidoriPayloads.Segment(text, config.ScanLength, personal), text)), (res, ms) => DiagnosticLog.Write("segment", $"characters={text.Length}, words={res.Count}, local={UsingOffline || ReadsLocally}", DiagLevel.Debug, ms: Math.Round(ms, 1)));
        });

    /// <summary>The same line wraps differently in each window, so every layout shares the words of the unwrapped line.</summary>
    private async Task<IReadOnlyList<WordSpan>> SegmentWrappedAsync(string text)
    {
        var (collapsed, toSource) = CollapseSingleWraps(text, '\n');
        var words = await SegmentUnwrappedAsync(collapsed).ConfigureAwait(false);
        var mapped = new List<WordSpan>(words.Count);
        foreach (var s in words) if (s.Start >= 0 && s.End <= collapsed.Length && s.Length >= 1) mapped.Add(new(toSource[s.Start], toSource[s.End - 1] + 1 - toSource[s.Start]));
        return mapped;
    }

    /// <summary>Strips single line wraps while keeping paragraph breaks (\n\n) as <paramref name="paragraphSeparator"/>, returning collapsed text and a char-to-source index map.</summary>
    internal static (string Collapsed, int[] ToSource) CollapseSingleWraps(string text, char paragraphSeparator)
    {
        var sb = new StringBuilder(text.Length);
        var toSource = new int[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n')
            {
                var next = i + 1 + (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 1 : 0);
                if (next < text.Length && text[next] is '\r' or '\n')
                {
                    toSource[sb.Length] = i; sb.Append(paragraphSeparator);
                    while (next < text.Length && text[next] is '\r' or '\n') next++;
                }
                i = next - 1;
                continue;
            }
            toSource[sb.Length] = i; sb.Append(c);
        }
        return (sb.ToString(), toSource);
    }

    public Task<byte[]?> GetImageAsync(string dictionary, string path, long generation, CancellationToken ct)
    {
        var backend = DictionaryGeneration.IsLocal(generation) && local is { Ready: true } copy ? copy : Backend;
        return TrackAsync("image.fetch", () => backend.MediaAsync(dictionary, path, generation, ct),
            (b, ms) => DiagnosticLog.Write("image", $"generation={generation}, bytes={b?.Length ?? 0}, backend={backend.Name}", DiagLevel.Debug, ms: Math.Round(ms, 1)), b => b?.Length ?? 0);
    }

    IReadOnlyList<HostDictionary> INpcPictureHost.Dictionaries => Dictionaries.Select(d => new HostDictionary(JsonUtil.Str(d["id"]), JsonUtil.Str(d["title"]), JsonUtil.OptStr(d["revision"]))).Where(d => d.Title.Length > 0).ToList();
    async Task<long> INpcPictureHost.GenerationAsync(CancellationToken ct) =>
        (await Link.RequestAsync(EngineTarget, "hd_status", null, ct).ConfigureAwait(false))?["generation"] is JsonValue g && g.TryGetValue<long>(out var gen)
            ? gen : throw new HachidoriException("The host did not report its dictionary generation.");
    Task<byte[]?> INpcPictureHost.MediaAsync(string dictionary, string path, long generation, CancellationToken ct) => GetImageAsync(dictionary, path, generation, ct);
    Task<JsonNode?> INpcPictureHost.ImportAsync(string type, JsonObject payload, CancellationToken ct) => Link.RequestAsync(NpcImageDictionary.Target, type, payload, ct);
    async Task INpcPictureHost.RemoveAsync(HostDictionary dictionary, CancellationToken ct)
    {
        var payload = new JsonObject { ["title"] = dictionary.Title };
        if (dictionary.Id.Length > 0) payload["id"] = dictionary.Id;
        await Link.RequestAsync(EngineTarget, "hd_remove", payload, ct).ConfigureAwait(false);
    }

    public Task<LookupReply> LookupAsync(string text) =>
        GetOrCreateCached(cache, $"t\u0001{config.ScanLength}\u0001{config.MaxResults}\u0001{config.UsePersonalDictionary}\u0001{text}",
            () => TrackAsync("lookup.term", () => ReadAsync(b => b.LookupAsync(HachidoriPayloads.Lookup(text, config.MaxResults, config.ScanLength,
                HachidoriPayloads.LookupOptions(config.UsePersonalDictionary && OptionBool("personalDictionaryEnabled", true), Options))))));

    public Task<LookupReply> KanjiAsync(string character) =>
        GetOrCreateCached(cache, $"k\u0001{character}", () => TrackAsync("lookup.kanji", () => ReadAsync(b => b.KanjiAsync(character))));

    public Task<int?> LookupStatsAsync(string term, string reading, bool record) => Backend.LookupStatsAsync(term, reading, record);
    public bool UseOfflineAnki => (UsingOffline || config.StandaloneAnki.PreferStandalone) && offlineAnki is not null;

    public async Task<AnkiStatus> AnkiStatusAsync(string? templateId = null)
    {
        var effectiveId = NullIfBlank(templateId) ?? NullIfBlank(config.AnkiTemplateId);
        if (UseOfflineAnki) return await offlineAnki!.StatusAsync(effectiveId).ConfigureAwait(false);
        var payload = new JsonObject();
        if (effectiveId is not null) payload["templateId"] = effectiveId;
        var reply = await Link.RequestAsync(AnkiTarget, "hd_anki_status", payload).ConfigureAwait(false);
        return new AnkiStatus(JsonUtil.Bool(reply?["available"]), reply?["configKey"]?.ToString(), reply?["error"]?.ToString());
    }

    public JsonObject BuildMiningRequest(LookupReply reply, LookupResult result, ScanContext context, string? configKey)
    {
        var dicts = Dictionaries.ToList();
        var freqModes = dicts.GroupBy(d => JsonUtil.Str(d["title"])).ToDictionary(g => g.Key, g => g.First()["frequencyMode"]?.DeepClone());
        var req = (JsonObject)result.Raw.DeepClone();
        if (req["term"]?["frequencies"] is JsonArray freqs)
            foreach (var g in freqs.OfType<JsonObject>())
                if (freqModes.TryGetValue(JsonUtil.Str(g["dictionary"]), out var mode) && mode is not null) g["frequencyMode"] = mode.DeepClone();

        (req["generation"], req["sentence"], req["matchOffset"], req["matched"], req["searchQuery"], req["popupSelectionText"], req["documentTitle"], req["pageUrl"]) =
            (reply.Generation, context.Sentence, context.MatchOffset, result.Matched.Length > 0 ? result.Matched : result.Term.Expression, reply.Query, "", context.DocumentTitle, "");
        req["dictionaryAliases"] = new JsonObject(dicts.Where(d => JsonUtil.Str(d["displayName"]).Length > 0).GroupBy(d => JsonUtil.Str(d["title"])).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)JsonUtil.Str(g.First()["displayName"]))));
        req["dictionaryIds"] = new JsonObject(dicts.GroupBy(d => JsonUtil.Str(d["title"])).Select(g => KeyValuePair.Create(g.Key, g.First()["id"]?.DeepClone())));
        req["frequencyDictionaries"] = new JsonArray(dicts.Where(d => JsonUtil.Bool(d["enabled"], true) && JsonUtil.Double(d["frequencyCount"]) > 0).Select(d => (JsonNode?)JsonUtil.Str(d["title"])).ToArray());
        req["captureUnavailable"] = config.CaptureScreenshot ? new JsonArray("sentence-audio", "gif") : new JsonArray("screenshot", "sentence-audio", "gif");
        if (configKey is not null) req["configKey"] = configKey;
        if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId)) req["templateId"] = config.AnkiTemplateId;
        return req;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    public bool IsLocalRelayHost => (config.RelayHost ?? string.Empty).Trim() is "" or "127.0.0.1" or "::1" or "[::1]" || string.Equals((config.RelayHost ?? string.Empty).Trim(), "localhost", StringComparison.OrdinalIgnoreCase);
    public string TemplateDuplicateBehavior(string? templateId = null) => offlineAnki?.DuplicateBehaviorFor(NullIfBlank(templateId ?? config.AnkiTemplateId)) ?? string.Empty;
    public async Task<AnkiDecision> AnkiPreflightAsync(JsonObject request, CancellationToken ct = default) => (await AnkiPreflightManyAsync([request], ct).ConfigureAwait(false))[0];

    public async Task<AnkiDecision[]> AnkiPreflightManyAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0) return [];
        if (UseOfflineAnki) return await offlineAnki!.PreflightManyAsync(requests, ct).ConfigureAwait(false);
        if (IsLocalRelayHost && offlineAnki is not null && await offlineAnki.TryLivePreflightManyAsync(requests, ct).ConfigureAwait(false) is { } fast) return fast;
        return await Task.WhenAll(requests.Select(async req =>
        {
            try { return AnkiDecision.FromJson(await Link.RequestAsync(AnkiTarget, "hd_anki_preflight", new() { ["request"] = (await ForHostAsync(req, ct).ConfigureAwait(false)).DeepClone() }, ct).ConfigureAwait(false)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return new AnkiDecision { State = "error", CanAdd = false, Error = ex.Message }; }
        })).ConfigureAwait(false);
    }

    public async Task<AnkiDecision> AnkiSubmitAsync(JsonObject request, ScreenshotMedia? screenshot = null)
    {
        var (op, started, route) = (DiagnosticLog.NewOp("mine"), DiagnosticLog.Now(), UseOfflineAnki ? "offline" : "relay");
        DiagnosticLog.Write("anki", $"Submitting note via {route} (screenshot={screenshot is not null}, template={NullIfBlank(config.AnkiTemplateId) ?? "host default"}).", DiagLevel.Info, op);
        try
        {
            var decision = route == "offline"
                ? await offlineAnki!.SubmitAsync(request, screenshot).ConfigureAwait(false)
                : AnkiDecision.FromJson(await Link.RequestAsync(AnkiTarget, "hd_anki_submit", HachidoriPayloads.Submit(await ForHostAsync(request).ConfigureAwait(false), screenshot)).ConfigureAwait(false));
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("anki.submit", elapsed, ok: decision.Error is null);
            DiagnosticLog.Write("anki", $"Submit finished: state={decision.State}, notes={decision.NoteIds.Length}, error={decision.Error ?? "none"}", decision.Error is null ? DiagLevel.Info : DiagLevel.Warn, op, Math.Round(elapsed, 1));
            return decision;
        }
        catch (Exception ex)
        {
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("anki.submit", elapsed, ok: false);
            DiagnosticLog.Write("anki", $"Submit threw {ex.GetType().Name}: {ex.Message}", DiagLevel.Warn, op, Math.Round(elapsed, 1));
            throw;
        }
    }

    public async Task AnkiBrowseAsync(long[] noteIds, string expression, string? configKey, string? templateId = null)
    {
        var effectiveId = NullIfBlank(templateId) ?? NullIfBlank(config.AnkiTemplateId);
        if (UseOfflineAnki) { await offlineAnki!.BrowseAsync(noteIds, expression, effectiveId).ConfigureAwait(false); return; }
        var req = new JsonObject { ["noteIds"] = new JsonArray(noteIds.Select(id => (JsonNode?)id).ToArray()), ["expression"] = expression, ["configKey"] = configKey };
        if (effectiveId is not null) req["templateId"] = effectiveId;
        await Link.RequestAsync(AnkiTarget, "hd_anki_browse", new() { ["request"] = req }).ConfigureAwait(false);
    }

    public Task<byte[]?> GetAudioAsync(string expression, string reading) =>
        GetOrCreateCached(audioCache, $"{expression}\u0001{reading}", () =>
        {
            var backend = Backend;
            return TrackAsync("audio.pronunciation", () => backend.AudioAsync(expression, reading),
                (data, ms) => DiagnosticLog.Write("audio", $"Audio sources resolved; backend={backend.Name}, returnedBytes={data?.Length ?? 0}", DiagLevel.Info, ms: Math.Round(ms, 1)), data => data?.Length ?? 0);
        });

    public void Dispose()
    {
        Link.SnapshotChanged -= OnSnapshotChanged; Link.ConnectionChanged -= OnConnectionChanged;
        if (local is not null) local.Changed -= ClearCache;
        offlineAnki?.Dispose(); Link.Dispose(); http.Dispose();
    }
}

public sealed record ScanContext(string Sentence, int MatchOffset, string DocumentTitle, long? LineId = null);
