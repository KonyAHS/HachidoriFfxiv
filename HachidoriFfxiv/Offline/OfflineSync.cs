using System.IO.Compression;
using System.Security.Cryptography;

namespace HachidoriFfxiv.Offline;

public sealed record RemoteDictionary(string Id, string Title, string Revision);

public sealed record SyncResult(int Kept, int Downloaded, int Removed, IReadOnlyList<string> Retired, IReadOnlyList<OfflineSkip> Skipped)
{
    public bool Changed => Downloaded > 0 || Removed > 0;
    public override string ToString() =>
        $"{Downloaded} downloaded, {Removed} removed, {Kept} unchanged" + (Skipped.Count > 0 ? $", {Skipped.Count} skipped" : "");
}

/// <summary>Keeps offline/dictionaries in step with the live Hachidori host via its relay HTTP API.</summary>
public sealed class OfflineSync(OfflineStore store, HttpClient http, Func<Uri> api, int newestFormat)
{
    private const string PackagePrefix = "dictionaries/0/", MarkerPrefix = ".hoshidicts_", BackupIndex = "hachidori-backup.json";
    private const long MaxDownloadArchiveBytes = 2L * 1024 * 1024 * 1024, MaxBackupIndexBytes = 8 * 1024 * 1024;
    private const long MaxExtractFileBytes = 512L * 1024 * 1024, MaxExtractTotalBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxExtractFiles = 4096;

    private readonly SemaphoreSlim running = new(1, 1);

    public bool Running => running.CurrentCount == 0;
    public string? Progress { get; private set; }

    public async Task<IReadOnlyList<RemoteDictionary>> ListAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(api(), "dictionaries"), ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new OfflineEngineException($"The relay could not list Hachidori's dictionaries (HTTP {(int)response.StatusCode}). Is Hachidori open in Chrome?");
        if (JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?["dictionaries"] is not JsonArray list)
            throw new OfflineEngineException("The relay sent a malformed dictionary list.");
        return list.OfType<JsonObject>()
            .Select(d => new RemoteDictionary(JsonUtil.Str(d["id"]), JsonUtil.Str(d["title"]), JsonUtil.Str(d["revision"])))
            .Where(d => d.Id.Length > 0).ToList();
    }

    public async Task<SyncResult> SyncAsync(JsonObject? snapshot, string hostVersion, string engineVersion, CancellationToken ct)
    {
        if (!await running.WaitAsync(0, ct).ConfigureAwait(false))
            throw new OfflineEngineException("A dictionary sync is already running.");
        var syncStagingDir = Path.Combine(store.StagingDirectory, "sync-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
        try
        {
            Progress = "Listing Hachidori's dictionaries…";
            var remote = await ListAsync(ct).ConfigureAwait(false);
            var before = store.Manifest;
            var current = before.Dictionaries.ToDictionary(d => d.Id, StringComparer.Ordinal);
            var rows = SnapshotRows(snapshot);
            var knownSkips = before.Skipped.Where(k => k.Permanent).ToDictionary(k => (k.Id, k.Revision));
            var next = new List<OfflineDictionary>();
            var skipped = new List<OfflineSkip>();
            var retired = new List<string>();
            int kept = 0, downloaded = 0;

            Directory.CreateDirectory(store.DictionariesDirectory);
            for (var i = 0; i < remote.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var dictionary = remote[i];
                if (current.TryGetValue(dictionary.Id, out var existing) && existing.Revision == dictionary.Revision
                    && File.Exists(Path.Combine(store.PathOf(existing), MarkerPrefix + existing.Format)))
                {
                    next.Add(existing with { Title = dictionary.Title });
                    kept++;
                    continue;
                }
                if (knownSkips.TryGetValue((dictionary.Id, dictionary.Revision), out var known))
                {
                    skipped.Add(known with { Title = dictionary.Title });
                    if (existing is not null) next.Add(existing);
                    continue;
                }

                Progress = $"Downloading {dictionary.Title} ({i + 1}/{remote.Count})…";
                try
                {
                    next.Add(await DownloadAsync(dictionary, rows.GetValueOrDefault(dictionary.Id), syncStagingDir, ct).ConfigureAwait(false));
                    downloaded++;
                    if (existing is not null) retired.Add(store.PathOf(existing));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var permanent = ex is OfflineEngineException { Permanent: true } or InvalidDataException;
                    skipped.Add(new OfflineSkip(dictionary.Id, dictionary.Title, dictionary.Revision, ex.Message, permanent));
                    DiagnosticLog.Write("offline", $"Skipped a dictionary: {ex.Message}");
                    if (existing is not null) next.Add(existing);
                }
            }

            var remoteIds = remote.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            next.AddRange(store.Manifest.Dictionaries.Where(d => string.Equals(d.Source, "local", StringComparison.OrdinalIgnoreCase) && !remoteIds.Contains(d.Id)));
            var keptIds = next.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            var removed = before.Dictionaries.Where(d => !keptIds.Contains(d.Id)).ToList();
            retired.AddRange(removed.Select(store.PathOf));

            store.SaveManifest(new OfflineManifest
            {
                HostVersion = hostVersion, EngineVersion = engineVersion, SyncedAt = DateTimeOffset.UtcNow,
                Dictionaries = next, Skipped = skipped,
            });
            if (snapshot is not null) store.SaveSnapshot(snapshot);
            return new SyncResult(kept, downloaded, removed.Count, retired, skipped);
        }
        finally
        {
            Progress = null;
            OfflineStore.TryDelete(syncStagingDir);
            running.Release();
        }
    }

    private async Task<OfflineDictionary> DownloadAsync(RemoteDictionary dictionary, JsonObject? row, string stagingDir, CancellationToken ct)
    {
        Directory.CreateDirectory(stagingDir);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var archive = Path.Combine(stagingDir, $"{token}.zip");
        var staged = Path.Combine(stagingDir, token);
        try
        {
            var url = new Uri(api(), $"dictionaries/{Uri.EscapeDataString(dictionary.Id)}").AbsoluteUri;
            long? expectedLen = null;
            try
            {
                var (written, _) = await SafeIo.DownloadToFileAsync(http, url, archive, MaxDownloadArchiveBytes,
                    onProgress: (_, total) => expectedLen = total,
                    sizeLimitError: $"{dictionary.Title}: download exceeds maximum allowed archive size.", ct: ct).ConfigureAwait(false);
                if (expectedLen is { } len && written != len)
                    throw new OfflineEngineException($"{dictionary.Title}: the download stopped at {written} of {len} bytes.");
            }
            catch (HttpRequestException ex) { throw new OfflineEngineException($"{dictionary.Title}: download failed ({ex.Message})."); }
            catch (InvalidDataException ex) { throw new OfflineEngineException(ex.Message) { Permanent = true }; }

            var (format, backupRow) = Extract(archive, staged, dictionary.Title);
            if (format > newestFormat)
                throw new OfflineEngineException($"{dictionary.Title} uses dictionary format {format}, newer than this plugin's engine reads ({newestFormat}). Update the plugin; live lookups still work.") { Permanent = true };
            var source = backupRow ?? row;
            var folder = SafeFolderName(dictionary.Id, token);
            string destination;
            try { destination = SafeIo.ConfinePath(store.DictionariesDirectory, folder); }
            catch (InvalidDataException) { throw new OfflineEngineException($"{dictionary.Title}: dictionary identifier escapes offline storage.") { Permanent = true }; }
            Directory.Move(staged, destination);
            return new OfflineDictionary
            {
                Id = dictionary.Id, Title = dictionary.Title, Revision = dictionary.Revision, Folder = folder,
                Bytes = OfflineStore.DirectoryBytes(destination), Format = format,
                TermCount = Math.Max(0, JsonUtil.Long(source?["termCount"])),
                FrequencyCount = Math.Max(0, JsonUtil.Long(source?["frequencyCount"])),
                PitchCount = Math.Max(0, JsonUtil.Long(source?["pitchCount"])),
                KanjiCount = Math.Max(0, JsonUtil.Long(source?["kanjiCount"])),
            };
        }
        finally { OfflineStore.TryDelete(archive); OfflineStore.TryDelete(staged); }
    }

    public static (int Format, JsonObject? Row) Extract(string archive, string destination, string title)
    {
        JsonObject? row = null;
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var backupEntry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/') == BackupIndex);
            if (backupEntry is not null)
                row = (JsonNode.Parse(SafeIo.ReadZipEntryUtf8Bounded(backupEntry, MaxBackupIndexBytes))?["snapshot"]?["state"]?["dictionaries"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();

            SafeIo.ExtractZipBounded(zip, destination, MaxExtractFiles, MaxExtractFileBytes, MaxExtractTotalBytes, e =>
            {
                var name = e.FullName.Replace('\\', '/');
                return name.StartsWith(PackagePrefix, StringComparison.Ordinal) && !name.EndsWith('/') ? name[PackagePrefix.Length..] : null;
            });
        }
        catch (InvalidDataException ex) { throw new OfflineEngineException($"{title}: {ex.Message}") { Permanent = true }; }

        var format = DetectFormatMarker(destination);
        if (format == 0)
            throw new OfflineEngineException($"{title}: the archive holds no compiled hoshidicts package.") { Permanent = true };
        return (format, row);
    }

    internal static int DetectFormatMarker(string directory)
    {
        var format = 0;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(MarkerPrefix, StringComparison.Ordinal) && int.TryParse(name[MarkerPrefix.Length..], out var marker))
                format = Math.Max(format, marker);
        }
        return format;
    }

    internal static string SafeFolderName(string dictionaryId, string token)
    {
        var sb = new StringBuilder(dictionaryId.Length);
        foreach (var ch in dictionaryId)
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
        var prefix = sb.Length > 0
            ? sb.ToString(0, Math.Min(sb.Length, 48))
            : "dict-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(dictionaryId)))[..12];
        return $"{prefix}-{token}";
    }

    public static Dictionary<string, JsonObject> SnapshotRows(JsonObject? snapshot) =>
        ((snapshot?["dictionaryState"]?["dictionaries"] as JsonArray)?.OfType<JsonObject>() ?? [])
        .Where(r => JsonUtil.Str(r["id"]).Length > 0)
        .GroupBy(r => JsonUtil.Str(r["id"]))
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
}
