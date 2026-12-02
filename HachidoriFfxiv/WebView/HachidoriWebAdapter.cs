using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.WebView;

/// <summary>
/// Connects <see cref="HachidoriWebBridge"/> to the live/offline <see cref="HachidoriService"/>,
/// <see cref="MediaMiner"/>, <see cref="StatsTracker"/> and <see cref="Configuration"/>.
/// </summary>
public sealed class HachidoriWebAdapter : IHachidoriWebBackend, IDisposable
{
    private readonly Configuration config;
    private readonly HachidoriService service;
    private readonly Offline.OfflineMode? offline;
    private readonly Func<MediaMiner?> getMedia;
    private readonly Func<StatsTracker?> getStats;
    private readonly Func<bool> npcAvailable;
    private readonly object offlineCacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, JsonObject Value)>> offlineLookupMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, JsonObject Value)> offlineLookupOrder = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, JsonObject Value)>> offlineSegmentMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, JsonObject Value)> offlineSegmentOrder = new();
    private long offlineCacheGeneration = -1;

    public HachidoriWebAdapter(
        Configuration config,
        HachidoriService service,
        Offline.OfflineMode? offline,
        Func<MediaMiner?> getMedia,
        Func<StatsTracker?> getStats,
        Func<bool> npcAvailable)
    {
        this.config = config;
        this.service = service;
        this.offline = offline;
        this.getMedia = getMedia;
        this.getStats = getStats;
        this.npcAvailable = npcAvailable;
        service.CacheCleared += ClearOfflineCache;
    }

    public void ClearOfflineCache()
    {
        lock (offlineCacheGate)
        {
            offlineLookupMap.Clear();
            offlineLookupOrder.Clear();
            offlineSegmentMap.Clear();
            offlineSegmentOrder.Clear();
            offlineCacheGeneration = -1;
        }
    }

    public void TrimCaches()
    {
        var lookupCap = Math.Clamp(config.LookupCacheSize, 0, 2048);
        var segmentCap = Math.Clamp(config.SegmentCacheSize, 0, 512);
        lock (offlineCacheGate)
        {
            TrimLruLocked(offlineLookupMap, offlineLookupOrder, lookupCap);
            TrimLruLocked(offlineSegmentMap, offlineSegmentOrder, segmentCap);
        }
    }

    private static void TrimLruLocked(
        Dictionary<string, LinkedListNode<(string Key, JsonObject Value)>> map,
        LinkedList<(string Key, JsonObject Value)> order,
        int cap)
    {
        if (cap <= 0)
        {
            map.Clear();
            order.Clear();
            return;
        }
        while (map.Count > cap && order.Last is { } tail)
        {
            order.RemoveLast();
            map.Remove(tail.Value.Key);
        }
    }

    private JsonObject? TryGetOfflineCached(bool isSegment, long generation, string key)
    {
        lock (offlineCacheGate)
        {
            if (offlineCacheGeneration != generation)
            {
                offlineLookupMap.Clear();
                offlineLookupOrder.Clear();
                offlineSegmentMap.Clear();
                offlineSegmentOrder.Clear();
                offlineCacheGeneration = generation;
                return null;
            }
            var map = isSegment ? offlineSegmentMap : offlineLookupMap;
            var order = isSegment ? offlineSegmentOrder : offlineLookupOrder;
            if (!map.TryGetValue(key, out var node))
                return null;
            if (node != order.First)
            {
                order.Remove(node);
                order.AddFirst(node);
            }
            return (JsonObject)node.Value.Value.DeepClone();
        }
    }

    private void PutOfflineCached(bool isSegment, long generation, string key, JsonObject value, int cap)
    {
        if (cap <= 0)
            return;
        var stored = (JsonObject)value.DeepClone();
        lock (offlineCacheGate)
        {
            if (offlineCacheGeneration != generation)
            {
                offlineLookupMap.Clear();
                offlineLookupOrder.Clear();
                offlineSegmentMap.Clear();
                offlineSegmentOrder.Clear();
                offlineCacheGeneration = generation;
            }
            var map = isSegment ? offlineSegmentMap : offlineLookupMap;
            var order = isSegment ? offlineSegmentOrder : offlineLookupOrder;
            if (map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, stored);
                if (existing != order.First)
                {
                    order.Remove(existing);
                    order.AddFirst(existing);
                }
            }
            else
            {
                map[key] = order.AddFirst((key, stored));
            }
            TrimLruLocked(map, order, cap);
        }
    }

    public static WebBridgeOptions OptionsFrom(Configuration c) => new()
    {
        PopupWidth = c.PopupWidth,
        PopupMaxHeight = c.PopupMaxHeight,
        PopupFontSize = c.PopupFontSize,
        PopupBackgroundAlpha = c.PopupBackgroundAlpha,
        HideDelaySeconds = c.HideDelaySeconds,
        AutoHideRootPopup = c.AutoHideRootPopup,
        MaxPopupDepth = c.MaxPopupDepth,
        ScanOnlyJapanese = c.ScanOnlyJapanese,
        UsePersonalDictionary = c.UsePersonalDictionary,
        ShowLookupCounts = c.ShowLookupCounts,
        HonourDefinitionBlur = c.HonourDefinitionBlur,
        AutoPlayAudio = c.AutoPlayAudio,
        AudioVolume = c.AudioVolume,
        FollowHachidoriOpacity = c.FollowHachidoriOpacity,
        ApplyHachidoriCustomCss = c.ApplyHachidoriCustomCss,
        HachidoriThemeOverride = c.HachidoriThemeOverride,
        HachidoriVariantOverride = c.HachidoriVariantOverride,
        ExtraPopupCss = c.ExtraPopupCss,
        AnkiTemplateId = c.AnkiTemplateId,
        CaptureScreenshot = c.CaptureScreenshot,
    };

    public JsonObject Snapshot
    {
        get
        {
            if (service.UsingOffline && offline is not null)
                return offline.EffectiveSnapshot;
            if (!service.UseOfflineAnki || offline is null)
                return service.Snapshot;
            // Linked to live Hachidori while PreferStandalone is enabled: keep live themes, CSS, audio & dicts,
            // and only overlay the standalone Anki template configuration.
            var merged = (JsonObject)service.Snapshot.DeepClone();
            var offAnki = offline.EffectiveSnapshot["options"]?["anki"]?.DeepClone();
            if (offAnki is not null)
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
        getMedia() is { AttachesMedia: true } media
            ? await media.AttachAsync(noteId, sentence, screenshotFilename, lineId).ConfigureAwait(false)
            : null;

    public void RecordLookup(JsonObject lookupReply)
    {
        if (getStats() is not { } stats) return;
        try
        {
            if (lookupReply["results"] is JsonArray { Count: > 0 } results && results[0] is JsonObject first)
                stats.RecordLookup(LookupResult.Parse((JsonObject)first.DeepClone()));
        }
        catch { /* stats must never break lookups */ }
    }

    public void RecordMinedCard(long noteId, JsonObject miningRequest, string sentence, bool hasScreenshot)
    {
        var parsed = LookupResult.Parse((JsonObject)miningRequest.DeepClone());
        var expr = parsed.Term.Expression.Length > 0 ? parsed.Term.Expression : parsed.Matched;
        DalamudServices.NotifyAnkiCardCreated(config.NotifyOnAnkiMine, expr, parsed.Term.Reading);
        if (getStats() is not { } stats) return;
        var media = getMedia();
        var hasAudio = media is not null && (config.RecordVoiceLines || media.Tts.Enabled);
        var hasAnimation = media is not null && config.CaptureGif;
        var hasTranslation = media is not null && config.TranslationEnabled;
        stats.RecordMinedCard(noteId, parsed, sentence, string.Empty,
            hasScreenshot, hasAudio, hasAnimation, hasTranslation);
    }

    public async Task<JsonObject> SubmitAnkiAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct)
    {
        var prepared = (JsonObject)request.DeepClone();
        if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId) && string.IsNullOrEmpty(prepared["templateId"]?.ToString()))
            prepared["templateId"] = config.AnkiTemplateId;

        if (service.UseOfflineAnki)
        {
            var decision = await service.AnkiSubmitAsync(prepared, screenshot).ConfigureAwait(false);
            return DecisionToJson(decision);
        }

        var envelope = HachidoriPayloads.Submit(prepared, screenshot);
        var raw = await service.Link.RequestAsync("hachidori-anki", "hd_anki_submit", envelope, ct).ConfigureAwait(false);
        return raw as JsonObject ?? new JsonObject { ["ok"] = true };
    }

    public async Task<JsonObject[]> PreflightAnkiBatchAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct)
    {
        if (requests.Count == 0)
            return [];

        var prepared = new List<JsonObject>(requests.Count);
        foreach (var req in requests)
        {
            var copy = (JsonObject)req.DeepClone();
            if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId) && string.IsNullOrEmpty(copy["templateId"]?.ToString()))
                copy["templateId"] = config.AnkiTemplateId;
            prepared.Add(copy);
        }

        var decisions = await service.AnkiPreflightManyAsync(prepared, ct).ConfigureAwait(false);
        return decisions.Select(DecisionToJson).ToArray();
    }

    public Task<JsonObject> SendRuntimeMessageAsync(string target, string type, JsonObject message, CancellationToken ct) =>
        service.UsingOffline || (target == "hachidori-anki" && service.UseOfflineAnki)
            ? HandleOfflineAsync(target, type, message, ct)
            : HandleLiveAsync(target, type, message, ct);

    private async Task<JsonObject> HandleLiveAsync(string target, string type, JsonObject message, CancellationToken ct)
    {
        if (!HachidoriWebBridge.IsAllowedRpc(target, type))
            return new JsonObject { ["ok"] = false, ["error"] = $"Unsupported WebView RPC: {target}/{type}" };

        var payload = (JsonObject)message.DeepClone();
        payload.Remove("target");
        payload.Remove("type");
        payload.Remove("requestId");

        if (target == "hachidori-anki")
        {
            if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId))
            {
                if (type == "hd_anki_status" && string.IsNullOrEmpty(payload["templateId"]?.ToString()))
                    payload["templateId"] = config.AnkiTemplateId;
                if (payload["request"] is JsonObject req && string.IsNullOrEmpty(req["templateId"]?.ToString()))
                    req["templateId"] = config.AnkiTemplateId;
            }

            // Hachidori's hd_anki_view only returns a cached duplicate when duplicateBehavior == "prevent".
            // Short-circuiting other modes avoids N sequential WebSocket round trips on every popup open.
            if (type == "hd_anki_view")
            {
                var tid = payload["request"]?["templateId"]?.ToString();
                var behavior = service.TemplateDuplicateBehavior(tid);
                if (behavior.Length > 0 && !string.Equals(behavior, "prevent", StringComparison.Ordinal))
                {
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["state"] = "unknown",
                        ["canAdd"] = false,
                        ["noteIds"] = new JsonArray(),
                        ["cached"] = false,
                    };
                }
            }

            if (type == "hd_anki_preflight" && payload["request"] is JsonObject singleReq)
            {
                var decision = await service.AnkiPreflightAsync(singleReq, ct).ConfigureAwait(false);
                return DecisionToJson(decision);
            }
        }

        var raw = await service.Link.RequestAsync(target, type, payload, ct).ConfigureAwait(false);
        return raw as JsonObject ?? new JsonObject { ["ok"] = true };
    }

    private async Task<JsonObject> HandleOfflineAsync(string target, string type, JsonObject message, CancellationToken ct)
    {
        if (target == "hoshidicts-offscreen")
        {
            return type switch
            {
                "hd_lookup" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    var cap = Math.Clamp(config.LookupCacheSize, 0, 2048);
                    if (cap <= 0)
                        return loaded.Lookup(message);
                    var key = $"l\u0001{message["text"]}\u0001{message["maxResults"]}\u0001{message["scanLength"]}\u0001{message["options"]?.ToJsonString()}";
                    if (TryGetOfflineCached(isSegment: false, loaded.Generation, key) is { } cached)
                        return cached;
                    var fresh = loaded.Lookup(message);
                    PutOfflineCached(isSegment: false, loaded.Generation, key, fresh, cap);
                    return fresh;
                }, ct).ConfigureAwait(false),
                "hd_kanji" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    var cap = Math.Clamp(config.LookupCacheSize, 0, 2048);
                    if (cap <= 0)
                        return loaded.Kanji(message);
                    var key = $"k\u0001{message["character"]}";
                    if (TryGetOfflineCached(isSegment: false, loaded.Generation, key) is { } cached)
                        return cached;
                    var fresh = loaded.Kanji(message);
                    PutOfflineCached(isSegment: false, loaded.Generation, key, fresh, cap);
                    return fresh;
                }, ct).ConfigureAwait(false),
                "hd_segment" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    var cap = Math.Clamp(config.SegmentCacheSize, 0, 512);
                    if (cap <= 0)
                        return loaded.Segment(message);
                    var key = $"s\u0001{message["scanLength"]}\u0001{message["options"]?.ToJsonString()}\u0001{message["chunks"]?.ToJsonString()}";
                    if (TryGetOfflineCached(isSegment: true, loaded.Generation, key) is { } cached)
                        return cached;
                    var fresh = loaded.Segment(message);
                    PutOfflineCached(isSegment: true, loaded.Generation, key, fresh, cap);
                    return fresh;
                }, ct).ConfigureAwait(false),
                "hd_styles" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["generation"] = loaded.Generation,
                        ["styles"] = new JsonArray(loaded.Styles().Select(s => (JsonNode)new JsonObject
                        {
                            ["dictionary"] = s.Dictionary,
                            ["styles"] = s.Styles,
                        }).ToArray()),
                    };
                }, ct).ConfigureAwait(false),
                "hd_media" => await Task.Run(() =>
                {
                    var dict = message["dictionary"]?.ToString() ?? string.Empty;
                    var path = message["path"]?.ToString() ?? string.Empty;
                    var bytes = offline!.Loaded().Media(dict, path);
                    if (bytes is null || bytes.Length == 0)
                        return new JsonObject { ["ok"] = false, ["error"] = "Media not found." };
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["dataUrl"] = $"data:{GuessMimeType(path)};base64,{Convert.ToBase64String(bytes)}",
                    };
                }, ct).ConfigureAwait(false),
                "hd_status" => await Task.Run(() =>
                {
                    var loaded = offline!.Loaded();
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["generation"] = loaded.Generation,
                        ["dictionaryCount"] = loaded.DictionaryCount,
                    };
                }, ct).ConfigureAwait(false),
                _ => new JsonObject { ["ok"] = false, ["error"] = $"{type} requires a live Hachidori connection." },
            };
        }

        if (target == "hoshidicts-worker")
        {
            if (type is "hd_lookup_stats_read" or "hd_lookup_stats_record")
            {
                var term = message["term"]?.ToString() ?? string.Empty;
                var reading = message["reading"]?.ToString() ?? string.Empty;
                var count = await service.LookupStatsAsync(term, reading, type == "hd_lookup_stats_record").ConfigureAwait(false);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["descriptor"] = new JsonObject { ["generation"] = null, ["revision"] = 0 },
                    ["statistics"] = count is { } c
                        ? new JsonObject { ["term"] = term, ["reading"] = reading, ["lookupCount"] = c }
                        : null,
                };
            }
            return new JsonObject { ["ok"] = false, ["error"] = $"{type} requires a live Hachidori connection." };
        }

        if (target == "hachidori-anki")
        {
            switch (type)
            {
                case "hd_anki_status":
                {
                    var templateId = message["templateId"]?.ToString();
                    var status = await service.AnkiStatusAsync(templateId).ConfigureAwait(false);
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["available"] = status.Available,
                        ["configKey"] = status.ConfigKey,
                        ["error"] = status.Error,
                    };
                }
                case "hd_anki_preflight":
                {
                    var req = message["request"] is JsonObject src ? (JsonObject)src.DeepClone() : new JsonObject();
                    if (!string.IsNullOrWhiteSpace(config.AnkiTemplateId) && string.IsNullOrEmpty(req["templateId"]?.ToString()))
                        req["templateId"] = config.AnkiTemplateId;
                    return DecisionToJson(await service.AnkiPreflightAsync(req).ConfigureAwait(false));
                }
                case "hd_anki_view":
                    return new JsonObject { ["ok"] = true, ["state"] = "unknown", ["noteIds"] = new JsonArray() };
                case "hd_anki_maturity":
                    return new JsonObject { ["ok"] = true, ["mature"] = false };
                case "hd_anki_word_status":
                    return new JsonObject { ["ok"] = true, ["statuses"] = new JsonObject() };
                case "hd_anki_browse":
                {
                    var req = message["request"] as JsonObject;
                    var ids = (req?["noteIds"] as JsonArray ?? [])
                        .Select(n => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0)
                        .Where(l => l > 0)
                        .ToArray();
                    await service.AnkiBrowseAsync(
                        ids,
                        req?["expression"]?.ToString() ?? string.Empty,
                        req?["configKey"]?.ToString(),
                        req?["templateId"]?.ToString()).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["opened"] = true };
                }
                default:
                    return new JsonObject { ["ok"] = false, ["error"] = $"{type} is unavailable offline." };
            }
        }

        return new JsonObject { ["ok"] = false, ["error"] = $"Unsupported offline request: {target}/{type}" };
    }

    private static JsonObject DecisionToJson(AnkiDecision decision)
    {
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["state"] = decision.State,
            ["canAdd"] = decision.CanAdd,
            ["screenshot"] = decision.Screenshot,
            ["noteIds"] = new JsonArray(decision.NoteIds.Select(id => (JsonNode?)id).ToArray()),
            ["warnings"] = new JsonArray(decision.Warnings.Select(w => (JsonNode?)w).ToArray()),
        };
        if (decision.NoteIds.Length > 0)
            obj["noteId"] = decision.NoteIds[0];
        if (!string.IsNullOrEmpty(decision.Error))
            obj["error"] = decision.Error;
        if (decision.ClientSpeech is not null)
            obj["clientSpeech"] = decision.ClientSpeech.DeepClone();
        return obj;
    }

    private static string GuessMimeType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".avif" => "image/avif",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            _ => "application/octet-stream",
        };

    public void Dispose()
    {
        service.CacheCleared -= ClearOfflineCache;
        ClearOfflineCache();
    }
}
