using System.Text.Json.Serialization;

namespace HachidoriFfxiv.Offline;

public sealed record OfflineDictionary
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Revision { get; init; }
    public required string Folder { get; init; }
    public long Bytes { get; init; }
    public int Format { get; init; }
    public long TermCount { get; init; }
    public long FrequencyCount { get; init; }
    public long PitchCount { get; init; }
    public long KanjiCount { get; init; }
    public string Source { get; init; } = "synced";
    public bool Enabled { get; init; } = true;
}

public sealed record OfflineManifest
{
    public int Format { get; init; } = 1;
    public string HostVersion { get; init; } = string.Empty;
    public string EngineVersion { get; init; } = string.Empty;
    public DateTimeOffset? SyncedAt { get; init; }
    public IReadOnlyList<OfflineDictionary> Dictionaries { get; init; } = [];
    public IReadOnlyList<OfflineSkip> Skipped { get; init; } = [];
}

public sealed record OfflineSkip(string Id, string Title, string Revision, string Reason, bool Permanent);

/// <summary>Persistent offline dictionary manifest, snapshot, and package storage.</summary>
public sealed class OfflineStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly object gate = new();

    public OfflineStore(string root) { Root = root; Manifest = ReadManifest(); Snapshot = ReadSnapshot(); }

    public string Root { get; }
    public string DictionariesDirectory => Path.Combine(Root, "dictionaries");
    public string StagingDirectory => Path.Combine(Root, "staging");
    private string ManifestPath => Path.Combine(Root, "manifest.json");
    private string SnapshotPath => Path.Combine(Root, "snapshot.json");
    public OfflineManifest Manifest { get; private set; }
    public JsonObject? Snapshot { get; private set; }
    public bool HasDictionaries => Manifest.Dictionaries.Count > 0;
    public long DiskBytes => Manifest.Dictionaries.Sum(d => d.Bytes);

    public string PathOf(OfflineDictionary dictionary)
    {
        var folder = (dictionary.Folder ?? string.Empty).Trim();
        if (folder.Length == 0 || folder is "." or ".." || folder.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            throw new OfflineEngineException("Offline manifest contains an invalid dictionary folder name.") { Permanent = true };
        try { return SafeIo.ConfinePath(DictionariesDirectory, folder); }
        catch (InvalidDataException) { throw new OfflineEngineException("Offline manifest dictionary folder escapes the dictionaries directory.") { Permanent = true }; }
    }

    public void SaveManifest(OfflineManifest manifest) { lock (gate) { SafeIo.WriteAtomically(ManifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), flushToDisk: true); Manifest = manifest; } }

    public void SaveSnapshot(JsonObject snapshot)
    {
        var copy = (JsonObject)snapshot.DeepClone();
        var stored = MapKeys((JsonObject)snapshot.DeepClone(), SecretText.Protect);
        lock (gate) { SafeIo.WriteAtomically(SnapshotPath, JsonSerializer.SerializeToUtf8Bytes(stored), flushToDisk: true); Snapshot = copy; }
    }

    /// <summary>The snapshot holds the AnkiConnect key, also once per profile.</summary>
    private static JsonObject MapKeys(JsonObject snapshot, Func<string?, string> map)
    {
        var options = snapshot["options"] as JsonObject;
        var profiles = (options?["profiles"] as JsonArray ?? []).OfType<JsonObject>().Select(static p => p["options"] as JsonObject);
        foreach (var anki in profiles.Prepend(options).Select(static o => o?["anki"] as JsonObject))
            if (JsonUtil.OptStr(anki?["apiKey"]) is { Length: > 0 } key) anki!["apiKey"] = map(key);
        return snapshot;
    }

    public void CleanUnreferenced()
    {
        lock (gate)
        {
            TryDelete(StagingDirectory);
            if (!Directory.Exists(DictionariesDirectory)) return;
            var referenced = Manifest.Dictionaries.Select(d => d.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in Directory.EnumerateDirectories(DictionariesDirectory))
                if (!referenced.Contains(Path.GetFileName(folder))) TryDelete(folder);
        }
    }

    public void Clear() { lock (gate) { TryDelete(Root); Manifest = new OfflineManifest(); Snapshot = null; } }

    public static bool TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); else if (File.Exists(path)) File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static long DirectoryBytes(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;

    private OfflineManifest ReadManifest() { try { return File.Exists(ManifestPath) ? JsonSerializer.Deserialize<OfflineManifest>(File.ReadAllBytes(ManifestPath), Json) ?? new() : new(); } catch (JsonException) { return new(); } }
    private JsonObject? ReadSnapshot() { try { return File.Exists(SnapshotPath) && JsonNode.Parse(File.ReadAllBytes(SnapshotPath)) is JsonObject saved ? MapKeys(saved, SecretText.Reveal) : null; } catch (JsonException) { return null; } }
}

/// <summary>Determines which downloaded packages the local engine loads and in what order.</summary>
public static class OfflinePlan
{
    public static List<LocalDictionary> For(OfflineStore store, JsonObject? snapshot)
    {
        var state = snapshot?["dictionaryState"] as JsonObject;
        var rows = OfflineSync.SnapshotRows(snapshot);
        var downloaded = store.Manifest.Dictionaries.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var plan = new List<LocalDictionary>();
        foreach (var e in Entries(snapshot))
            if (JsonUtil.Str(e["id"]) is var id && downloaded.Remove(id, out var dict))
                plan.Add(ToLocal(store, dict, rows.GetValueOrDefault(id), JsonUtil.Bool(e["enabled"], true)));
        foreach (var d in store.Manifest.Dictionaries)
            if ((state is null || string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase)) && downloaded.Remove(d.Id, out var dict))
                plan.Add(ToLocal(store, dict, null, dict.Enabled));
        return plan;
    }

    /// <summary>
    /// Whether the saved copy loads exactly the dictionaries the linked host has on: the same ones at the same
    /// revisions and in the same order, with nothing extra. Lookups then give the same results from either.
    /// </summary>
    public static bool Matches(OfflineStore store, JsonObject? saved, JsonObject live)
    {
        var rows = OfflineSync.SnapshotRows(live);
        var stored = store.Manifest.Dictionaries.ToDictionary(d => d.Id, d => d.Revision, StringComparer.Ordinal);
        var wanted = Entries(live).Where(e => JsonUtil.Bool(e["enabled"], true)).Select(e => JsonUtil.Str(e["id"])).ToList();
        return wanted.Count > 0
            && wanted.All(id => stored.TryGetValue(id, out var revision) && rows.TryGetValue(id, out var row) && revision == JsonUtil.Str(row["revision"]))
            && For(store, saved).Where(d => d.Enabled).Select(d => d.Id).SequenceEqual(wanted, StringComparer.Ordinal);
    }

    private static IEnumerable<JsonObject> Entries(JsonObject? snapshot)
    {
        var state = snapshot?["dictionaryState"] as JsonObject;
        var entries = state?["profiles"] is JsonObject profiles ? profiles["ja"]?["dictionaries"] as JsonArray : state?["dictionaries"] as JsonArray;
        return (entries ?? []).OfType<JsonObject>();
    }

    private static LocalDictionary ToLocal(OfflineStore store, OfflineDictionary d, JsonObject? row, bool enabled) => new(
        d.Id, d.Title, store.PathOf(d), enabled,
        d.TermCount > 0 ? d.TermCount : Math.Max(0, JsonUtil.Long(row?["termCount"])),
        d.FrequencyCount > 0 ? d.FrequencyCount : Math.Max(0, JsonUtil.Long(row?["frequencyCount"])),
        d.PitchCount > 0 ? d.PitchCount : Math.Max(0, JsonUtil.Long(row?["pitchCount"])),
        d.KanjiCount > 0 ? d.KanjiCount : Math.Max(0, JsonUtil.Long(row?["kanjiCount"])));

    public static bool IsNewer(string candidate, string baseline) => TryVersion(candidate, out var a) && TryVersion(baseline, out var b) && a > b;

    private static bool TryVersion(string text, out Version version)
    {
        var core = new string(text.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
        return Version.TryParse(core.Contains('.') ? core : core + ".0", out version!);
    }
}
