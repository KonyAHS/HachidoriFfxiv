namespace HachidoriFfxiv.Offline;

/// <summary>Native wrapper around hdw_native.dll (single non-reentrant global instance; every call holds <see cref="Gate"/>).</summary>
public sealed unsafe class NativeEngine : IDisposable
{
    public const string LibraryName = "hdw_native.dll";
    public enum Kind { Term = 0, Frequency = 1, Pitch = 2, Kanji = 3 }

    private readonly nint library;
    private readonly delegate* unmanaged[Cdecl]<byte*> lastError, tags, styles, mediaData;
    private readonly delegate* unmanaged[Cdecl]<void> reset;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, int> addDict;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, byte*, byte*> lookup;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, byte*> segment;
    private readonly delegate* unmanaged[Cdecl]<byte*, byte*> kanji;
    private readonly delegate* unmanaged[Cdecl]<byte*, byte*, int> media;
    private readonly delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*> import;
    private bool disposed;

    public NativeEngine(string path)
    {
        library = NativeLibrary.Load(path);
        try
        {
            lastError = (delegate* unmanaged[Cdecl]<byte*>)Export("hdw_last_error");
            reset = (delegate* unmanaged[Cdecl]<void>)Export("hdw_reset");
            addDict = (delegate* unmanaged[Cdecl]<byte*, int, int, int, int>)Export("hdw_add_dict");
            lookup = (delegate* unmanaged[Cdecl]<byte*, int, int, byte*, byte*>)Export("hdw_lookup");
            segment = (delegate* unmanaged[Cdecl]<byte*, int, byte*, byte*>)Export("hdw_segment");
            kanji = (delegate* unmanaged[Cdecl]<byte*, byte*>)Export("hdw_kanji");
            tags = (delegate* unmanaged[Cdecl]<byte*>)Export("hdw_tags");
            styles = (delegate* unmanaged[Cdecl]<byte*>)Export("hdw_styles");
            media = (delegate* unmanaged[Cdecl]<byte*, byte*, int>)Export("hdw_media");
            mediaData = (delegate* unmanaged[Cdecl]<byte*>)Export("hdw_media_data");
            import = (delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*>)Export("hdw_import");
            if (((delegate* unmanaged[Cdecl]<int>)Export("hdw_native_init"))() != 1)
                DiagnosticLog.Milestone("offline", "hdw_native could not switch CRT paths to UTF-8; non-ASCII profile paths may not open on this OS/Wine build.");
            Version = NativeVersion.Parse(Utf8(((delegate* unmanaged[Cdecl]<byte*>)Export("hdw_native_version"))()));
        }
        catch { NativeLibrary.Free(library); throw; }
    }

    public static NativeEngine LoadFrom(string directory) => new(Path.Combine(directory, LibraryName));
    public object Gate { get; } = new();
    public NativeVersion Version { get; }
    private nint Export(string name) => NativeLibrary.GetExport(library, name);

    public void Reset() { lock (Gate) { ThrowIfDisposed(); reset(); } }

    public string? AddDictionary(string path, Kind kind)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            fixed (byte* p = Utf8Z(path))
                return addDict(p, (int)kind, 0, 0) == 1 ? null : Utf8(lastError()) is { Length: > 0 } err ? err : "the engine rejected the dictionary";
        }
    }

    public string Lookup(string text, int maxResults, int scanLength, string optionsJson) =>
        Call("hdw_lookup", () => { fixed (byte* t = Utf8Z(text)) fixed (byte* o = Utf8Z(optionsJson)) return Utf8(lookup(t, maxResults, scanLength, o)); });

    public string Segment(string text, int scanLength, string optionsJson) =>
        Call("hdw_segment", () => { fixed (byte* t = Utf8Z(text)) fixed (byte* o = Utf8Z(optionsJson)) return Utf8(segment(t, scanLength, o)); });

    public string Kanji(string character) =>
        Call("hdw_kanji", () => { fixed (byte* c = Utf8Z(character)) return Utf8(kanji(c)); });

    public string Tags() => Call("hdw_tags", () => Utf8(tags()));
    public string Styles() => Call("hdw_styles", () => Utf8(styles()));

    public byte[]? Media(string dictionary, string path) =>
        Call("hdw_media", () =>
        {
            fixed (byte* d = Utf8Z(dictionary)) fixed (byte* p = Utf8Z(path))
            {
                var length = media(d, p);
                return length > 0 && mediaData() is var data && data != null ? new ReadOnlySpan<byte>(data, length).ToArray() : null;
            }
        });

    public JsonObject Import(string archive, string outDirectory)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            fixed (byte* a = Utf8Z(archive)) fixed (byte* o = Utf8Z(outDirectory))
                return JsonNode.Parse(Utf8(import(a, o, 0))) as JsonObject ?? new JsonObject();
        }
    }

    private T Call<T>(string name, Func<T> call)
    {
        lock (Gate)
        {
            ThrowIfDisposed();
            var result = call();
            if (Utf8(lastError()) is { Length: > 0 } error) throw new OfflineEngineException($"{name} failed: {error}");
            return result;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    internal static byte[] Utf8Z(string value)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }

    private static string Utf8(byte* value) => value == null ? string.Empty : Marshal.PtrToStringUTF8((nint)value) ?? string.Empty;

    public void Dispose()
    {
        lock (Gate) { if (disposed) return; disposed = true; reset(); NativeLibrary.Free(library); }
    }
}

public sealed record NativeVersion(string Hachidori, string HachidoriCommit, string HoshidictsCommit, int DictionaryFormat)
{
    public static NativeVersion Parse(string json)
    {
        var n = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        return new(n["hachidori"]?.ToString() ?? "unknown", n["hachidoriCommit"]?.ToString() ?? "unknown", n["hoshidictsCommit"]?.ToString() ?? "unknown",
            n["dictionaryFormat"] is JsonValue v && v.TryGetValue<int>(out var f) ? f : 0);
    }

    public string Short => $"Hachidori {Hachidori} engine (hoshidicts {HoshidictsCommit[..Math.Min(7, HoshidictsCommit.Length)]})";
}

public sealed class OfflineEngineException(string message) : Exception(message) { public bool Permanent { get; init; } }
