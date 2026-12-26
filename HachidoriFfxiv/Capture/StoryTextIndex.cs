namespace HachidoriFfxiv.Capture;

/// <summary>Where a line of story text is stored in the game's data.</summary>
public readonly record struct StoryLocation(string Sheet, uint Row, int Column);

/// <summary>What a story line's key says about it.</summary>
public static partial class StoryKey
{
    private static readonly string[] Expansions = ["ffxiv", "ex1", "ex2", "ex3", "ex4", "ex5"];

    [GeneratedRegex(@"^TEXT_(VOICEMAN_\d+)_([A-Z0-9]+)_")] private static partial Regex Voiced();

    /// <summary>A quest's sheet also holds its journal entries and objectives, which nobody says.</summary>
    public static bool IsSpoken(string key) => !key.Contains("_SEQ_", StringComparison.Ordinal) && !key.Contains("_TODO_", StringComparison.Ordinal);

    /// <summary>Where the Japanese voice of a cutscene line can be: its file is named after the key, in the folder of one expansion.</summary>
    public static IEnumerable<string> VoiceFiles(string key)
    {
        if (Voiced().Match(key) is not { Success: true } match) return [];
        string scene = match.Groups[1].Value.ToLowerInvariant(), id = match.Groups[2].Value.ToLowerInvariant();
        return Expansions.Select(expansion => $"cut/{expansion}/sound/voicem/{scene}/vo_{scene}_{id}_m_ja.scd");
    }
}

/// <summary>
/// Finds the game's own row for a line on screen. It keeps a hash and a position per line (14 bytes), not the text,
/// so the whole story takes about 5 MB.
/// </summary>
public sealed class StoryTextIndex
{
    private const uint Magic = 0x31495453; // "STI1"
    private const int ColumnShift = 28, MaxLines = 4_000_000;
    private const uint RowMask = (1u << ColumnShift) - 1;

    private readonly string[] sheets;
    private readonly ulong[] hashes;
    private readonly ushort[] sheetOf;
    private readonly uint[] rowOf;

    private StoryTextIndex(string[] sheets, ulong[] hashes, ushort[] sheetOf, uint[] rowOf) =>
        (this.sheets, this.hashes, this.sheetOf, this.rowOf) = (sheets, hashes, sheetOf, rowOf);

    public int Count => hashes.Length;

    /// <summary>Every row with this text. Common lines appear in several quests.</summary>
    public IReadOnlyList<StoryLocation> Find(string text)
    {
        if (Hash(text) is not { } hash) return [];
        var at = Array.BinarySearch(hashes, hash);
        if (at < 0) return [];
        while (at > 0 && hashes[at - 1] == hash) at--;
        var found = new List<StoryLocation>(1);
        for (; at < hashes.Length && hashes[at] == hash; at++) found.Add(new(sheets[sheetOf[at]], rowOf[at] & RowMask, (int)(rowOf[at] >> ColumnShift)));
        return found;
    }

    /// <summary>Of several rows with the same text, the one that continues <paramref name="previous"/>, else one from its sheet, else the first.</summary>
    public StoryLocation? Locate(string text, StoryLocation? previous)
    {
        var found = Find(text);
        if (found.Count == 0) return null;
        if (previous is not { } last) return found[0];
        var sameSheet = found.Where(f => f.Sheet == last.Sheet).ToList();
        return sameSheet.Count == 0 ? found[0] : sameSheet.MinBy(f => f.Row >= last.Row ? f.Row - (long)last.Row : 1_000_000L + last.Row - f.Row);
    }

    /// <summary>Hashes the text without any whitespace, because the game wraps lines to fit its boxes. Null for text too short to identify a line.</summary>
    public static ulong? Hash(string text)
    {
        const ulong offset = 14695981039346656037, prime = 1099511628211;
        var (hash, length) = (offset, 0);
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            hash = (hash ^ (byte)c) * prime;
            hash = (hash ^ (byte)(c >> 8)) * prime;
            length++;
        }
        return length < 2 ? null : hash;
    }

    public sealed class Builder
    {
        private readonly List<string> sheets = [];
        private readonly List<(ulong Hash, ushort Sheet, uint Row)> lines = [];

        public void AddSheet(string name) => sheets.Add(name);

        /// <summary>Adds a line of the sheet added last.</summary>
        public void Add(uint row, int column, string text)
        {
            if (sheets.Count is 0 or > ushort.MaxValue || row > RowMask || column is < 0 or > 15 || Hash(text) is not { } hash) return;
            lines.Add((hash, (ushort)(sheets.Count - 1), row | ((uint)column << ColumnShift)));
        }

        public StoryTextIndex Build()
        {
            // Ties keep the order they were read in.
            var ordered = lines.OrderBy(static l => l.Hash).ToArray();
            return new([.. sheets], Array.ConvertAll(ordered, static l => l.Hash), Array.ConvertAll(ordered, static l => l.Sheet), Array.ConvertAll(ordered, static l => l.Row));
        }
    }

    public void Save(Stream output, string gameVersion)
    {
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic); writer.Write(gameVersion); writer.Write(sheets.Length); writer.Write(hashes.Length);
        foreach (var sheet in sheets) writer.Write(sheet);
        writer.Write(MemoryMarshal.AsBytes<ulong>(hashes)); writer.Write(MemoryMarshal.AsBytes<ushort>(sheetOf)); writer.Write(MemoryMarshal.AsBytes<uint>(rowOf));
    }

    /// <summary>Reads a saved index, or null when it belongs to another game version or is damaged.</summary>
    public static StoryTextIndex? TryLoad(Stream input, string gameVersion)
    {
        try
        {
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != Magic || reader.ReadString() != gameVersion) return null;
            int sheetCount = reader.ReadInt32(), lineCount = reader.ReadInt32();
            if (sheetCount is < 0 or > ushort.MaxValue + 1 || lineCount is < 0 or > MaxLines) return null;
            var sheets = new string[sheetCount];
            for (var i = 0; i < sheetCount; i++) sheets[i] = reader.ReadString();
            var (hashes, sheetOf, rowOf) = (new ulong[lineCount], new ushort[lineCount], new uint[lineCount]);
            input.ReadExactly(MemoryMarshal.AsBytes(hashes.AsSpan())); input.ReadExactly(MemoryMarshal.AsBytes(sheetOf.AsSpan())); input.ReadExactly(MemoryMarshal.AsBytes(rowOf.AsSpan()));
            for (var i = 0; i < lineCount; i++) if (sheetOf[i] >= sheetCount || (i > 0 && hashes[i] < hashes[i - 1])) return null;
            return new(sheets, hashes, sheetOf, rowOf);
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or DecoderFallbackException) { return null; }
    }
}
