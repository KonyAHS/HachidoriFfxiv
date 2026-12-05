using System.IO.Compression;
using System.Security.Cryptography;

namespace HachidoriFfxiv;

/// <summary>Shared path-confinement, atomic I/O, bounded HTTP download, and bounded ZIP extraction utilities.</summary>
internal static class SafeIo
{
    public static string ConfinePath(string rootDirectory, string relativePath)
    {
        var root = Path.GetFullPath(rootDirectory);
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Path escapes target directory: {relativePath}");
        return full;
    }

    public static void WriteAtomically(string path, ReadOnlySpan<byte> bytes, bool flushToDisk = false)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                if (flushToDisk) fs.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    public static void WriteAtomically(string path, string utf8Text, bool flushToDisk = false) =>
        WriteAtomically(path, Encoding.UTF8.GetBytes(utf8Text), flushToDisk);

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    public static void TryDelete(string? path)
    {
        TryDeleteFile(path);
        TryDeleteDirectory(path);
    }

    public static async Task<(long Bytes, string? Sha256Hex)> DownloadToFileAsync(
        HttpClient http,
        string url,
        string destinationPath,
        long maxBytes,
        Func<Uri?, bool>? validateFinalUri = null,
        bool computeSha256 = false,
        Action<long, long?>? onProgress = null,
        string sizeLimitError = "Download exceeds maximum allowed size.",
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (http.DefaultRequestHeaders.UserAgent.Count == 0)
            req.Headers.UserAgent.ParseAdd("HachidoriFfxiv/2.0");
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (validateFinalUri is not null && !validateFinalUri(response.RequestMessage?.RequestUri))
            throw new InvalidOperationException("Refused redirect to an untrusted host.");
        var total = response.Content.Headers.ContentLength;
        if (total is > 0 && total.Value > maxBytes)
            throw new InvalidDataException(sizeLimitError);

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        using var sha = computeSha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var buffer = new byte[1 << 16];
        long readTotal = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            readTotal += read;
            if (readTotal > maxBytes)
                throw new InvalidDataException(sizeLimitError);
            sha?.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            onProgress?.Invoke(readTotal, total);
        }
        return (readTotal, sha is not null ? Convert.ToHexStringLower(sha.GetHashAndReset()) : null);
    }

    public static async Task<byte[]> ReadBoundedBytesAsync(
        HttpResponseMessage response,
        long maxBytes,
        string sizeLimitError = "Response exceeds maximum allowed size.",
        CancellationToken ct = default)
    {
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidDataException(sizeLimitError);
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException(sizeLimitError);
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static string ReadZipEntryUtf8Bounded(ZipArchiveEntry entry, long maxBytes)
    {
        if (entry.Length > maxBytes)
            throw new InvalidDataException($"ZIP entry '{entry.FullName}' exceeds {maxBytes} bytes.");
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        CopyStreamBounded(stream, ms, maxBytes, $"ZIP entry '{entry.FullName}' exceeds {maxBytes} bytes.");
        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static void CopyStreamBounded(Stream src, Stream dst, long maxBytes, string sizeLimitError)
    {
        var buffer = new byte[1 << 16];
        long total = 0;
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException(sizeLimitError);
            dst.Write(buffer, 0, read);
        }
    }

    public static int ExtractZipBounded(
        ZipArchive archive,
        string targetDirectory,
        int maxFiles,
        long maxFileBytes,
        long maxTotalBytes,
        Func<ZipArchiveEntry, string?>? mapRelativePath = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(targetDirectory);
        var files = 0;
        long totalBytes = 0;
        var buffer = new byte[1 << 16];

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/')) continue;
            var rel = mapRelativePath is not null ? mapRelativePath(entry) : entry.FullName;
            if (string.IsNullOrEmpty(rel)) continue;
            if (++files > maxFiles)
                throw new InvalidDataException($"Archive contains more than {maxFiles} files.");
            if (entry.Length > maxFileBytes)
                throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds size limit.");

            var dest = ConfinePath(targetDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
            if (Path.GetDirectoryName(dest) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            using var src = entry.Open();
            using var dst = File.Create(dest);
            long entryBytes = 0;
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryBytes += read;
                totalBytes += read;
                if (entryBytes > maxFileBytes || totalBytes > maxTotalBytes)
                    throw new InvalidDataException("Archive exceeds extracted size limit.");
                dst.Write(buffer, 0, read);
            }
        }
        return files;
    }
}
