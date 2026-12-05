using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace HachidoriFfxiv.Hachidori;

public sealed record HostDictionary(string Id, string Title, string? Revision);
public sealed record NpcSaveResult(int Pictures, int Merged, int LegacyRemaining);

public sealed record NpcPicture(string Expression, string Reading, byte[] Png, int Width, int Height)
{
    public string Hash { get; } = Convert.ToHexStringLower(SHA256.HashData(Png));
    public bool Matches(string expression, string reading) =>
        string.Equals(Expression, expression, StringComparison.Ordinal) && string.Equals(Reading, reading, StringComparison.Ordinal);
}

public interface INpcPictureHost
{
    IReadOnlyList<HostDictionary> Dictionaries { get; }
    Task<long> GenerationAsync(CancellationToken ct);
    Task<byte[]?> MediaAsync(string dictionary, string path, long generation, CancellationToken ct);
    Task<JsonNode?> ImportAsync(string type, JsonObject payload, CancellationToken ct);
    Task RemoveAsync(HostDictionary dictionary, CancellationToken ct);
}

public sealed class NpcPictureConflictException(int localCount) : Exception(
    $"Hachidori already has an \"{NpcImageDictionary.Title}\" dictionary that this computer did not make "
    + $"(another PC, or this plugin's picture folder was reset). Saving replaces it with the {localCount} picture(s) stored here.");

/// <summary>Builds and uploads the combined personal FFXIV NPC picture dictionary archive.</summary>
public static class NpcImageDictionary
{
    public const string Capability = "linked-import-v1", Target = "hachidori-linked-import", Title = "FFXIV NPC pictures";
    public const string LegacyTitlePrefix = "FFXIV picture · ", LegacyImagePath = "npc.png";
    public const int MaxSide = 480;
    private const int RowsPerBank = 2000;

    public static bool IsPictureDictionary(string title) => title == Title || title.StartsWith(LegacyTitlePrefix, StringComparison.Ordinal);

    public static bool TryParseLegacyTitle(string title, out string expression, out string reading)
    {
        expression = reading = "";
        if (!title.StartsWith(LegacyTitlePrefix, StringComparison.Ordinal)) return false;
        try
        {
            if (JsonNode.Parse(title[LegacyTitlePrefix.Length..]) is not JsonArray { Count: 2 } tuple
                || tuple[0] is not JsonValue e || !e.TryGetValue(out string? exp) || string.IsNullOrWhiteSpace(exp)
                || tuple[1] is not JsonValue r || !r.TryGetValue(out string? read)) return false;
            (expression, reading) = (exp, read);
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static (int Width, int Height) Fit(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("A picture needs positive dimensions.");
        var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    public static bool IsPng(ReadOnlySpan<byte> bytes) => bytes.Length >= 24 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]);

    public static (int Width, int Height) PngSize(ReadOnlySpan<byte> png) =>
        !IsPng(png) || !png.Slice(12, 4).SequenceEqual("IHDR"u8) ? throw new ArgumentException("The picture must be PNG.")
            : (BinaryPrimitives.ReadInt32BigEndian(png[16..]), BinaryPrimitives.ReadInt32BigEndian(png[20..]));

    private static IEnumerable<NpcPicture> Ordered(IEnumerable<NpcPicture> pictures) =>
        pictures.OrderBy(p => p.Expression, StringComparer.Ordinal).ThenBy(p => p.Reading, StringComparer.Ordinal);

    public static string Revision(IEnumerable<NpcPicture> pictures)
    {
        var sb = new StringBuilder();
        foreach (var p in Ordered(pictures)) sb.Append(p.Expression).Append('\0').Append(p.Reading).Append('\0').Append(p.Hash).Append('\0').Append(p.Width).Append('\0').Append(p.Height).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static byte[] Build(IReadOnlyCollection<NpcPicture> pictures)
    {
        if (pictures.Count == 0) throw new ArgumentException("The picture dictionary needs at least one picture.");
        foreach (var p in pictures)
        {
            if (string.IsNullOrWhiteSpace(p.Expression) || p.Width <= 0 || p.Height <= 0) throw new ArgumentException("A picture needs a headword and positive dimensions.");
            if (!IsPng(p.Png)) throw new ArgumentException("The picture must be PNG.");
        }
        var ordered = Ordered(pictures).ToList();
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Json(string path, JsonNode value) { using var w = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false)); w.Write(value.ToJsonString()); }
            Json("index.json", new JsonObject
            {
                ["title"] = Title, ["format"] = 3, ["revision"] = Revision(ordered), ["sequenced"] = false, ["author"] = "Hachidori for FFXIV",
                ["description"] = $"Your {ordered.Count} personal FFXIV screenshot(s). Managed by Hachidori for FFXIV: capturing or removing a picture in game replaces this dictionary.",
            });
            for (var start = 0; start < ordered.Count; start += RowsPerBank)
            {
                var rows = new JsonArray();
                foreach (var p in ordered.Skip(start).Take(RowsPerBank))
                    rows.Add(new JsonArray(p.Expression, p.Reading, "", "", 0, new JsonArray(new JsonObject
                    {
                        ["type"] = "image", ["path"] = $"npc/{p.Hash}.png", ["width"] = p.Width, ["height"] = p.Height,
                        ["title"] = p.Expression, ["description"] = "Personal FFXIV screenshot · SQUARE ENIX",
                    }), 0, ""));
                Json($"term_bank_{start / RowsPerBank + 1}.json", rows);
            }
            foreach (var p in ordered.DistinctBy(p => p.Hash)) { using var img = zip.CreateEntry($"npc/{p.Hash}.png", CompressionLevel.NoCompression).Open(); img.Write(p.Png); }
        }
        return bytes.ToArray();
    }

    public static async Task UploadAsync(byte[] archive, Func<string, JsonObject, CancellationToken, Task<JsonNode?>> send, CancellationToken ct)
    {
        var begin = await send("hd_import_begin", new() { ["fileName"] = "hachidori-ffxiv-npc-pictures.zip", ["size"] = archive.Length, ["replace"] = true }, ct).ConfigureAwait(false);
        var token = begin?["token"]?.GetValue<string>();
        if (string.IsNullOrEmpty(token)) throw new HachidoriException("The host returned no dictionary upload token.");
        var committing = false;
        try
        {
            var chunk = Math.Min(begin?["chunkBytes"]?.GetValue<int>() ?? 0, 1024 * 1024);
            if (chunk <= 0) throw new HachidoriException("The host returned an invalid upload chunk size.");
            for (var offset = 0; offset < archive.Length; offset += chunk)
                await send("hd_import_chunk", new() { ["token"] = token, ["offset"] = offset, ["data"] = Convert.ToBase64String(archive, offset, Math.Min(chunk, archive.Length - offset)) }, ct).ConfigureAwait(false);
            committing = true;
            var reply = await send("hd_import_commit", new() { ["token"] = token }, ct).ConfigureAwait(false);
            if (reply?["ok"]?.GetValue<bool>() != true) throw new HachidoriException(reply?["error"]?.ToString() ?? "The host did not confirm the image import.");
        }
        catch
        {
            if (!committing) try { using var c = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await send("hd_import_abort", new() { ["token"] = token }, c.Token).ConfigureAwait(false); } catch { }
            throw;
        }
    }
}

/// <summary>Local master store for NPC pictures; writes locally first, then rebuilds and replaces the host dictionary.</summary>
public sealed class NpcPictureLibrary(string directory, INpcPictureHost host, Func<NpcPicture, CancellationToken, Task<NpcPicture>>? normaliseLegacy = null)
{
    private const int KnownRevisionLimit = 32;
    private readonly SemaphoreSlim gate = new(1, 1);
    private string IndexPath => Path.Combine(directory, "index.json");

    public IReadOnlyList<HostDictionary> LegacyDictionaries => host.Dictionaries.Where(d => NpcImageDictionary.TryParseLegacyTitle(d.Title, out _, out _)).ToList();

    public IReadOnlyList<(string Expression, string Reading)> List() =>
        (ReadIndex()?["pictures"] as JsonArray ?? []).Select(n => (n?["expression"]?.GetValue<string>() ?? "", n?["reading"]?.GetValue<string>() ?? ""))
            .OrderBy(p => p.Item1, StringComparer.Ordinal).ThenBy(p => p.Item2, StringComparer.Ordinal).ToList();

    public bool Contains(string expression, string reading) => List().Any(p => p.Expression == expression && p.Reading == reading);
    public Task<NpcSaveResult> AddAsync(NpcPicture picture, bool replaceForeign, CancellationToken ct) => ChangeAsync(p => { p.RemoveAll(x => x.Matches(picture.Expression, picture.Reading)); p.Add(picture); }, replaceForeign, ct);
    public Task<NpcSaveResult> RemoveAsync(string expression, string reading, bool replaceForeign, CancellationToken ct) => ChangeAsync(p => p.RemoveAll(x => x.Matches(expression, reading)), replaceForeign, ct);
    public Task<NpcSaveResult> MergeLegacyAsync(bool replaceForeign, CancellationToken ct) => ChangeAsync(_ => { }, replaceForeign, ct);

    private async Task<NpcSaveResult> ChangeAsync(Action<List<NpcPicture>> change, bool replaceForeign, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (pictures, known) = Load();
            var snapshot = host.Dictionaries;
            var combined = snapshot.Where(d => d.Title == NpcImageDictionary.Title).ToList();
            if (!replaceForeign && combined.Any(d => d.Revision is not null && !known.Contains(d.Revision))) throw new NpcPictureConflictException(pictures.Count);

            var merged = new List<HostDictionary>();
            var legacy = snapshot.Where(d => NpcImageDictionary.TryParseLegacyTitle(d.Title, out _, out _)).ToList();
            if (legacy.Count > 0)
            {
                var gen = await host.GenerationAsync(ct).ConfigureAwait(false);
                foreach (var dict in legacy)
                {
                    NpcImageDictionary.TryParseLegacyTitle(dict.Title, out var expr, out var read);
                    var png = await host.MediaAsync(dict.Title, NpcImageDictionary.LegacyImagePath, gen, ct).ConfigureAwait(false);
                    if (png is null || !NpcImageDictionary.IsPng(png)) continue;
                    if (!pictures.Any(p => p.Matches(expr, read)))
                    {
                        var (w, h) = NpcImageDictionary.PngSize(png);
                        var pic = new NpcPicture(expr, read, png, w, h);
                        if (normaliseLegacy is not null) pic = await normaliseLegacy(pic, ct).ConfigureAwait(false);
                        pictures.Add(pic);
                    }
                    merged.Add(dict);
                }
            }

            change(pictures);
            if (pictures.Count > 0) known.Insert(0, NpcImageDictionary.Revision(pictures));
            Save(pictures, known);

            if (pictures.Count > 0) await NpcImageDictionary.UploadAsync(NpcImageDictionary.Build(pictures), host.ImportAsync, ct).ConfigureAwait(false);
            else foreach (var d in combined) await host.RemoveAsync(d, ct).ConfigureAwait(false);

            var removed = 0;
            foreach (var d in merged)
                try { await host.RemoveAsync(d, ct).ConfigureAwait(false); removed++; }
                catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Write("image", $"Could not remove a merged picture dictionary: {ex.Message}"); }
            return new(pictures.Count, removed, legacy.Count - removed);
        }
        finally { gate.Release(); }
    }

    private JsonObject? ReadIndex()
    {
        if (!File.Exists(IndexPath)) return null;
        try { return JsonNode.Parse(File.ReadAllText(IndexPath)) as JsonObject ?? throw new FormatException(); }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw new HachidoriException($"The NPC picture list is unreadable ({IndexPath}). Fix or delete it before saving pictures."); }
    }

    private (List<NpcPicture> Pictures, List<string> Known) Load()
    {
        var index = ReadIndex();
        var pictures = new List<NpcPicture>();
        foreach (var n in index?["pictures"] as JsonArray ?? [])
        {
            var file = Path.GetFileName(n?["file"]?.GetValue<string>() ?? "");
            var path = Path.Combine(directory, file);
            if (file.Length == 0 || !File.Exists(path)) throw new HachidoriException($"An NPC picture file is missing ({path}).");
            pictures.Add(new(n!["expression"]!.GetValue<string>(), n["reading"]!.GetValue<string>(), File.ReadAllBytes(path), n["width"]!.GetValue<int>(), n["height"]!.GetValue<int>()));
        }
        return (pictures, (index?["knownRevisions"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>().ToList());
    }

    private void Save(List<NpcPicture> pictures, List<string> known)
    {
        Directory.CreateDirectory(directory);
        foreach (var p in pictures) if (Path.Combine(directory, p.Hash + ".png") is var path && !File.Exists(path)) SafeIo.WriteAtomically(path, p.Png);
        var index = new JsonObject
        {
            ["version"] = 1,
            ["knownRevisions"] = new JsonArray(known.Distinct().Take(KnownRevisionLimit).Select(r => (JsonNode)r!).ToArray()),
            ["pictures"] = new JsonArray(pictures.Select(p => (JsonNode)new JsonObject { ["expression"] = p.Expression, ["reading"] = p.Reading, ["file"] = p.Hash + ".png", ["width"] = p.Width, ["height"] = p.Height }).ToArray()),
        };
        SafeIo.WriteAtomically(IndexPath, index.ToJsonString(new() { WriteIndented = true }));
        var referenced = pictures.Select(p => p.Hash + ".png").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(directory, "*.png")) if (!referenced.Contains(Path.GetFileName(f))) SafeIo.TryDeleteFile(f);
    }
}
