namespace HachidoriFfxiv.Hachidori;

/// <summary>Tells results of the local dictionary copy from the host's: each counts its own loads, and the host refuses a card made from another count.</summary>
public static class DictionaryGeneration
{
    public const long FirstLocal = 1_000_000_000;
    public static bool IsLocal(long generation) => generation >= FirstLocal;
}

/// <summary>Lookup backend contract implemented by <see cref="LiveBackend"/> and <see cref="IOfflineDictionaryBackend"/>.</summary>
public interface IDictionaryBackend
{
    string Name { get; }
    bool IsLive { get; }
    Task<LookupReply> LookupAsync(JsonObject message, CancellationToken ct = default);
    Task<LookupReply> KanjiAsync(string character, CancellationToken ct = default);
    Task<IReadOnlyList<WordSpan>> SegmentAsync(JsonObject message, string text, CancellationToken ct = default);
    Task<byte[]?> MediaAsync(string dictionary, string path, long generation, CancellationToken ct = default);
    Task<int?> LookupStatsAsync(string term, string reading, bool record, CancellationToken ct = default);
    Task<byte[]?> AudioAsync(string expression, string reading, CancellationToken ct = default);
}

public interface IOfflineDictionaryBackend : IDictionaryBackend
{
    bool Ready { get; }
    JsonObject? SavedSnapshot { get; }

    /// <summary>Whether this copy holds exactly the dictionaries the linked host has on, so either gives the same results.</summary>
    bool Mirrors(JsonObject liveSnapshot, string hostVersion);
    event Action? Changed;
    Task FlushLookupStatsAsync(IDictionaryBackend live, CancellationToken ct);
}

public interface IOfflineAnkiMiner : IDisposable
{
    void InvalidateCache();
    string DuplicateBehaviorFor(string? templateId);
    Task<AnkiStatus> StatusAsync(string? templateId, CancellationToken ct = default);
    Task<AnkiDecision[]> PreflightManyAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct = default);
    Task<AnkiDecision[]?> TryLivePreflightManyAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct = default);
    Task<AnkiDecision> SubmitAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct = default);
    Task BrowseAsync(long[] noteIds, string expression, string? templateId, CancellationToken ct = default);
}

/// <summary>The linked Hachidori host over the relay.</summary>
public sealed class LiveBackend(HachidoriLink link, HttpClient http, Func<string> apiBase) : IDictionaryBackend
{
    public const string EngineTarget = "hoshidicts-offscreen", WorkerTarget = "hoshidicts-worker";
    public string Name => "Hachidori (live)";
    public bool IsLive => true;

    /// <summary>A request built from the local copy, with the host's own current generation so the host accepts it.</summary>
    public async Task<JsonObject> ForHostAsync(JsonObject request, CancellationToken ct = default)
    {
        if (!DictionaryGeneration.IsLocal(JsonUtil.Long(request["generation"]))) return request;
        var copy = (JsonObject)request.DeepClone();
        copy["generation"] = await GenerationAsync(ct).ConfigureAwait(false);
        return copy;
    }

    /// <summary>The host's generation once its engine is ready. Chrome may have to start that engine again when nothing asked it for a while.</summary>
    private async Task<long> GenerationAsync(CancellationToken ct)
    {
        const int attempts = 24;
        for (var attempt = 1; ; attempt++)
        {
            var status = await link.RequestAsync(EngineTarget, "hd_status", null, ct).ConfigureAwait(false);
            var known = JsonUtil.TryDouble(status?["generation"], out var generation);
            if (known && (attempt >= attempts || (JsonUtil.Bool(status!["ready"], true) && !JsonUtil.Bool(status["loading"])))) return (long)generation;
            if (attempt >= attempts) throw new HachidoriException("The host did not report its dictionary generation.");
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    public async Task<LookupReply> LookupAsync(JsonObject message, CancellationToken ct = default) =>
        HachidoriPayloads.LookupReply(await link.RequestAsync(EngineTarget, "hd_lookup", message, ct).ConfigureAwait(false), LookupResult.Str(message["text"]));

    public async Task<LookupReply> KanjiAsync(string character, CancellationToken ct = default) =>
        HachidoriPayloads.KanjiReply(await link.RequestAsync(EngineTarget, "hd_kanji", HachidoriPayloads.Kanji(character), ct).ConfigureAwait(false), character);

    public async Task<IReadOnlyList<WordSpan>> SegmentAsync(JsonObject message, string text, CancellationToken ct = default) =>
        WordSpan.Parse(await link.RequestAsync(EngineTarget, "hd_segment", message, ct).ConfigureAwait(false), text);

    public async Task<byte[]?> MediaAsync(string dictionary, string path, long generation, CancellationToken ct = default) =>
        HachidoriPayloads.Media(await link.RequestAsync(EngineTarget, "hd_media", new() { ["dictionary"] = dictionary, ["path"] = path, ["generation"] = generation }, ct).ConfigureAwait(false));

    public async Task<int?> LookupStatsAsync(string term, string reading, bool record, CancellationToken ct = default)
    {
        var reply = await link.RequestAsync(WorkerTarget, record ? "hd_lookup_stats_record" : "hd_lookup_stats_read", new() { ["term"] = term, ["reading"] = reading }, ct).ConfigureAwait(false);
        return reply?["statistics"]?["lookupCount"] is JsonValue v && v.TryGetValue<int>(out var count) ? count : null;
    }

    public async Task<byte[]?> AudioAsync(string expression, string reading, CancellationToken ct = default)
    {
        var body = new JsonObject { ["text"] = expression, ["type"] = "term", ["markers"] = new JsonArray("audio"), ["maxEntries"] = 8, ["includeMedia"] = true };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync($"{apiBase()}ankiFields", content, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HachidoriException($"Audio unavailable ({(int)resp.StatusCode}).");
        var data = HachidoriPayloads.Audio(JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)), expression, reading);
        DiagnosticLog.Write("audio", $"Host audio sources resolved; returnedBytes={data?.Length ?? 0}");
        return data;
    }
}
