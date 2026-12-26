using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.WebView;

/// <summary>Connects <see cref="HachidoriWebBridge"/> to live/offline <see cref="HachidoriService"/>, media, stats, and config.</summary>
public sealed class HachidoriWebAdapter : IHachidoriWebBackend, IDisposable
{
    private readonly Configuration config;
    private readonly HachidoriService service;
    private readonly Offline.OfflineMode? offline;
    private readonly Func<MediaMiner?> getMedia;
    private readonly Func<StatsTracker?> getStats;
    private readonly Func<bool> npcAvailable;
    private readonly LruCache<string, JsonObject> offlineSegment;
    private long offlineGeneration = -1;

    public HachidoriWebAdapter(
        Configuration config, HachidoriService service, Offline.OfflineMode? offline,
        Func<MediaMiner?> getMedia, Func<StatsTracker?> getStats, Func<bool> npcAvailable)
    {
        (this.config, this.service, this.offline, this.getMedia, this.getStats, this.npcAvailable) =
            (config, service, offline, getMedia, getStats, npcAvailable);
        offlineSegment = new(() => Math.Clamp(config.SegmentCacheSize, 0, 512), StringComparer.Ordinal);
        service.CacheCleared += ClearOfflineCache;
    }

    public void ClearOfflineCache()
    {
        offlineSegment.Clear();
        Interlocked.Exchange(ref offlineGeneration, -1);
    }

    public void TrimCaches() => offlineSegment.Trim();

    public static WebBridgeOptions OptionsFrom(Configuration c) => new()
    {
        PopupWidth = c.PopupWidth, PopupMaxHeight = c.PopupMaxHeight, PopupFontSize = c.PopupFontSize,
        PopupBackgroundAlpha = c.PopupBackgroundAlpha, HideDelaySeconds = c.HideDelaySeconds, AutoHideRootPopup = c.AutoHideRootPopup,
        MaxPopupDepth = c.MaxPopupDepth, ScanOnlyJapanese = c.ScanOnlyJapanese, UsePersonalDictionary = c.UsePersonalDictionary,
        ShowLookupCounts = c.ShowLookupCounts, HonourDefinitionBlur = c.HonourDefinitionBlur, AutoPlayAudio = c.AutoPlayAudio,
        AudioVolume = c.AudioVolume, FollowHachidoriOpacity = c.FollowHachidoriOpacity, ApplyHachidoriCustomCss = c.ApplyHachidoriCustomCss,
        HachidoriThemeOverride = c.HachidoriThemeOverride, HachidoriVariantOverride = c.HachidoriVariantOverride,
        ExtraPopupCss = c.ExtraPopupCss, AnkiTemplateId = c.AnkiTemplateId, CaptureScreenshot = c.CaptureScreenshot,
    };

    public JsonObject Snapshot
    {
        get
        {
            if (service.UsingOffline && offline is not null) return offline.EffectiveSnapshot;
            if (!service.UseOfflineAnki || offline is null) return service.Snapshot;
            var merged = (JsonObject)service.Snapshot.DeepClone();
            if (offline.EffectiveSnapshot["options"]?["anki"]?.DeepClone() is { } offAnki)
            {
                var opts = merged["options"] as JsonObject ?? new JsonObject();
                opts["anki"] = offAnki;
                merged["options"] = opts;
            }
            return merged;
        }
    }

    public bool CanCaptureScreenshot => getMedia() is not null;
    public bool CanAttachMedia => getMedia() is { AttachesMedia: true };
    public bool NpcPicturesAvailable => npcAvailable();

    public Task<ScreenshotMedia?> CaptureScreenshotAsync(long? lineId, string? sentence, CancellationToken ct) =>
        getMedia() is { } media ? media.ScreenshotAsync(lineId, sentence) : Task.FromResult<ScreenshotMedia?>(null);

    public async Task<string?> AttachPostMineMediaAsync(long noteId, string sentence, string? screenshotFilename, long? lineId, CancellationToken ct) =>
        getMedia() is { AttachesMedia: true } media ? await media.AttachAsync(noteId, sentence, screenshotFilename, lineId).ConfigureAwait(false) : null;

    public void RecordLookup(JsonObject lookupReply)
    {
        if (getStats() is not { } stats) return;
        try
        {
            if (lookupReply["results"] is JsonArray { Count: > 0 } results && results[0] is JsonObject first)
            {
                var firstClone = (JsonObject)first.DeepClone();
                _ = Task.Run(() =>
                {
                    try { stats.RecordLookup(LookupResult.Parse(firstClone)); }
                    catch { }
                });
            }
        }
        catch { }
    }

    public void RecordMinedCard(long noteId, JsonObject miningRequest, string sentence, bool hasScreenshot)
    {
        var parsed = LookupResult.Parse((JsonObject)miningRequest.DeepClone());
        var expr = parsed.Term.Expression.Length > 0 ? parsed.Term.Expression : parsed.Matched;
        service.NotifyWordMined(expr, parsed.Term.Reading);
        DalamudServices.NotifyAnkiCardCreated(config.NotifyOnAnkiMine, expr, parsed.Term.Reading);
        if (getStats() is not { } stats) return;
        var media = getMedia();
        stats.RecordMinedCard(noteId, parsed, sentence, "", hasScreenshot,
            media is not null && (config.RecordVoiceLines || media.Tts.Enabled),
            media is not null && config.CaptureGif,
            media is not null && config.TranslationEnabled);
    }

    private void ApplyDefaultTemplateId(JsonObject obj)
    {
        if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId) && string.IsNullOrEmpty(obj["templateId"]?.ToString()))
            obj["templateId"] = config.AnkiTemplateId;
    }

    public async Task<JsonObject> SubmitAnkiAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct)
    {
        var prepared = (JsonObject)request.DeepClone();
        ApplyDefaultTemplateId(prepared);
        if (service.UseOfflineAnki)
            return DecisionJson(await service.AnkiSubmitAsync(prepared, screenshot).ConfigureAwait(false));
        var raw = await service.Link.RequestAsync("hachidori-anki", "hd_anki_submit", HachidoriPayloads.Submit(await service.ForHostAsync(prepared, ct).ConfigureAwait(false), screenshot), ct).ConfigureAwait(false);
        return raw as JsonObject ?? new JsonObject { ["ok"] = true };
    }

    public async Task<JsonObject[]> PreflightAnkiBatchAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct)
    {
        if (requests.Count == 0) return [];
        var prepared = requests.Select(r => { var c = (JsonObject)r.DeepClone(); ApplyDefaultTemplateId(c); return c; }).ToList();
        return (await service.AnkiPreflightManyAsync(prepared, ct).ConfigureAwait(false)).Select(DecisionJson).ToArray();
    }

    public Task<JsonObject> SendRuntimeMessageAsync(string target, string type, JsonObject message, CancellationToken ct) =>
        service.UsingOffline || (target == "hachidori-anki" && service.UseOfflineAnki) ? HandleOfflineAsync(target, type, message, ct)
            : target == LiveBackend.EngineTarget && offline is not null && ReadsLocally(type, message) ? HandleLocalReadAsync(type, message, ct)
            : HandleLiveAsync(target, type, message, ct);

    /// <summary>Pictures follow the lookup that named them; other reads use the local copy while it matches the linked host.</summary>
    private bool ReadsLocally(string type, JsonObject message) => type switch
    {
        "hd_media" => DictionaryGeneration.IsLocal(JsonUtil.Long(message["generation"])),
        "hd_lookup" or "hd_kanji" or "hd_segment" or "hd_styles" => message["language"] is null && JsonUtil.Str(message["profileId"]) is "" or "ja" && service.ReadsLocally,
        _ => false,
    };

    private async Task<JsonObject> HandleLocalReadAsync(string type, JsonObject message, CancellationToken ct)
    {
        try { return await HandleOfflineAsync(LiveBackend.EngineTarget, type, message, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            service.DistrustLocal(ex);
            return await HandleLiveAsync(LiveBackend.EngineTarget, type, message, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> HandleLiveAsync(string target, string type, JsonObject message, CancellationToken ct)
    {
        var payload = (JsonObject)message.DeepClone();
        payload.Remove("target"); payload.Remove("type"); payload.Remove("requestId");
        payload = await service.ForHostAsync(payload, ct).ConfigureAwait(false);

        if (target == "hachidori-anki")
        {
            if (type == "hd_anki_status") ApplyDefaultTemplateId(payload);
            if (payload["request"] is JsonObject req)
            {
                ApplyDefaultTemplateId(req);
                if (await service.ForHostAsync(req, ct).ConfigureAwait(false) is var stamped && !ReferenceEquals(stamped, req)) payload["request"] = stamped;
            }
            if (type == "hd_anki_view")
            {
                var behavior = service.TemplateDuplicateBehavior(payload["request"]?["templateId"]?.ToString());
                if (behavior.Length > 0 && !string.Equals(behavior, "prevent", StringComparison.Ordinal))
                    return new JsonObject { ["ok"] = true, ["state"] = "unknown", ["canAdd"] = false, ["noteIds"] = new JsonArray(), ["cached"] = false };
            }
            if (type == "hd_anki_preflight" && payload["request"] is JsonObject singleReq)
                return DecisionJson(await service.AnkiPreflightAsync(singleReq, ct).ConfigureAwait(false));
        }
        var reply = await service.Link.RequestAsync(target, type, payload, ct).ConfigureAwait(false) as JsonObject ?? new JsonObject { ["ok"] = true };
        // One popup shows one generation: results the local engine cannot give join the local ones around them.
        if (type == "hd_lookup_dictionary" && offline is not null && service.ReadsLocally) reply["generation"] = offline.Loaded().Generation;
        return reply;
    }

    /// <summary>Splits of a line are small and asked for again on every hover. A lookup is not kept: its reply is large and finding it again takes no longer than copying it.</summary>
    private Task<JsonObject> SegmentCachedAsync(string key, JsonObject message, CancellationToken ct) =>
        Task.Run(() =>
        {
            var loaded = offline!.Loaded();
            if (Interlocked.Read(ref offlineGeneration) != loaded.Generation)
            {
                offlineSegment.Clear();
                Interlocked.Exchange(ref offlineGeneration, loaded.Generation);
            }
            if (offlineSegment.TryGet(key, out var hit)) return (JsonObject)hit.DeepClone();
            var fresh = loaded.Segment(message);
            offlineSegment.Set(key, (JsonObject)fresh.DeepClone());
            return fresh;
        }, ct);

    private async Task<JsonObject> HandleOfflineAsync(string target, string type, JsonObject message, CancellationToken ct)
    {
        if (target == "hoshidicts-offscreen")
            return type switch
            {
                "hd_lookup" => await Task.Run(() => offline!.Loaded().Lookup(message), ct).ConfigureAwait(false),
                "hd_kanji" => await Task.Run(() => offline!.Loaded().Kanji(message), ct).ConfigureAwait(false),
                "hd_segment" => await SegmentCachedAsync($"{message["scanLength"]}\u0001{message["options"]?.ToJsonString()}\u0001{message["chunks"]?.ToJsonString()}", message, ct).ConfigureAwait(false),
                "hd_styles" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    return new JsonObject
                    {
                        ["ok"] = true, ["generation"] = loaded.Generation,
                        ["styles"] = new JsonArray(loaded.Styles().Select(s => (JsonNode)new JsonObject { ["dictionary"] = s.Dictionary, ["styles"] = s.Styles }).ToArray()),
                    };
                }, ct).ConfigureAwait(false),
                "hd_media" => await Task.Run(() =>
                {
                    var path = JsonUtil.Str(message["path"]);
                    var bytes = offline!.Loaded().Media(JsonUtil.Str(message["dictionary"]), path);
                    return bytes is { Length: > 0 }
                        ? new JsonObject { ["ok"] = true, ["dataUrl"] = $"data:{GuessMimeType(path)};base64,{Convert.ToBase64String(bytes)}" }
                        : new JsonObject { ["ok"] = false, ["error"] = "Media not found." };
                }, ct).ConfigureAwait(false),
                "hd_status" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    return new JsonObject { ["ok"] = true, ["generation"] = loaded.Generation, ["dictionaryCount"] = loaded.DictionaryCount };
                }, ct).ConfigureAwait(false),
                _ => new JsonObject { ["ok"] = false, ["error"] = $"{type} requires a live Hachidori connection." },
            };

        if (target == "hoshidicts-worker")
        {
            if (type is not ("hd_lookup_stats_read" or "hd_lookup_stats_record"))
                return new JsonObject { ["ok"] = false, ["error"] = $"{type} requires a live Hachidori connection." };
            string term = JsonUtil.Str(message["term"]), reading = JsonUtil.Str(message["reading"]);
            var count = await service.LookupStatsAsync(term, reading, type == "hd_lookup_stats_record").ConfigureAwait(false);
            return new JsonObject
            {
                ["ok"] = true, ["descriptor"] = new JsonObject { ["generation"] = null, ["revision"] = 0 },
                ["statistics"] = count is { } c ? new JsonObject { ["term"] = term, ["reading"] = reading, ["lookupCount"] = c } : null,
            };
        }

        if (target == "hachidori-anki")
            switch (type)
            {
                case "hd_anki_status":
                    var st = await service.AnkiStatusAsync(message["templateId"]?.ToString()).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["available"] = st.Available, ["configKey"] = st.ConfigKey, ["error"] = st.Error };
                case "hd_anki_preflight":
                    var req = message["request"] is JsonObject src ? (JsonObject)src.DeepClone() : new JsonObject();
                    ApplyDefaultTemplateId(req);
                    return DecisionJson(await service.AnkiPreflightAsync(req).ConfigureAwait(false));
                case "hd_anki_view": return new JsonObject { ["ok"] = true, ["state"] = "unknown", ["noteIds"] = new JsonArray() };
                case "hd_anki_maturity": return new JsonObject { ["ok"] = true, ["mature"] = false };
                case "hd_anki_word_status": return new JsonObject { ["ok"] = true, ["statuses"] = new JsonObject() };
                case "hd_anki_browse":
                    var br = message["request"] as JsonObject;
                    var ids = (br?["noteIds"] as JsonArray ?? []).Select(n => JsonUtil.Long(n)).Where(l => l > 0).ToArray();
                    await service.AnkiBrowseAsync(ids, JsonUtil.Str(br?["expression"]), br?["configKey"]?.ToString(), br?["templateId"]?.ToString()).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["opened"] = true };
                default: return new JsonObject { ["ok"] = false, ["error"] = $"{type} is unavailable offline." };
            }

        return new JsonObject { ["ok"] = false, ["error"] = $"Unsupported offline request: {target}/{type}" };
    }

    private static JsonObject DecisionJson(AnkiDecision d)
    {
        var obj = d.ToJson();
        obj["ok"] = true;
        obj["warnings"] ??= new JsonArray();
        return obj;
    }

    private static string GuessMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
        ".gif" => "image/gif", ".avif" => "image/avif", ".svg" => "image/svg+xml", ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    public void Dispose() { service.CacheCleared -= ClearOfflineCache; ClearOfflineCache(); }
}
