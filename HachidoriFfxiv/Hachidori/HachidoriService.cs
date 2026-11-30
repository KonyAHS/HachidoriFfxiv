using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HachidoriFfxiv.Hachidori;

/// <summary>Everything the plugin asks Hachidori for, on top of <see cref="HachidoriLink"/>.</summary>
public sealed class HachidoriService : IDisposable, INpcPictureHost
{
    private const string EngineTarget = LiveBackend.EngineTarget;
    private const string AnkiTarget = "hachidori-anki";

    private readonly Configuration config;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly LruCache<string, Task<LookupReply>> cache = new(StringComparer.Ordinal);
    private readonly LruCache<string, Task<byte[]?>> audioCache = new(StringComparer.Ordinal);
    private readonly LruCache<string, Task<IReadOnlyList<WordSpan>>> segmentCache = new(StringComparer.Ordinal);
    private readonly LiveBackend live;
    private IOfflineDictionaryBackend? local;
    private IOfflineAnkiMiner? offlineAnki;
    private string? lastCacheKey;

    public int LookupCacheCount => cache.Count;
    public int SegmentCacheCount => segmentCache.Count;
    public int AudioCacheCount => audioCache.Count;

    public readonly record struct CacheMetric(int Count, int Limit, long Hits, long Misses, long Evictions, long Clears);

    public (CacheMetric Lookup, CacheMetric Segment, CacheMetric Audio) CacheMetrics() =>
    (
        cache.Stats(Math.Clamp(config.LookupCacheSize, 0, 2048)),
        segmentCache.Stats(Math.Clamp(config.SegmentCacheSize, 0, 512)),
        audioCache.Stats(Math.Clamp(config.AudioCacheSize, 0, 256))
    );

    /// <summary>Thread-safe O(1) bounded LRU cache used for lookup, segment, and pronunciation caches.</summary>
    private sealed class LruCache<TKey, TValue>(IEqualityComparer<TKey> comparer) where TKey : notnull
    {
        private readonly object gate = new();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> map = new(comparer);
        private readonly LinkedList<(TKey Key, TValue Value)> order = new();
        private long hits;
        private long misses;
        private long evictions;
        private long clears;

        public int Count
        {
            get { lock (gate) return map.Count; }
        }

        public CacheMetric Stats(int limit)
        {
            lock (gate) return new CacheMetric(map.Count, limit, hits, misses, evictions, clears);
        }

        public bool TryGet(TKey key, out TValue value, Func<TValue, bool> isValid)
        {
            lock (gate)
            {
                if (map.TryGetValue(key, out var node))
                {
                    if (isValid(node.Value.Value))
                    {
                        if (node != order.First)
                        {
                            order.Remove(node);
                            order.AddFirst(node);
                        }
                        hits++;
                        value = node.Value.Value;
                        return true;
                    }
                    order.Remove(node);
                    map.Remove(key);
                }
                misses++;
                value = default!;
                return false;
            }
        }

        public void Set(TKey key, TValue value, int limit)
        {
            if (limit <= 0)
                return;
            lock (gate)
            {
                if (map.TryGetValue(key, out var existing))
                {
                    existing.Value = (key, value);
                    if (existing != order.First)
                    {
                        order.Remove(existing);
                        order.AddFirst(existing);
                    }
                }
                else
                {
                    var node = order.AddFirst((key, value));
                    map[key] = node;
                }
                while (map.Count > limit && order.Last is { } tail)
                {
                    order.RemoveLast();
                    map.Remove(tail.Value.Key);
                    evictions++;
                }
            }
        }

        public void Trim(int limit)
        {
            var cap = Math.Max(0, limit);
            lock (gate)
            {
                if (cap == 0)
                {
                    evictions += map.Count;
                    map.Clear();
                    order.Clear();
                    return;
                }
                while (map.Count > cap && order.Last is { } tail)
                {
                    order.RemoveLast();
                    map.Remove(tail.Value.Key);
                    evictions++;
                }
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                clears++;
                map.Clear();
                order.Clear();
            }
        }
    }

    public HachidoriService(Configuration config)
    {
        this.config = config;
        Link = new HachidoriLink(() => new UriBuilder("ws", config.RelayHost, config.RelayPort, "/link").Uri,
            ex => DiagnosticLog.Fault("relay", ex, "Dropped a sharing frame"));
        Link.SnapshotChanged += OnSnapshotChanged;
        Link.ConnectionChanged += OnConnectionChanged;
        live = new LiveBackend(Link, http, () =>
        {
            var host = (config.RelayHost ?? string.Empty).Trim();
            if (host.Length == 0) host = "127.0.0.1";
            else if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
            return $"http://{host}:{config.ApiPort}/";
        });
    }

    internal HttpClient Http => http;

    public void AttachOffline(IOfflineDictionaryBackend? localBackend, IOfflineAnkiMiner? ankiMiner)
    {
        if (local is not null)
            local.Changed -= ClearCache;
        local = localBackend;
        if (local is not null)
            local.Changed += ClearCache;
        offlineAnki = ankiMiner;
    }

    public HachidoriLink Link { get; }

    /// <summary>
    /// Live Hachidori whenever it is linked (unless Built-in source is explicitly chosen);
    /// the local engine when Built-in is selected or the live host is unreachable and local
    /// dictionaries are ready; otherwise live, which reports why it is unreachable.
    /// </summary>
    public IDictionaryBackend Backend =>
        (config.DictionarySource == DictionarySource.BuiltIn || !Link.Connected) && local is { Ready: true }
            ? local
            : live;

    public bool UsingOffline => !Backend.IsLive;

    /// <summary>Hachidori's settings: the host's when live is active, else the offline copy (including standalone dicts/templates).</summary>
    public JsonObject Snapshot => !UsingOffline && Link.Connected
        ? Link.Snapshot
        : local?.SavedSnapshot is { } saved
            ? saved
            : Link.Snapshot;

    public JsonObject Options => Snapshot["options"] as JsonObject ?? new JsonObject();

    /// <summary>AnkiConnect API key shared by Hachidori's settings, if configured.</summary>
    public string? AnkiApiKey =>
        (Options["anki"] as JsonObject)?["apiKey"] is JsonValue v
        && v.TryGetValue<string>(out var s)
        && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    public IEnumerable<JsonObject> Dictionaries =>
        (Snapshot["dictionaryState"]?["dictionaries"] as JsonArray)?.OfType<JsonObject>() ?? [];

    private void OnSnapshotChanged()
    {
        // Only invalidate lookup/segment caches when dictionaries or options changed;
        // lookupStats updates arrive after every lookup and must not wipe segmentCache.
        var snap = Link.Snapshot;
        var key = $"{snap["dictionaryState"]?.ToJsonString()}\u0001{snap["options"]?.ToJsonString()}";
        if (string.Equals(key, lastCacheKey, StringComparison.Ordinal))
            return;
        lastCacheKey = key;
        ClearCache();
    }

    private void OnConnectionChanged()
    {
        lastCacheKey = null;
        ClearCache();
        if (Link.Connected && local is not null)
            _ = local.FlushLookupStatsAsync(live, CancellationToken.None);
    }

    public bool OptionBool(string name, bool fallback) =>
        Options[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    public double OptionNumber(string name, double fallback) =>
        Options[name] is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;

    public string OptionString(string name, string fallback) =>
        Options[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;

    public event Action? CacheCleared;

    public void ClearCache()
    {
        cache.Clear();
        segmentCache.Clear();
        audioCache.Clear();
        offlineAnki?.InvalidateCache();
        CacheCleared?.Invoke();
    }

    /// <summary>Evicts least-recently-used entries down to the current configured cache caps immediately.</summary>
    public void TrimCaches()
    {
        cache.Trim(Math.Clamp(config.LookupCacheSize, 0, 2048));
        segmentCache.Trim(Math.Clamp(config.SegmentCacheSize, 0, 512));
        audioCache.Trim(Math.Clamp(config.AudioCacheSize, 0, 256));
    }

    // ---------------------------------------------------------------- lookups

    public Task<IReadOnlyList<WordSpan>> SegmentAsync(string text)
    {
        var limit = Math.Clamp(config.SegmentCacheSize, 0, 512);
        if (limit <= 0)
            return SegmentUncachedAsync(text);
        var key = $"{config.ScanLength}|{config.UsePersonalDictionary}|{text}";
        if (segmentCache.TryGet(key, out var task, static t => !t.IsFaulted && !t.IsCanceled))
            return task;
        var created = SegmentUncachedAsync(text);
        segmentCache.Set(key, created, limit);
        return created;
    }

    private async Task<IReadOnlyList<WordSpan>> SegmentUncachedAsync(string text)
    {
        var backend = Backend;
        var started = DiagnosticLog.Now();
        var personal = config.UsePersonalDictionary && OptionBool("personalDictionaryEnabled", true);
        if (text.IndexOfAny(['\r', '\n']) < 0)
        {
            try
            {
                var direct = await backend.SegmentAsync(HachidoriPayloads.Segment(text, config.ScanLength, personal), text).ConfigureAwait(false);
                var ms = PerfTelemetry.ElapsedMs(started);
                PerfTelemetry.RecordOp("segment", ms, ok: true);
                DiagnosticLog.Write("segment", $"characters={text.Length}, words={direct.Count}, backend={backend.Name}", DiagLevel.Debug, ms: Math.Round(ms, 1));
                return direct;
            }
            catch
            {
                PerfTelemetry.RecordOp("segment", PerfTelemetry.ElapsedMs(started), ok: false);
                throw;
            }
        }

        // Strip single line wraps (e.g. "思\n案") so words split across a UI line break tokenize
        // whole, while keeping paragraph breaks (\n\n) as boundaries, then map spans back to source.
        var sb = new System.Text.StringBuilder(text.Length);
        var toSource = new int[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n')
            {
                var next = i + 1;
                if (c == '\r' && next < text.Length && text[next] == '\n') next++;
                if (next < text.Length && text[next] is '\r' or '\n')
                {
                    toSource[sb.Length] = i;
                    sb.Append('\n');
                }
                i = next - 1;
                continue;
            }
            toSource[sb.Length] = i;
            sb.Append(c);
        }

        var collapsed = sb.ToString();
        try
        {
            var raw = await backend.SegmentAsync(HachidoriPayloads.Segment(collapsed, config.ScanLength, personal), collapsed).ConfigureAwait(false);
            var mapped = new List<WordSpan>(raw.Count);
            foreach (var span in raw)
            {
                if (span.Start < 0 || span.End > collapsed.Length || span.Length < 1) continue;
                var srcStart = toSource[span.Start];
                var srcEnd = toSource[span.End - 1] + 1;
                mapped.Add(new WordSpan(srcStart, srcEnd - srcStart));
            }
            var ms = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("segment", ms, ok: true);
            DiagnosticLog.Write("segment", $"characters={text.Length}, words={mapped.Count}, backend={backend.Name}", DiagLevel.Debug, ms: Math.Round(ms, 1));
            return mapped;
        }
        catch
        {
            PerfTelemetry.RecordOp("segment", PerfTelemetry.ElapsedMs(started), ok: false);
            throw;
        }
    }

    public async Task<byte[]?> GetImageAsync(string dictionary, string path, long generation, CancellationToken ct)
    {
        var backend = Backend;
        var started = DiagnosticLog.Now();
        try
        {
            var bytes = await backend.MediaAsync(dictionary, path, generation, ct).ConfigureAwait(false);
            var ms = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("image.fetch", ms, ok: true, bytes: bytes?.Length ?? 0);
            DiagnosticLog.Write("image", $"generation={generation}, bytes={bytes?.Length ?? 0}, backend={backend.Name}", DiagLevel.Debug, ms: Math.Round(ms, 1));
            return bytes;
        }
        catch
        {
            PerfTelemetry.RecordOp("image.fetch", PerfTelemetry.ElapsedMs(started), ok: false);
            throw;
        }
    }

    // ---------------------------------------------------------------- NPC pictures

    IReadOnlyList<HostDictionary> INpcPictureHost.Dictionaries => Dictionaries
        .Select(d => new HostDictionary(Text(d["id"]) ?? "", Text(d["title"]) ?? "", Text(d["revision"])))
        .Where(d => d.Title.Length > 0).ToList();

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    async Task<long> INpcPictureHost.GenerationAsync(CancellationToken ct)
    {
        var reply = await Link.RequestAsync(EngineTarget, "hd_status", null, ct).ConfigureAwait(false);
        return reply?["generation"] is JsonValue g && g.TryGetValue<long>(out var generation)
            ? generation : throw new HachidoriException("The host did not report its dictionary generation.");
    }

    Task<byte[]?> INpcPictureHost.MediaAsync(string dictionary, string path, long generation, CancellationToken ct) =>
        GetImageAsync(dictionary, path, generation, ct);

    Task<JsonNode?> INpcPictureHost.ImportAsync(string type, JsonObject payload, CancellationToken ct) =>
        Link.RequestAsync(NpcImageDictionary.Target, type, payload, ct);

    async Task INpcPictureHost.RemoveAsync(HostDictionary dictionary, CancellationToken ct)
    {
        var payload = new JsonObject { ["title"] = dictionary.Title };
        if (dictionary.Id.Length > 0) payload["id"] = dictionary.Id;
        await Link.RequestAsync(EngineTarget, "hd_remove", payload, ct).ConfigureAwait(false);
    }

    public Task<LookupReply> LookupAsync(string text)
    {
        var key = $"t\u0001{config.ScanLength}\u0001{config.MaxResults}\u0001{config.UsePersonalDictionary}\u0001{text}";
        return Cached(key, () => LookupUncachedAsync(text));
    }

    public Task<LookupReply> KanjiAsync(string character) =>
        Cached($"k\u0001{character}", () => KanjiUncachedAsync(character));

    private Task<LookupReply> Cached(string key, Func<Task<LookupReply>> factory)
    {
        var limit = Math.Clamp(config.LookupCacheSize, 0, 2048);
        if (limit <= 0)
            return factory();
        if (cache.TryGet(key, out var existing, static t => !t.IsFaulted && !t.IsCanceled))
            return existing;
        var task = factory();
        cache.Set(key, task, limit);
        return task;
    }

    private async Task<LookupReply> LookupUncachedAsync(string text)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var reply = await Backend.LookupAsync(HachidoriPayloads.Lookup(text, config.MaxResults, config.ScanLength,
                HachidoriPayloads.LookupOptions(config.UsePersonalDictionary && OptionBool("personalDictionaryEnabled", true), Options))).ConfigureAwait(false);
            PerfTelemetry.RecordOp("lookup.term", PerfTelemetry.ElapsedMs(started), ok: true);
            return reply;
        }
        catch
        {
            PerfTelemetry.RecordOp("lookup.term", PerfTelemetry.ElapsedMs(started), ok: false);
            throw;
        }
    }

    private async Task<LookupReply> KanjiUncachedAsync(string character)
    {
        var started = DiagnosticLog.Now();
        try
        {
            var reply = await Backend.KanjiAsync(character).ConfigureAwait(false);
            PerfTelemetry.RecordOp("lookup.kanji", PerfTelemetry.ElapsedMs(started), ok: true);
            return reply;
        }
        catch
        {
            PerfTelemetry.RecordOp("lookup.kanji", PerfTelemetry.ElapsedMs(started), ok: false);
            throw;
        }
    }

    // ------------------------------------------------------- lookup statistics

    /// <summary>Reads (or records) Hachidori's lookup count for a headword. Null when counts are off or unavailable.</summary>
    public Task<int?> LookupStatsAsync(string term, string reading, bool record) =>
        Backend.LookupStatsAsync(term, reading, record);

    // -------------------------------------------------------------------- Anki

    public bool UseOfflineAnki => (UsingOffline || config.StandaloneAnki.PreferStandalone) && offlineAnki is not null;

    public async Task<AnkiStatus> AnkiStatusAsync(string? templateId = null)
    {
        var effectiveTemplateId = NullIfBlank(templateId) ?? NullIfBlank(config.AnkiTemplateId);
        // Offline or standalone template: render the note locally and talk directly to AnkiConnect.
        if (UseOfflineAnki)
            return await offlineAnki!.StatusAsync(effectiveTemplateId).ConfigureAwait(false);
        var payload = new JsonObject();
        if (effectiveTemplateId is not null)
            payload["templateId"] = effectiveTemplateId;
        var reply = await Link.RequestAsync(AnkiTarget, "hd_anki_status", payload).ConfigureAwait(false);
        var available = reply?["available"] is JsonValue a && a.TryGetValue<bool>(out var b) && b;
        return new AnkiStatus(available, reply?["configKey"]?.ToString(), reply?["error"]?.ToString());
    }

    /// <summary>The mining request Hachidori's popup sends for a result (content.js getRequest).</summary>
    public JsonObject BuildMiningRequest(LookupReply reply, LookupResult result, ScanContext context, string? configKey)
    {
        var dictionaries = Dictionaries.ToList();
        var frequencyModes = dictionaries
            .GroupBy(d => LookupResult.Str(d["title"]))
            .ToDictionary(g => g.Key, g => g.First()["frequencyMode"]?.DeepClone());
        var request = (JsonObject)result.Raw.DeepClone();
        if (request["term"] is JsonObject term && term["frequencies"] is JsonArray frequencies)
        {
            foreach (var group in frequencies.OfType<JsonObject>())
            {
                if (frequencyModes.TryGetValue(LookupResult.Str(group["dictionary"]), out var mode) && mode is not null)
                    group["frequencyMode"] = mode.DeepClone();
            }
        }

        var matched = result.Matched.Length > 0 ? result.Matched : result.Term.Expression;
        request["generation"] = reply.Generation;
        request["sentence"] = context.Sentence;
        request["matchOffset"] = context.MatchOffset;
        request["matched"] = matched;
        request["searchQuery"] = reply.Query;
        request["popupSelectionText"] = string.Empty;
        request["documentTitle"] = context.DocumentTitle;
        request["pageUrl"] = string.Empty;
        request["dictionaryAliases"] = new JsonObject(dictionaries
            .Where(d => LookupResult.Str(d["displayName"]).Length > 0)
            .GroupBy(d => LookupResult.Str(d["title"]))
            .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)LookupResult.Str(g.First()["displayName"]))));
        request["dictionaryIds"] = new JsonObject(dictionaries
            .GroupBy(d => LookupResult.Str(d["title"]))
            .Select(g => KeyValuePair.Create(g.Key, g.First()["id"]?.DeepClone())));
        request["frequencyDictionaries"] = new JsonArray(dictionaries
            .Where(d => d["enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var en) || en)
            .Where(d => d["frequencyCount"] is JsonValue c && c.TryGetValue<double>(out var n) && n > 0)
            .Select(d => (JsonNode?)LookupResult.Str(d["title"])).ToArray());
        // The plugin sends its own game screenshot when it can (see MediaMiner); sentence audio and the
        // GIF are attached through AnkiConnect afterwards, so Hachidori leaves those markers empty
        // ({gif} falls back to the screenshot until the GIF replaces it).
        request["captureUnavailable"] = config.CaptureScreenshot
            ? new JsonArray("sentence-audio", "gif")
            : new JsonArray("screenshot", "sentence-audio", "gif");
        if (configKey is not null)
            request["configKey"] = configKey;
        if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId))
            request["templateId"] = config.AnkiTemplateId;
        return request;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public bool IsLocalRelayHost
    {
        get
        {
            var host = (config.RelayHost ?? string.Empty).Trim();
            return host.Length == 0
                || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
                || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase);
        }
    }

    public string TemplateDuplicateBehavior(string? templateId = null) =>
        offlineAnki?.DuplicateBehaviorFor(NullIfBlank(templateId ?? config.AnkiTemplateId)) ?? string.Empty;

    public async Task<AnkiDecision> AnkiPreflightAsync(JsonObject request, CancellationToken ct = default) =>
        (await AnkiPreflightManyAsync([request], ct).ConfigureAwait(false))[0];

    public async Task<AnkiDecision[]> AnkiPreflightManyAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0)
            return [];

        if (UseOfflineAnki)
            return await offlineAnki!.PreflightManyAsync(requests, ct).ConfigureAwait(false);

        if (IsLocalRelayHost && offlineAnki is not null)
        {
            var fast = await offlineAnki.TryLivePreflightManyAsync(requests, ct).ConfigureAwait(false);
            if (fast is not null)
                return fast;
        }

        // Fallback: live host (remote relay, overwrite mode, cross-model "all" scope, profiles, etc.).
        var tasks = requests.Select(async req =>
        {
            try
            {
                var reply = await Link.RequestAsync(AnkiTarget, "hd_anki_preflight", new JsonObject { ["request"] = req.DeepClone() }, ct)
                    .ConfigureAwait(false);
                return ParseDecision(reply);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new AnkiDecision { State = "error", CanAdd = false, Error = ex.Message };
            }
        }).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task<AnkiDecision> AnkiSubmitAsync(JsonObject request, ScreenshotMedia? screenshot = null)
    {
        var op = DiagnosticLog.NewOp("mine");
        var started = DiagnosticLog.Now();
        var route = UseOfflineAnki ? "offline" : "relay";
        DiagnosticLog.Write("anki", $"Submitting note via {route} (screenshot={screenshot is not null}, template={NullIfBlank(config.AnkiTemplateId) ?? "host default"}).", DiagLevel.Info, op);
        try
        {
            var decision = route == "offline"
                ? await offlineAnki!.SubmitAsync(request, screenshot).ConfigureAwait(false)
                : ParseDecision(await Link.RequestAsync(AnkiTarget, "hd_anki_submit", HachidoriPayloads.Submit(request, screenshot)).ConfigureAwait(false));
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("anki.submit", elapsed, ok: decision.Error is null);
            DiagnosticLog.Write("anki", $"Submit finished: state={decision.State}, notes={decision.NoteIds.Length}, error={decision.Error ?? "none"}",
                decision.Error is null ? DiagLevel.Info : DiagLevel.Warn, op, Math.Round(elapsed, 1));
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
        var effectiveTemplateId = NullIfBlank(templateId) ?? NullIfBlank(config.AnkiTemplateId);
        if (UseOfflineAnki)
        {
            await offlineAnki!.BrowseAsync(noteIds, expression, effectiveTemplateId).ConfigureAwait(false);
            return;
        }
        var request = new JsonObject
        {
            ["noteIds"] = new JsonArray(noteIds.Select(id => (JsonNode?)id).ToArray()),
            ["expression"] = expression,
            ["configKey"] = configKey,
        };
        if (effectiveTemplateId is not null)
            request["templateId"] = effectiveTemplateId;
        await Link.RequestAsync(AnkiTarget, "hd_anki_browse", new JsonObject { ["request"] = request }).ConfigureAwait(false);
    }

    private static AnkiDecision ParseDecision(JsonNode? reply)
    {
        var ids = new List<long>();
        if (reply?["noteIds"] is JsonArray noteIds)
            ids.AddRange(noteIds.Select(n => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0).Where(l => l != 0));
        if (reply?["noteId"] is JsonValue single && single.TryGetValue<long>(out var noteId))
            ids.Add(noteId);
        DiagnosticLog.Write("anki", $"state={reply?["state"]}, canAdd={reply?["canAdd"]}, error={reply?["error"]}");
        return new AnkiDecision
        {
            State = reply?["state"]?.ToString() ?? string.Empty,
            CanAdd = reply?["canAdd"] is JsonValue c && c.TryGetValue<bool>(out var can) && can,
            Error = reply?["error"]?.ToString(),
            NoteIds = ids.ToArray(),
            ClientSpeech = reply?["clientSpeech"]?.DeepClone(),
            Screenshot = reply?["screenshot"] is JsonValue shot && shot.TryGetValue<bool>(out var wants) && wants,
        };
    }

    // ------------------------------------------------------------------- audio

    /// <summary>Pronunciation audio: Hachidori's sources through the relay, or fetched directly offline.</summary>
    public Task<byte[]?> GetAudioAsync(string expression, string reading)
    {
        var limit = Math.Clamp(config.AudioCacheSize, 0, 256);
        if (limit <= 0)
            return FetchAudioAsync(expression, reading);
        var key = $"{expression}\u0001{reading}";
        if (audioCache.TryGet(key, out var existing, static t => !t.IsFaulted && !t.IsCanceled && !(t.IsCompletedSuccessfully && t.Result is null)))
            return existing;
        var task = FetchAudioAsync(expression, reading);
        audioCache.Set(key, task, limit);
        return task;
    }

    private async Task<byte[]?> FetchAudioAsync(string expression, string reading)
    {
        var backend = Backend;
        var started = DiagnosticLog.Now();
        try
        {
            var data = await backend.AudioAsync(expression, reading).ConfigureAwait(false);
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("audio.pronunciation", elapsed, ok: true, bytes: data?.Length ?? 0);
            DiagnosticLog.Write("audio", $"Audio sources resolved; backend={backend.Name}, returnedBytes={data?.Length ?? 0}", ms: Math.Round(elapsed, 1), level: DiagLevel.Info);
            return data;
        }
        catch
        {
            PerfTelemetry.RecordOp("audio.pronunciation", PerfTelemetry.ElapsedMs(started), ok: false);
            throw;
        }
    }

    public void Dispose()
    {
        Link.SnapshotChanged -= OnSnapshotChanged;
        Link.ConnectionChanged -= OnConnectionChanged;
        if (local is not null)
            local.Changed -= ClearCache;
        offlineAnki?.Dispose();
        Link.Dispose();
        http.Dispose();
    }
}

/// <summary>Where a scan came from: the game line it belongs to, for Anki's {sentence} and friends.</summary>
public sealed record ScanContext(string Sentence, int MatchOffset, string DocumentTitle, long? LineId = null);
