using System.Security.Cryptography;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;
using PlannedImage = HachidoriFfxiv.Anki.AnkiNoteRenderer.PlannedImage;

namespace HachidoriFfxiv.Anki;

/// <summary>Offline Anki mining + fast batched local-AnkiConnect preflight shared by offline and local-live modes.</summary>
public sealed partial class OfflineAnkiMiner : IOfflineAnkiMiner
{
    private const string ConfigChanged = "Anki configuration changed. Refresh this result before adding a note.";
    private static readonly TimeSpan ConfigCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly Dictionary<string, string> AudioExtensions = new()
    {
        ["audio/aac"] = "aac", ["audio/flac"] = "flac", ["audio/mp4"] = "m4a", ["audio/mpeg"] = "mp3", ["audio/ogg"] = "ogg",
        ["audio/wav"] = "wav", ["audio/webm"] = "webm", ["audio/x-wav"] = "wav", ["application/ogg"] = "ogg",
    };

    [GeneratedRegex(@"\{\{c", RegexOptions.IgnoreCase)] private static partial Regex ClozePattern();
    [GeneratedRegex("cannot create note because it is a duplicate", RegexOptions.IgnoreCase)] private static partial Regex DuplicateErrorRegex();
    [GeneratedRegex(@"[\\""]")] private static partial Regex DupeQuoteRegex();
    [GeneratedRegex(@"[\\""*_:]")] private static partial Regex AnkiSearchEscapeRegex();
    [GeneratedRegex("^[a-z0-9]+$")] private static partial Regex SimpleExtRegex();

    private readonly Func<JsonObject> snapshot;
    private readonly Func<LocalEngine?> engine;
    private readonly Func<bool> isUsingOffline;
    private readonly HttpClient http;
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly object ankiGate = new();
    private readonly ConcurrentDictionary<string, CachedConfig> configCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AnkiConnect> ankiClients = new(StringComparer.Ordinal);

    public OfflineAnkiMiner(Func<JsonObject> snapshot, Func<LocalEngine?> engine, HttpClient http, Func<bool>? isUsingOffline = null)
    {
        this.snapshot = snapshot; this.engine = engine; this.http = http;
        this.isUsingOffline = isUsingOffline ?? (() => true);
    }

    private JsonObject Options => snapshot()["options"] as JsonObject ?? new JsonObject();
    public void InvalidateCache() => configCache.Clear();
    public string DuplicateBehaviorFor(string? templateId) => TemplateConfig(templateId) is { } cfg ? JsonUtil.Str(cfg["duplicateBehavior"]) : "";

    private JsonObject? TemplateConfig(string? templateId)
    {
        var settings = EffectiveAnkiOptions(templateId);
        var templates = (settings?["templates"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var template = string.IsNullOrWhiteSpace(templateId) ? templates.FirstOrDefault()
            : templates.FirstOrDefault(t => JsonUtil.Str(t["id"]) == templateId)
              ?? (templateId == StandaloneDictionaries.StandaloneTemplateId ? templates.FirstOrDefault() : null);
        if (template is null) return null;
        var cfg = (JsonObject)template.DeepClone();
        cfg["url"] = JsonUtil.Str(settings?["url"]) is { Length: > 0 } u ? u : "http://127.0.0.1:8765";
        cfg["apiKey"] = JsonUtil.Str(settings?["apiKey"]);
        return cfg;
    }

    private JsonObject? EffectiveAnkiOptions(string? templateId = null)
    {
        var rootAnki = Options["anki"] as JsonObject;
        if (rootAnki?["templates"] is JsonArray rt)
        {
            var wantsSa = templateId == StandaloneDictionaries.StandaloneTemplateId
                || (string.IsNullOrWhiteSpace(templateId) && JsonUtil.Str(rt.OfType<JsonObject>().FirstOrDefault()?["id"]) == StandaloneDictionaries.StandaloneTemplateId);
            if (wantsSa && rt.OfType<JsonObject>().Any(t => JsonUtil.Str(t["id"]) == StandaloneDictionaries.StandaloneTemplateId)) return rootAnki;
        }
        if (Options["profiles"] is JsonArray { Count: > 0 } profiles)
        {
            var ja = profiles.OfType<JsonObject>().FirstOrDefault(p =>
                JsonUtil.Str(p["language"]).Equals("ja", StringComparison.OrdinalIgnoreCase) || JsonUtil.Str(p["id"]).Equals("ja", StringComparison.OrdinalIgnoreCase));
            if (ja?["options"]?["anki"] is JsonObject profAnki) return profAnki;
        }
        return rootAnki;
    }

    private AnkiConnect Anki(JsonObject config)
    {
        string url = JsonUtil.Str(config["url"]), key = JsonUtil.Str(config["apiKey"]), ep = url + "\n" + key;
        lock (ankiGate) return ankiClients.TryGetValue(ep, out var c) ? c : ankiClients[ep] = new AnkiConnect(() => url, () => key);
    }

    private sealed record Current(JsonObject Config, string ConfigKey, long? ModelId, List<string> Fields, Dictionary<string, FieldTemplate> Templates, List<string> Errors, bool WantsScreenshot);
    private sealed record CachedConfig(string ConfigKey, DateTime CachedAtUtc, Task<Current> Task);
    private sealed record Prepared(Current Current, JsonObject Note, string FirstField, List<PlannedImage> Images, AnkiConnect Anki);
    private sealed record Check(bool Duplicate, bool Addable, string? Error);
    private sealed record MediaFile(string Filename, string Data, string Type, string Kind, bool Required);
    private sealed record BatchEntry(int Index, JsonObject Request, JsonObject Note, string FirstFieldValue, bool AllowDuplicate);
    private sealed class LivePreflightFallbackException : Exception;

    private Task<Current> ConfigurationAsync(string? templateId, CancellationToken ct, bool requireOfflineLimits = true)
    {
        var config = TemplateConfig(templateId) ?? throw new InvalidOperationException("The selected Anki Template is no longer available.");
        var resolvedId = JsonUtil.Str(config["id"]) is { Length: > 0 } id ? id : templateId;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(new JsonObject { ["templateId"] = resolvedId, ["config"] = config.DeepClone() }.ToJsonString())));
        var cacheKey = $"{(requireOfflineLimits ? "off" : "live")}\u0001{resolvedId ?? ""}";
        var now = DateTime.UtcNow;
        if (configCache.TryGetValue(cacheKey, out var cached) && cached.ConfigKey == key && (now - cached.CachedAtUtc) < ConfigCacheTtl && !cached.Task.IsFaulted && !cached.Task.IsCanceled)
            return cached.Task.WaitAsync(ct);

        var task = DiscoverConfigurationAsync(config, key, requireOfflineLimits);
        var entry = new CachedConfig(key, now, task);
        configCache[cacheKey] = entry;
        _ = task.ContinueWith(t => { if (!t.IsCompletedSuccessfully || t.Result.Errors.Count > 0) configCache.TryRemove(new KeyValuePair<string, CachedConfig>(cacheKey, entry)); }, TaskScheduler.Default);
        return task.WaitAsync(ct);
    }

    private async Task<Current> DiscoverConfigurationAsync(JsonObject config, string key, bool requireOfflineLimits)
    {
        string model = JsonUtil.Str(config["model"]), deck = JsonUtil.Str(config["deck"]);
        if (model.Length == 0) return new Current(config, key, null, [], [], ["Choose an Anki note type in Hachidori's Anki settings."], false);

        var replies = await Anki(config).MultiAsync([("deckNames", null), ("modelNamesAndIds", null), ("modelFieldNames", new JsonObject { ["modelName"] = model })], readOnly: true, CancellationToken.None).ConfigureAwait(false);
        if (replies[0].Error is { } deckErr) throw new InvalidOperationException($"AnkiConnect deckNames: {deckErr}");
        if (replies[1].Error is { } modelErr) throw new InvalidOperationException($"AnkiConnect modelNamesAndIds: {modelErr}");

        static List<string> Names(JsonNode? r) => r is JsonArray a ? a.Select(JsonUtil.Str).ToList() : throw new InvalidOperationException("AnkiConnect returned an invalid list.");
        var decks = Names(replies[0].Result);
        var modelMap = replies[1].Result as JsonObject ?? throw new InvalidOperationException("AnkiConnect returned an invalid model map.");
        var hasModel = modelMap.ContainsKey(model);
        long? modelId = hasModel && JsonUtil.TryNumber(modelMap[model], out var idNum) && (long)idNum > 0 ? (long)idNum : null;
        var fields = hasModel ? (replies[2].Error is { } fe ? throw new InvalidOperationException($"AnkiConnect modelFieldNames: {fe}") : Names(replies[2].Result)) : [];

        var errors = new List<string>();
        if (!decks.Contains(deck)) errors.Add(deck.Length > 0 ? $"Anki has no deck named “{deck}”. Choose an available deck." : "Choose an available deck.");
        if (!hasModel) errors.Add($"Anki has no note type named “{model}”. Choose an available note type.");
        var (templates, tplErrors) = AnkiFields.Resolve(config, fields);
        errors.AddRange(tplErrors);
        if (fields.Count > 0)
        {
            var first = templates[fields[0]].Value;
            if (first.Trim().Length == 0) errors.Add($"Map the first field, “{fields[0]}”, of note type “{model}” before adding notes. Anki requires it.");
            if (AnkiFields.MarkerNames(first).Any(m => m is "screenshot" or "sentence-audio" or "gif")) errors.Add($"Captured media cannot be mapped to the first field, “{fields[0]}”.");
        }
        if (requireOfflineLimits)
        {
            const string suffix = " Open Chrome with Hachidori to mine with this Template.";
            var unsupported = templates.Values.SelectMany(t => AnkiFields.MarkerNames(t.Value)).Where(AnkiFields.UnsupportedOffline.Contains).Distinct().ToList();
            if (unsupported.Count > 0) errors.Add($"Offline mining cannot fill {string.Join(", ", unsupported.Select(m => $"{{{m}}}"))} yet.{suffix}");
            if (JsonUtil.Bool(Options["smallerAnkiCards"])) errors.Add($"Offline mining does not make Smaller Anki cards yet.{suffix}");
        }
        var wantsScreenshot = JsonUtil.Bool(config["captureScreenshot"]) && templates.Values.Any(t => AnkiFields.MarkerNames(t.Value).Any(m => m is "screenshot" or "gif"));
        return new Current(config, key, modelId, fields, templates, errors, wantsScreenshot);
    }

    public async Task<AnkiStatus> StatusAsync(string? templateId, CancellationToken ct = default)
    {
        try
        {
            var cur = await ConfigurationAsync(templateId, ct, true).ConfigureAwait(false);
            return new AnkiStatus(cur.Errors.Count == 0, cur.ConfigKey, cur.Errors.Count == 0 ? null : string.Join("\n", cur.Errors));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { return new AnkiStatus(false, null, ex.Message); }
    }

    private LocalEngine RequireEngine() => engine() ?? throw new InvalidOperationException("The offline dictionary engine is unavailable.");

    private void ValidateRequest(JsonObject request, Current current, bool liveMode, bool offlineLookup, LocalEngine? local)
    {
        if (!liveMode)
        {
            if (JsonUtil.Str(request["configKey"]) != current.ConfigKey) throw new InvalidOperationException(ConfigChanged);
            if (current.Errors.Count > 0) throw new InvalidOperationException(string.Join("\n", current.Errors));
            if (offlineLookup)
            {
                if (local is null) throw new InvalidOperationException("The offline dictionary engine is unavailable.");
                if (!JsonUtil.TryNumber(request["generation"], out var gen) || (long)gen != local.Generation)
                    throw new InvalidOperationException("The dictionaries changed since this lookup. Look up this result again before adding it.");
            }
        }
        if (JsonUtil.Str(request["term"]?["expression"]).Length == 0) throw new InvalidOperationException("Mining requires a current dictionary result.");
    }

    private static void RequireFirstFieldValue(Current current, JsonObject request, string firstField, string firstValue)
    {
        if (firstValue.Trim().Length > 0) return;
        var tpl = current.Templates[firstField].Value;
        throw new InvalidOperationException($"The first field of note type “{JsonUtil.Str(current.Config["model"])}”, “{firstField}”, is empty for this result"
            + (tpl.Length > 0 ? $": its template {tpl} produced nothing for “{JsonUtil.Str(request["term"]?["expression"])}”" : "") + ". Anki requires it.");
    }

    private static (bool DeckScoped, string DeckName) ResolveScopeDeck(JsonObject config)
    {
        var scope = JsonUtil.Str(config["duplicateScope"]);
        var deck = JsonUtil.Str(config["deck"]);
        if (scope == "deck-root" && deck.IndexOf("::", StringComparison.Ordinal) is > 0 and var sep) deck = deck[..sep];
        return (scope is "deck" or "deck-root", deck);
    }

    private static JsonObject BuildNote(JsonObject config, IReadOnlyDictionary<string, string> fields, bool allowDuplicate)
    {
        var (deckScoped, scopeDeck) = ResolveScopeDeck(config);
        return new JsonObject
        {
            ["deckName"] = JsonUtil.Str(config["deck"]), ["modelName"] = JsonUtil.Str(config["model"]),
            ["fields"] = new JsonObject(fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value))),
            ["options"] = new JsonObject
            {
                ["allowDuplicate"] = allowDuplicate || JsonUtil.Str(config["duplicateBehavior"]) == "new",
                ["duplicateScope"] = deckScoped ? "deck" : "collection",
                ["duplicateScopeOptions"] = new JsonObject { ["deckName"] = deckScoped ? scopeDeck : null, ["checkChildren"] = deckScoped, ["checkAllModels"] = false },
            },
            ["tags"] = new JsonArray((config["tags"] as JsonArray ?? []).Select(JsonUtil.Str).Distinct().Select(t => (JsonNode?)t).ToArray()),
        };
    }

    private static bool NeedsLocalEngine(IReadOnlyDictionary<string, FieldTemplate> templates) =>
        templates.Values.SelectMany(t => AnkiFields.MarkerNames(t.Value))
            .Any(m => AnkiFields.IsGlossaryMarker(m) || m is "sentence-furigana" or "sentence-furigana-plain");

    private Dictionary<string, string> RenderPreflightFields(JsonObject request, Current current, LocalEngine? local)
    {
        var firstField = current.Fields[0];
        var needed = current.Fields.Where(f => f == firstField || ClozePattern().IsMatch(current.Templates[f].Value))
            .ToDictionary(f => f, f => current.Templates[f], StringComparer.Ordinal);
        Dictionary<string, string> rendered;
        if (NeedsLocalEngine(needed))
        {
            if (local is null && isUsingOffline()) throw new InvalidOperationException("The offline dictionary engine is unavailable.");
            rendered = AnkiNoteRenderer.RenderFields(snapshot(), request, needed, "", local, []);
        }
        else rendered = AnkiFields.Build(request, needed, _ => "", "", null);
        return current.Fields.ToDictionary(f => f, f => rendered.GetValueOrDefault(f, ""), StringComparer.Ordinal);
    }

    private static async Task<Check[]> CheckManyAsync(AnkiConnect anki, IReadOnlyList<JsonObject> notes, bool allowDuplicate, CancellationToken ct)
    {
        if (notes.Count == 0) return [];
        var payload = new JsonArray(notes.Select(s => { var n = (JsonObject)s.DeepClone(); ((JsonObject)n["options"]!)["allowDuplicate"] = allowDuplicate; return (JsonNode)n; }).ToArray());
        return ParseChecks(await anki.InvokeAsync("canAddNotesWithErrorDetail", new JsonObject { ["notes"] = payload }, ct).ConfigureAwait(false), notes.Count);
    }

    private static Check[] ParseChecks(JsonNode? reply, int expectedCount)
    {
        if (reply is not JsonArray arr || arr.Count != expectedCount) throw new InvalidOperationException("AnkiConnect returned invalid duplicate check results.");
        var res = new Check[expectedCount];
        for (var i = 0; i < expectedCount; i++)
        {
            if (arr[i] is not JsonObject item) throw new InvalidOperationException("AnkiConnect returned invalid duplicate check results.");
            var err = JsonUtil.OptStr(item["error"]);
            res[i] = new Check(IsDuplicateError(err), JsonUtil.Bool(item["canAdd"]) && err is null, err);
        }
        return res;
    }

    private static bool IsDuplicateError(string? error) => error is not null && DuplicateErrorRegex().IsMatch(error);

    private static string BuildDuplicateQuery(long modelId, string firstFieldValue, JsonObject config)
    {
        var dupe = $"\"dupe:{modelId},{DupeQuoteRegex().Replace(firstFieldValue, m => "\\" + m.Value)}\"";
        var (deckScoped, deckName) = ResolveScopeDeck(config);
        return deckScoped ? $"{dupe} \"deck:{AnkiSearchEscapeRegex().Replace(deckName, m => "\\" + m.Value)}\"" : dupe;
    }

    private static long[] ParseNoteIds(JsonNode? reply) => (reply as JsonArray ?? []).Select(n => (long)JsonUtil.Number(n, 0)).Where(id => id > 0).Distinct().ToArray();

    private static async Task<long[]> DuplicateNotesAsync(Prepared prepared, CancellationToken ct)
    {
        long? modelId = prepared.Current.ModelId;
        if (modelId is null)
        {
            var models = await prepared.Anki.InvokeAsync("modelNamesAndIds", null, ct).ConfigureAwait(false);
            if (!JsonUtil.TryNumber(models?[JsonUtil.Str(prepared.Current.Config["model"])], out var parsed) || (long)parsed <= 0) return [];
            modelId = (long)parsed;
        }
        var query = BuildDuplicateQuery(modelId.Value, JsonUtil.Str(prepared.Note["fields"]?[prepared.FirstField]), prepared.Current.Config);
        return ParseNoteIds(await prepared.Anki.InvokeAsync("findNotes", new JsonObject { ["query"] = query }, ct).ConfigureAwait(false));
    }

    public Task<AnkiDecision[]> PreflightManyAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct = default) => PreflightManyCoreAsync(requests, false, ct);

    public async Task<AnkiDecision[]?> TryLivePreflightManyAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0) return [];
        if (Options["profiles"] is JsonArray { Count: > 0 }) return null;
        try { return await PreflightManyCoreAsync(requests, true, ct).ConfigureAwait(false); }
        catch (LivePreflightFallbackException) { return null; }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException && !ct.IsCancellationRequested)
        {
            DiagnosticLog.Write("anki", $"Direct local preflight fallback to live host: {ex.Message}");
            return null;
        }
    }

    private async Task<AnkiDecision[]> PreflightManyCoreAsync(IReadOnlyList<JsonObject> requests, bool liveMode, CancellationToken ct)
    {
        if (requests.Count == 0) return [];
        var decisions = new AnkiDecision[requests.Count];
        foreach (var group in requests.Select((r, i) => (Index: i, Request: r)).GroupBy(x => JsonUtil.Str(x.Request["templateId"])))
        {
            Current current;
            try { current = await ConfigurationAsync(group.Key.Length > 0 ? group.Key : null, ct, !liveMode).ConfigureAwait(false); }
            catch (Exception ex) when (!liveMode && (ex is InvalidOperationException or HttpRequestException))
            {
                foreach (var (idx, _) in group) decisions[idx] = new AnkiDecision { State = "error", Error = ex.Message };
                continue;
            }
            if (liveMode && (current.Errors.Count > 0 || current.Fields.Count == 0
                || JsonUtil.Str(current.Config["duplicateBehavior"]) == "overwrite" || JsonUtil.Str(current.Config["duplicateScope"]) == "all"
                || AnkiFields.MarkerNames(current.Templates[current.Fields[0]].Value).Contains("audio", StringComparer.OrdinalIgnoreCase)))
                throw new LivePreflightFallbackException();

            var offlineLookup = !liveMode && isUsingOffline();
            var local = offlineLookup || liveMode ? engine() : null;
            var prepared = new List<BatchEntry>();
            foreach (var (idx, req) in group)
            {
                try
                {
                    ValidateRequest(req, current, liveMode, offlineLookup, local);
                    var firstField = current.Fields[0];
                    if (liveMode && NeedsLocalEngine(new Dictionary<string, FieldTemplate> { [firstField] = current.Templates[firstField] }) && local is null)
                        throw new LivePreflightFallbackException();
                    var fields = RenderPreflightFields(req, current, local);
                    RequireFirstFieldValue(current, req, firstField, fields[firstField]);
                    var allowDup = JsonUtil.Bool(req["allowDuplicate"]);
                    prepared.Add(new BatchEntry(idx, req, BuildNote(current.Config, fields, allowDup), fields[firstField], allowDup));
                }
                catch (LivePreflightFallbackException) { throw; }
                catch (Exception ex) { decisions[idx] = new AnkiDecision { State = "error", Error = ex.Message }; }
            }
            if (prepared.Count == 0) continue;

            var client = Anki(current.Config);
            foreach (var e in prepared.Where(e => e.AllowDuplicate))
                decisions[e.Index] = new AnkiDecision { State = "addable", CanAdd = true, Screenshot = current.WantsScreenshot };

            var normal = prepared.Where(e => !e.AllowDuplicate).ToList();
            if (normal.Count == 0) continue;

            var checks = await CheckManyAsync(client, normal.Select(e => e.Note).ToList(), false, ct).ConfigureAwait(false);
            var dups = new List<BatchEntry>();
            for (var i = 0; i < normal.Count; i++)
            {
                if (checks[i].Duplicate) dups.Add(normal[i]);
                else
                {
                    if (!checks[i].Addable) InvalidateCache();
                    decisions[normal[i].Index] = new AnkiDecision { State = checks[i].Addable ? "addable" : "invalid", CanAdd = checks[i].Addable, Error = checks[i].Error, Screenshot = current.WantsScreenshot };
                }
            }
            if (dups.Count == 0) continue;

            var behavior = JsonUtil.Str(current.Config["duplicateBehavior"]);
            var uniqueVals = dups.Select(e => e.FirstFieldValue).Distinct(StringComparer.Ordinal).ToList();
            var actions = new List<(string Action, JsonObject? Params)>();
            var hasModelId = current.ModelId is > 0;
            if (hasModelId) foreach (var v in uniqueVals) actions.Add(("findNotes", new JsonObject { ["query"] = BuildDuplicateQuery(current.ModelId!.Value, v, current.Config) }));
            var allowIdx = -1;
            if (behavior == "new")
            {
                allowIdx = actions.Count;
                actions.Add(("canAddNotesWithErrorDetail", new JsonObject { ["notes"] = new JsonArray(dups.Select(e => { var c = (JsonObject)e.Note.DeepClone(); ((JsonObject)c["options"]!)["allowDuplicate"] = true; return (JsonNode)c; }).ToArray()) }));
            }

            var noteIdsByVal = new Dictionary<string, long[]>(StringComparer.Ordinal);
            Check[]? allowedChecks = null;
            if (actions.Count > 0)
            {
                var replies = await client.MultiAsync(actions, readOnly: true, ct).ConfigureAwait(false);
                if (hasModelId) for (var i = 0; i < uniqueVals.Count; i++) noteIdsByVal[uniqueVals[i]] = replies[i].Error is null ? ParseNoteIds(replies[i].Result) : [];
                if (allowIdx >= 0)
                {
                    if (replies[allowIdx].Error is { } err) throw new InvalidOperationException($"AnkiConnect canAddNotesWithErrorDetail: {err}");
                    allowedChecks = ParseChecks(replies[allowIdx].Result, dups.Count);
                }
            }

            for (var i = 0; i < dups.Count; i++)
            {
                var ids = noteIdsByVal.GetValueOrDefault(dups[i].FirstFieldValue, []);
                if (allowedChecks is not null && !allowedChecks[i].Addable)
                {
                    InvalidateCache();
                    decisions[dups[i].Index] = new AnkiDecision { State = "invalid", Error = allowedChecks[i].Error, NoteIds = ids, Screenshot = current.WantsScreenshot };
                }
                else
                    decisions[dups[i].Index] = new AnkiDecision { State = "duplicate", CanAdd = behavior == "new" || (behavior == "overwrite" && ids.Length > 0), NoteIds = ids, Screenshot = current.WantsScreenshot };
            }
        }
        return decisions;
    }

    public async Task<AnkiDecision> SubmitAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct = default)
    {
        await writes.WaitAsync(ct).ConfigureAwait(false);
        try { return await WriteAsync((JsonObject)request.DeepClone(), screenshot, ct).ConfigureAwait(false); }
        finally { writes.Release(); }
    }

    private async Task<AnkiDecision> WriteAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct)
    {
        var warnings = new List<string>();
        var files = new List<MediaFile>();
        if (screenshot is not null)
        {
            request["screenshot"] = new JsonObject { ["token"] = screenshot.Token, ["filename"] = screenshot.Filename };
            request["captureUnavailable"] = new JsonArray((request["captureUnavailable"] as JsonArray ?? []).Where(n => JsonUtil.Str(n) != "screenshot").Select(n => n?.DeepClone()).ToArray());
            files.Add(new MediaFile(screenshot.Filename, screenshot.Base64, "picture", "Screenshot", false));
        }
        else request.Remove("screenshot");

        var audio = "";
        var tplId = JsonUtil.OptStr(request["templateId"]);
        var cfgPreview = TemplateConfig(tplId);
        if (cfgPreview is not null && (cfgPreview["fieldTemplates"] as JsonObject ?? new JsonObject()).Any(f => AnkiFields.MarkerNames(JsonUtil.Str(f.Value?["value"])).Contains("audio")))
        {
            try
            {
                var file = await OfflineAudio.FetchFileAsync(http, Options["audioSources"], JsonUtil.Str(request["term"]?["expression"]), JsonUtil.Str(request["term"]?["reading"]), ct).ConfigureAwait(false);
                if (file is null) warnings.Add("Pronunciation: no downloadable pronunciation is available for this result.");
                else
                {
                    var fn = AnkiNoteRenderer.MediaFilename(file.Data, AudioExtension(file));
                    audio = $"[sound:{fn}]";
                    files.Add(new MediaFile(fn, Convert.ToBase64String(file.Data), "audio", "Pronunciation", false));
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested) { warnings.Add($"Pronunciation: {ex.Message}"); }
        }

        var current = await ConfigurationAsync(tplId, ct, true).ConfigureAwait(false);
        var offline = isUsingOffline();
        var local = offline ? RequireEngine() : null;
        ValidateRequest(request, current, false, offline, local);
        var images = new List<PlannedImage>();
        var renderedFields = AnkiNoteRenderer.RenderFields(snapshot(), request, current.Templates, audio, local, images);
        var firstField = current.Fields[0];
        RequireFirstFieldValue(current, request, firstField, renderedFields[firstField]);
        var allowDup = JsonUtil.Bool(request["allowDuplicate"]);
        var prepared = new Prepared(current, BuildNote(current.Config, renderedFields, allowDup), firstField, images, Anki(current.Config));

        var decision = await DecideSingleAsync(prepared, allowDup, ct).ConfigureAwait(false);
        if (!decision.CanAdd) return decision;

        var note = prepared.Note;
        var noteFields = (JsonObject)note["fields"]!;
        var referencedImages = prepared.Images.Where(i => noteFields.Any(f => JsonUtil.Str(f.Value).Contains(i.Filename, StringComparison.Ordinal))).ToList();
        if (referencedImages.Count > 0)
        {
            var eng = RequireEngine();
            foreach (var img in referencedImages)
                files.Add(new MediaFile(img.Filename, Convert.ToBase64String(eng.Media(img.Dictionary, img.Path) ?? throw new InvalidOperationException("The dictionary image is no longer available or is malformed.")), "picture", "dictionary image", true));
        }

        var behavior = JsonUtil.Str(current.Config["duplicateBehavior"]);
        if (decision.State == "duplicate" && behavior == "overwrite" && decision.NoteIds.Length > 0)
        {
            var targetId = decision.NoteIds[0];
            var existingMap = (await prepared.Anki.FieldsAsync(targetId, ct).ConfigureAwait(false)).ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal);
            var merged = MergeOverwriteFields(existingMap, noteFields, current.Templates);
            var neededFiles = files.Where(f => merged.Values.Any(v => v.Contains(f.Filename, StringComparison.Ordinal))).ToList();
            var storedOverwrite = new List<string>();
            if (neededFiles.Count > 0)
            {
                var replies = await StoreMediaBatchAsync(prepared.Anki, neededFiles, ct).ConfigureAwait(false);
                for (var i = 0; i < neededFiles.Count; i++)
                    if (!string.IsNullOrEmpty(replies[i].Error)) warnings.Add($"{neededFiles[i].Kind}: {replies[i].Error}");
                    else storedOverwrite.Add(JsonUtil.OptStr(replies[i].Result) ?? neededFiles[i].Filename);
            }
            if (merged.Count > 0)
                try { await prepared.Anki.UpdateFieldsAsync(targetId, merged, ct).ConfigureAwait(false); }
                catch { await CleanupUploadedMediaAsync(prepared.Anki, storedOverwrite).ConfigureAwait(false); throw; }
            foreach (var w in warnings) DiagnosticLog.Write("anki", $"Offline overwrite warning: {w}");
            return new AnkiDecision { State = "updated", CanAdd = true, NoteIds = [targetId], Warnings = warnings.ToArray() };
        }

        var storedRichMedia = new List<string>();
        warnings.AddRange(await AttachMediaAsync(note, files, prepared.Anki, storedRichMedia, ct).ConfigureAwait(false));
        long noteId;
        try { noteId = (long)JsonUtil.Number(await prepared.Anki.InvokeAsync("addNote", new JsonObject { ["note"] = note }, ct).ConfigureAwait(false), 0); }
        catch (InvalidOperationException ex) when (IsDuplicateError(ex.Message))
        {
            await CleanupUploadedMediaAsync(prepared.Anki, storedRichMedia).ConfigureAwait(false);
            var firstVal = JsonUtil.Str(noteFields[firstField]).Trim();
            return new AnkiDecision
            {
                State = "duplicate", NoteIds = await DuplicateNotesAsync(prepared, ct).ConfigureAwait(false),
                Error = $"Anki already has a note in deck “{JsonUtil.Str(note["deckName"])}” (note type “{JsonUtil.Str(note["modelName"])}”) whose first field “{firstField}” is {(firstVal.Length > 0 ? $"“{firstVal}”." : "empty.")}",
            };
        }
        catch { await CleanupUploadedMediaAsync(prepared.Anki, storedRichMedia).ConfigureAwait(false); throw; }
        if (noteId <= 0)
        {
            await CleanupUploadedMediaAsync(prepared.Anki, storedRichMedia).ConfigureAwait(false);
            throw new InvalidOperationException($"Anki did not return a valid note ID for the added note in deck “{JsonUtil.Str(note["deckName"])}”. Check the note in Anki.");
        }
        foreach (var w in warnings) DiagnosticLog.Write("anki", $"Offline note warning: {w}");
        return new AnkiDecision { State = "added", CanAdd = true, NoteIds = [noteId], Warnings = warnings.ToArray() };
    }

    private static async Task<AnkiDecision> DecideSingleAsync(Prepared p, bool allowDuplicate, CancellationToken ct)
    {
        if (allowDuplicate) return new AnkiDecision { State = "addable", CanAdd = true, Screenshot = p.Current.WantsScreenshot };
        var behavior = JsonUtil.Str(p.Current.Config["duplicateBehavior"]);
        var check = (await CheckManyAsync(p.Anki, [p.Note], false, ct).ConfigureAwait(false))[0];
        if (!check.Duplicate) return new AnkiDecision { State = check.Addable ? "addable" : "invalid", CanAdd = check.Addable, Error = check.Error, Screenshot = p.Current.WantsScreenshot };
        var ids = await DuplicateNotesAsync(p, ct).ConfigureAwait(false);
        if (behavior == "overwrite")
            return new AnkiDecision { State = "duplicate", CanAdd = ids.Length > 0, Error = ids.Length == 0 ? "Could not locate existing duplicate note to overwrite." : null, NoteIds = ids, Screenshot = p.Current.WantsScreenshot };
        if (behavior == "new")
        {
            var addable = (await CheckManyAsync(p.Anki, [p.Note], true, ct).ConfigureAwait(false))[0];
            if (!addable.Addable) return new AnkiDecision { State = "invalid", Error = addable.Error, NoteIds = ids, Screenshot = p.Current.WantsScreenshot };
        }
        return new AnkiDecision { State = "duplicate", CanAdd = behavior == "new", NoteIds = ids, Screenshot = p.Current.WantsScreenshot };
    }

    private static Task<List<(JsonNode? Result, string? Error)>> StoreMediaBatchAsync(AnkiConnect anki, List<MediaFile> files, CancellationToken ct) =>
        anki.MultiAsync(files.Select(u => ("storeMediaFile", (JsonObject?)new JsonObject { ["filename"] = u.Filename, ["data"] = u.Data, ["deleteExisting"] = false })).ToList(), readOnly: false, ct);

    private static async Task CleanupUploadedMediaAsync(AnkiConnect anki, List<string> filenames)
    {
        foreach (var fn in filenames) await anki.DeleteMediaAsync(fn, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<List<string>> AttachMediaAsync(JsonObject note, List<MediaFile> files, AnkiConnect anki, List<string> storedFilenames, CancellationToken ct)
    {
        var warnings = new List<string>();
        var fields = (JsonObject)note["fields"]!;
        var uploads = new List<MediaFile>();
        static string Ref(MediaFile f) => f.Type == "audio" ? $"[sound:{f.Filename}]" : $"<img src=\"{f.Filename}\">";
        foreach (var f in files)
        {
            var holding = fields.Where(kv => JsonUtil.Str(kv.Value).Contains(f.Filename, StringComparison.Ordinal)).Select(kv => kv.Key).ToList();
            if (holding.Count == 0) continue;
            if (!f.Required && holding.All(h => JsonUtil.Str(fields[h]) == Ref(f)))
            {
                foreach (var h in holding) fields[h] = "";
                if (note[f.Type] is not JsonArray list) note[f.Type] = list = new JsonArray();
                list.Add(new JsonObject { ["filename"] = f.Filename, ["data"] = f.Data, ["fields"] = new JsonArray(holding.Select(h => (JsonNode?)h).ToArray()), ["deleteExisting"] = false });
            }
            else uploads.Add(f);
        }
        if (uploads.Count == 0) return warnings;
        var replies = await StoreMediaBatchAsync(anki, uploads, ct).ConfigureAwait(false);
        for (var i = 0; i < uploads.Count; i++)
        {
            var stored = JsonUtil.Str(replies[i].Result);
            var err = !string.IsNullOrEmpty(replies[i].Error) ? replies[i].Error : stored != uploads[i].Filename ? "Anki stored media under a different filename." : null;
            if (err is null) { storedFilenames.Add(stored); continue; }
            if (string.IsNullOrEmpty(replies[i].Error) && stored.Length > 0) storedFilenames.Add(stored);
            if (uploads[i].Required) { await CleanupUploadedMediaAsync(anki, storedFilenames).ConfigureAwait(false); throw new InvalidOperationException(err); }
            foreach (var (name, val) in fields.ToList()) fields[name] = JsonUtil.Str(val).Replace(Ref(uploads[i]), "");
            warnings.Add($"{uploads[i].Kind}: {err}");
        }
        return warnings;
    }

    public async Task BrowseAsync(long[] noteIds, string expression, string? templateId, CancellationToken ct = default)
    {
        var config = TemplateConfig(templateId) ?? throw new InvalidOperationException("The selected Anki Template is no longer available.");
        var query = noteIds.Length > 0 ? $"nid:{string.Join(",", noteIds.Distinct())}"
            : "\"" + AnkiSearchEscapeRegex().Replace(expression.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"), m => "\\" + m.Value) + "\"";
        await Anki(config).InvokeAsync("guiBrowse", new JsonObject { ["query"] = query }, ct).ConfigureAwait(false);
    }

    internal static Dictionary<string, string> MergeOverwriteFields(IReadOnlyDictionary<string, string> existing, JsonObject rendered, IReadOnlyDictionary<string, FieldTemplate> templates)
    {
        var updates = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, node) in rendered)
        {
            var incoming = JsonUtil.Str(node);
            if (incoming.Trim().Length == 0) continue;
            var cur = existing.GetValueOrDefault(name, "");
            var mode = templates.TryGetValue(name, out var tpl) ? tpl.OverwriteMode.ToLowerInvariant() : "coalesce";
            var next = mode switch
            {
                "overwrite" => incoming,
                "append" => cur.Trim().Length == 0 ? incoming : $"{cur}<br>{incoming}",
                "prepend" => cur.Trim().Length == 0 ? incoming : $"{incoming}<br>{cur}",
                _ => cur.Trim().Length == 0 ? incoming : cur,
            };
            if (!string.Equals(next, cur, StringComparison.Ordinal)) updates[name] = next;
        }
        return updates;
    }

    private static string AudioExtension(OfflineAudio.AudioFile file)
    {
        var mime = (file.MediaType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (AudioExtensions.TryGetValue(mime, out var ext)) return ext;
        var suffix = Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) ? uri.AbsolutePath.Split('.').Last().ToLowerInvariant() : "";
        return SimpleExtRegex().IsMatch(suffix) ? suffix : "bin";
    }

    public void Dispose()
    {
        lock (ankiGate) { foreach (var c in ankiClients.Values) c.Dispose(); ankiClients.Clear(); }
        writes.Dispose();
    }
}
