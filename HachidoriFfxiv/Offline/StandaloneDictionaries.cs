using System.IO.Compression;
using System.Security.Cryptography;
using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Offline;

/// <summary>Standalone Yomitan .zip dictionary import and synthetic offline snapshot builder.</summary>
public static class StandaloneDictionaries
{
    public const string StandaloneTemplateId = "standalone-ffxiv";
    public const string StarterJmdictUrl = "https://github.com/yomidevs/jmdict-yomitan/releases/latest/download/JMdict_english.zip";
    private const long MaxDownloadArchiveBytes = 1024L * 1024 * 1024, MaxZipIndexBytes = 1 * 1024 * 1024;

    public static OfflineDictionary ImportZip(
        NativeEngine native, OfflineStore store, string zipPath,
        Action<string>? progress = null, Action? beforeDeleteRetired = null)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            throw new FileNotFoundException("Dictionary archive not found.", zipPath);

        var (zipTitle, zipRevision) = ReadZipIndex(zipPath);
        progress?.Invoke($"Importing {(zipTitle.Length > 0 ? zipTitle : Path.GetFileName(zipPath))}…");
        Directory.CreateDirectory(store.StagingDirectory);
        Directory.CreateDirectory(store.DictionariesDirectory);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var stagedOut = Path.Combine(store.StagingDirectory, "imp-" + token);
        Directory.CreateDirectory(stagedOut);
        try
        {
            var result = native.Import(zipPath, stagedOut);
            if (!JsonUtil.Bool(result["success"]))
            {
                var err = result["error"]?.ToString();
                throw new OfflineEngineException(string.IsNullOrWhiteSpace(err)
                    ? $"Could not import {Path.GetFileName(zipPath)} (not a valid Yomitan dictionary archive)."
                    : $"Import failed: {err}") { Permanent = true };
            }

            var title = NonEmpty(JsonUtil.Str(result["title"]), zipTitle, Path.GetFileNameWithoutExtension(zipPath));
            var revision = NonEmpty(JsonUtil.Str(result["revision"]), zipRevision, DateTime.UtcNow.ToString("yyyy.MM.dd"));
            var packageDir = ResolveStagedPackageDir(stagedOut, title);
            var format = OfflineSync.DetectFormatMarker(packageDir);
            if (format == 0)
                throw new OfflineEngineException($"{title}: compiled dictionary contained no hoshidicts format marker.") { Permanent = true };

            var id = "local-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(title.Trim().ToLowerInvariant())))[..12];
            var folder = $"{id}-{token}";
            var destination = Path.Combine(store.DictionariesDirectory, folder);
            Directory.Move(packageDir, destination);

            var entry = new OfflineDictionary
            {
                Id = id, Title = title, Revision = revision, Folder = folder,
                Bytes = OfflineStore.DirectoryBytes(destination), Format = format,
                TermCount = Math.Max(0, JsonUtil.Long(result["termCount"])),
                FrequencyCount = Math.Max(0, JsonUtil.Long(result["frequencyCount"])),
                PitchCount = Math.Max(0, JsonUtil.Long(result["pitchCount"])),
                KanjiCount = Math.Max(0, JsonUtil.Long(result["kanjiCount"])),
                Source = "local", Enabled = true,
            };
            if (entry.TermCount == 0 && entry.FrequencyCount == 0 && entry.PitchCount == 0 && entry.KanjiCount == 0)
                entry = InferKindsFromFiles(entry, destination);

            var existing = store.Manifest.Dictionaries.ToList();
            var retired = new List<string>();
            var replacedIdx = existing.FindIndex(d => IsLocal(d) && string.Equals(d.Title, title, StringComparison.OrdinalIgnoreCase));
            if (replacedIdx >= 0) { retired.Add(store.PathOf(existing[replacedIdx])); existing[replacedIdx] = entry with { Enabled = existing[replacedIdx].Enabled }; }
            else existing.Add(entry);

            store.SaveManifest(store.Manifest with { EngineVersion = native.Version.Hachidori, SyncedAt = DateTimeOffset.UtcNow, Dictionaries = existing });
            if (retired.Count > 0) beforeDeleteRetired?.Invoke();
            foreach (var old in retired) OfflineStore.TryDelete(old);
            return entry;
        }
        finally { OfflineStore.TryDelete(stagedOut); }
    }

    public static async Task<OfflineDictionary> ImportFromUrlAsync(
        NativeEngine native, OfflineStore store, HttpClient http, string url, string label,
        Action<string>? progress, CancellationToken ct, Action? beforeDeleteRetired = null)
    {
        if (!FfxivDictionary.IsAllowedExternalUrl(url))
            throw new OfflineEngineException("Only http/https dictionary URLs are supported.") { Permanent = true };
        Directory.CreateDirectory(store.StagingDirectory);
        var archive = Path.Combine(store.StagingDirectory, $"dl-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.zip");
        try
        {
            progress?.Invoke($"Downloading {label}…");
            try
            {
                await SafeIo.DownloadToFileAsync(http, url, archive, MaxDownloadArchiveBytes,
                    validateFinalUri: u => u is null || FfxivDictionary.IsAllowedExternalUrl(u.AbsoluteUri),
                    sizeLimitError: $"Download for {label} exceeds maximum allowed archive size.", ct: ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) { throw new OfflineEngineException($"Download failed for {label} ({ex.Message})."); }
            catch (InvalidOperationException) { throw new OfflineEngineException("Refused dictionary download redirect to an unsupported URL scheme.") { Permanent = true }; }
            catch (InvalidDataException ex) { throw new OfflineEngineException(ex.Message) { Permanent = true }; }
            return await Task.Run(() => ImportZip(native, store, archive, progress, beforeDeleteRetired), ct).ConfigureAwait(false);
        }
        finally { OfflineStore.TryDelete(archive); }
    }

    private static bool IsLocal(OfflineDictionary d) => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase);

    private static bool UpdateLocal(OfflineStore store, string id, Func<List<OfflineDictionary>, int, bool> mutate)
    {
        var list = store.Manifest.Dictionaries.ToList();
        var idx = list.FindIndex(d => d.Id == id && IsLocal(d));
        if (idx < 0 || !mutate(list, idx)) return false;
        store.SaveManifest(store.Manifest with { Dictionaries = list });
        return true;
    }

    public static bool RemoveLocal(OfflineStore store, string id, out string? retiredFolder)
    {
        string? retired = null;
        var ok = UpdateLocal(store, id, (list, idx) => { retired = store.PathOf(list[idx]); list.RemoveAt(idx); return true; });
        retiredFolder = retired;
        return ok;
    }

    public static bool SetLocalEnabled(OfflineStore store, string id, bool enabled) =>
        UpdateLocal(store, id, (list, idx) =>
        {
            if (list[idx].Enabled == enabled) return false;
            list[idx] = list[idx] with { Enabled = enabled };
            return true;
        });

    public static bool MoveLocal(OfflineStore store, string id, int delta) =>
        UpdateLocal(store, id, (list, idx) =>
        {
            var target = Math.Clamp(idx + delta, 0, list.Count - 1);
            if (target == idx) return false;
            var item = list[idx];
            list.RemoveAt(idx);
            list.Insert(target, item);
            return true;
        });

    public static bool MatchesHint(OfflineDictionary dict, YomitanDictionaryHint hint)
    {
        var title = dict.Title.Trim();
        return title.Length > 0 && (
            (!string.IsNullOrWhiteSpace(hint.Name) && string.Equals(title, hint.Name.Trim(), StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(hint.Alias) && string.Equals(title, hint.Alias.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    public static (int Matched, bool Changed) ApplyPriorityOrder(OfflineStore store, IReadOnlyList<YomitanDictionaryHint> hints)
    {
        if (hints.Count == 0) return (0, false);
        var current = store.Manifest.Dictionaries.ToList();
        var synced = current.Where(d => !IsLocal(d)).ToList();
        var remaining = current.Where(IsLocal).ToList();
        if (remaining.Count == 0) return (0, false);

        var ordered = new List<OfflineDictionary>(remaining.Count);
        var matched = 0;
        foreach (var hint in hints)
        {
            var idx = remaining.FindIndex(d => MatchesHint(d, hint));
            if (idx < 0) continue;
            ordered.Add(remaining[idx] with { Enabled = hint.Enabled });
            remaining.RemoveAt(idx);
            matched++;
        }
        ordered.AddRange(remaining);
        var next = synced.Concat(ordered).ToList();
        var changed = next.Count != current.Count || next.Where((d, i) => d.Id != current[i].Id || d.Enabled != current[i].Enabled).Any();
        if (changed) store.SaveManifest(store.Manifest with { Dictionaries = next });
        return (matched, changed);
    }

    public static JsonObject BuildEffectiveSnapshot(
        OfflineStore store, StandaloneAnkiConfig? standaloneAnki, bool captureScreenshot = true,
        string ankiConnectUrl = "http://127.0.0.1:8765", string ankiConnectApiKey = "")
    {
        var snap = store.Snapshot is not null ? (JsonObject)store.Snapshot.DeepClone() : new JsonObject();
        var dictState = snap["dictionaryState"] as JsonObject ?? new JsonObject { ["schemaVersion"] = 1 };
        var dicts = dictState["dictionaries"] as JsonArray ?? new JsonArray();
        var existingTitles = dicts.OfType<JsonObject>().Select(d => JsonUtil.Str(d["title"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in store.Manifest.Dictionaries)
        {
            if (existingTitles.Contains(d.Title)) continue;
            dicts.Add(new JsonObject
            {
                ["id"] = d.Id, ["title"] = d.Title, ["revision"] = d.Revision, ["enabled"] = d.Enabled,
                ["path"] = store.PathOf(d), ["termCount"] = d.TermCount, ["frequencyCount"] = d.FrequencyCount,
                ["pitchCount"] = d.PitchCount, ["kanjiCount"] = d.KanjiCount,
            });
        }
        dictState["dictionaries"] = dicts;
        snap["dictionaryState"] = dictState;

        var options = snap["options"] as JsonObject ?? new JsonObject();
        if (options["audioSources"] is not JsonArray { Count: > 0 })
            options["audioSources"] = new JsonArray(new JsonObject
            {
                ["type"] = "custom", ["enabled"] = true, ["name"] = "JapanesePod101",
                ["url"] = "https://assets.languagepod101.com/dictionary/japanese/audiomp3.php?kanji={term}&kana={reading}",
            });

        var anki = options["anki"] as JsonObject ?? new JsonObject();
        var templates = anki["templates"] as JsonArray ?? new JsonArray();
        if (BuildStandaloneTemplateJson(standaloneAnki, captureScreenshot) is { } standalone)
        {
            for (var i = templates.Count - 1; i >= 0; i--)
                if (JsonUtil.Str(templates[i]?["id"]) == StandaloneTemplateId) templates.RemoveAt(i);
            if (standaloneAnki!.PreferStandalone || templates.Count == 0) templates.Insert(0, standalone);
            else templates.Add(standalone);

            if (standaloneAnki.PreferStandalone || string.IsNullOrWhiteSpace(JsonUtil.Str(anki["url"])))
                anki["url"] = string.IsNullOrWhiteSpace(ankiConnectUrl) ? "http://127.0.0.1:8765" : ankiConnectUrl.Trim();
            if (!string.IsNullOrWhiteSpace(ankiConnectApiKey) && (standaloneAnki.PreferStandalone || string.IsNullOrWhiteSpace(JsonUtil.Str(anki["apiKey"]))))
                anki["apiKey"] = ankiConnectApiKey.Trim();
            else if (standaloneAnki.PreferStandalone && string.IsNullOrWhiteSpace(ankiConnectApiKey))
                anki["apiKey"] = string.Empty;
        }
        anki["templates"] = templates;
        options["anki"] = anki;
        snap["options"] = options;
        return snap;
    }

    private static JsonObject? BuildStandaloneTemplateJson(StandaloneAnkiConfig? sa, bool captureScreenshot)
    {
        if (sa is null || string.IsNullOrWhiteSpace(sa.Deck) || string.IsNullOrWhiteSpace(sa.Model) || sa.Fields.Count == 0)
            return null;
        var fieldTemplates = new JsonObject();
        foreach (var (name, value) in sa.Fields)
            if (!string.IsNullOrWhiteSpace(name))
                fieldTemplates[name] = new JsonObject { ["value"] = value ?? "", ["overwriteMode"] = "coalesce" };
        var tags = (sa.Tags ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode?)t).ToArray();
        return new JsonObject
        {
            ["id"] = StandaloneTemplateId, ["name"] = $"Standalone ({sa.Model})",
            ["deck"] = sa.Deck.Trim(), ["model"] = sa.Model.Trim(),
            ["duplicateBehavior"] = string.IsNullOrWhiteSpace(sa.DuplicateBehavior) ? "prevent" : sa.DuplicateBehavior,
            ["duplicateScope"] = string.IsNullOrWhiteSpace(sa.DuplicateScope) ? "collection" : sa.DuplicateScope,
            ["captureScreenshot"] = captureScreenshot, ["tags"] = new JsonArray(tags), ["fieldTemplates"] = fieldTemplates,
        };
    }

    internal static string ResolveStagedPackageDir(string stagedOut, string title)
    {
        var stagedFull = Path.GetFullPath(stagedOut);
        if (!string.IsNullOrWhiteSpace(title) && title is not ("." or "..") && title.IndexOfAny(['/', '\\', ':', '\0']) < 0)
        {
            try { var candidate = SafeIo.ConfinePath(stagedFull, title); if (Directory.Exists(candidate)) return candidate; }
            catch (InvalidDataException) { }
        }
        return Directory.EnumerateDirectories(stagedFull).FirstOrDefault() ?? stagedFull;
    }

    private static (string Title, string Revision) ReadZipIndex(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), "index.json", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return ("", "");
            var node = JsonNode.Parse(SafeIo.ReadZipEntryUtf8Bounded(entry, MaxZipIndexBytes)) as JsonObject;
            return (JsonUtil.Str(node?["title"]), JsonUtil.Str(node?["revision"]));
        }
        catch { return ("", ""); }
    }

    private static OfflineDictionary InferKindsFromFiles(OfflineDictionary entry, string directory)
    {
        var files = Directory.EnumerateFiles(directory).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Has(string sub) => files.Any(f => f is not null && f.Contains(sub, StringComparison.OrdinalIgnoreCase));
        bool hasTerm = Has("term") || files.Any(f => f is not null && f.StartsWith("blobs", StringComparison.OrdinalIgnoreCase));
        bool hasFreq = Has("freq"), hasPitch = Has("pitch"), hasKanji = Has("kanji");
        return entry with
        {
            TermCount = hasTerm || !(hasFreq || hasPitch || hasKanji) ? 1 : 0,
            FrequencyCount = hasFreq ? 1 : 0, PitchCount = hasPitch ? 1 : 0, KanjiCount = hasKanji ? 1 : 0,
        };
    }

    private static string NonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
}
