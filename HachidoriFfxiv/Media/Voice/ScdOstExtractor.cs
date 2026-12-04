using System.Buffers.Binary;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Scd;
using NVorbis;

namespace HachidoriFfxiv.Media;

public sealed record BgmSnapshot(
    string FilePath, uint SoundNumber, double ElapsedSeconds, long CapturedAtTicks,
    bool FromEngineClock, bool Muted, float MusicVolume = 1f, float VoiceVolume = 1f)
{
    public string DisplayName => Path.GetFileNameWithoutExtension(FilePath);
}

public readonly record struct BgmSceneEntry(ushort BgmId, ushort PlayingBgmId);

/// <summary>Resolves the highest-priority active BGM path from FFXIV's BGMSystem.Scenes array.</summary>
public static class BgmSceneSelector
{
    public static bool IsNullBgm(string path) => path.EndsWith("BGM_Null.scd", StringComparison.OrdinalIgnoreCase);

    public static (string? ActivePath, bool ExplicitSilence, HashSet<string>? OverriddenPaths) Select(
        ReadOnlySpan<BgmSceneEntry> scenes, Func<ushort, string?> resolvePath)
    {
        string? activePath = null;
        var explicitSilence = false;
        HashSet<string>? overriddenPaths = null;

        for (var i = 0; i < scenes.Length; i++)
        {
            var scene = scenes[i];
            if (scene.BgmId == 0 || scene.PlayingBgmId is 0 or 9999) continue;
            var path = resolvePath(scene.PlayingBgmId);
            if (activePath is null && !explicitSilence)
            {
                if (scene.PlayingBgmId == 1 || string.IsNullOrEmpty(path) || IsNullBgm(path)) explicitSilence = true;
                else activePath = path;
            }
            else if (!string.IsNullOrEmpty(path) && !IsNullBgm(path) && !string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase))
                (overriddenPaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
        }
        return (activePath, explicitSilence, overriddenPaths);
    }
}

public sealed class CachedOstTrack
{
    public required string FilePath { get; init; }
    public required uint SoundNumber { get; init; }
    public required byte[] OggData { get; init; }
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required long TotalSamples { get; init; }
    public required long LoopStartSample { get; init; }
    public required long LoopEndSample { get; init; }
    public bool Loops => LoopEndSample > LoopStartSample && LoopEndSample <= TotalSamples;
}

/// <summary>Extracts clean, loop-aware BGM slices directly from FFXIV .scd game files (Ogg Vorbis).</summary>
public static class ScdOstExtractor
{
    public static CachedOstTrack? LoadFromScd(ScdFile scd, string filePath, uint soundNumber = 0)
    {
        if (scd.AudioDataCount <= 0) return null;
        var audioIndex = ResolveAudioIndex(scd, soundNumber);
        if ((uint)audioIndex >= (uint)scd.AudioDataCount) audioIndex = 0;
        var audio = scd.GetAudio(audioIndex);
        if (audio.AudioBasicDesc.Format != AudioFormat.OggVorbis || !ScdAudio.TryReadVorbisHeader(audio.AudioData, out var sr, out var ch, out var total))
            return null;
        var (loopStart, loopEnd) = ResolveLoopPoints(audio, total, sr);
        return new CachedOstTrack { FilePath = filePath, SoundNumber = soundNumber, OggData = audio.AudioData!, SampleRate = sr, Channels = ch, TotalSamples = total, LoopStartSample = loopStart, LoopEndSample = loopEnd };
    }

    public static CachedOstTrack? FromOggData(string filePath, byte[] oggData, long loopStartSample = 0, long loopEndSample = 0)
    {
        if (!ScdAudio.TryReadVorbisHeader(oggData, out var sr, out var ch, out var total)) return null;
        var clampedEnd = loopEndSample > 0 ? Math.Min(loopEndSample, total) : 0;
        return new CachedOstTrack { FilePath = filePath, SoundNumber = 0, OggData = oggData, SampleRate = sr, Channels = ch, TotalSamples = total, LoopStartSample = Math.Clamp(loopStartSample, 0, clampedEnd), LoopEndSample = clampedEnd };
    }

    public static long ResolveStartSample(long requestedSample, long totalSamples, long loopStartSample, long loopEndSample)
    {
        if (totalSamples <= 0) return -1;
        if (requestedSample < 0) requestedSample = 0;
        if (loopEndSample > loopStartSample && loopEndSample <= totalSamples)
            return requestedSample >= loopEndSample ? loopStartSample + ((requestedSample - loopStartSample) % (loopEndSample - loopStartSample)) : requestedSample;
        return requestedSample < totalSamples ? requestedSample : -1;
    }

    public static float[]? ExtractSlice(CachedOstTrack track, double startSeconds, int outputSamples, int outputRate = 48000)
    {
        if (outputSamples <= 0 || outputRate <= 0 || track.SampleRate <= 0 || track.Channels <= 0 || track.TotalSamples <= 0) return null;
        var startSample = ResolveStartSample((long)Math.Round(Math.Max(0.0, startSeconds) * track.SampleRate), track.TotalSamples, track.LoopStartSample, track.LoopEndSample);
        if (startSample < 0) return null;

        var srcNeeded = Math.Max(1, (int)Math.Ceiling(outputSamples * (double)track.SampleRate / outputRate) + 2);
        var monoSrc = new float[srcNeeded];
        var written = 0;

        using var ms = new MemoryStream(track.OggData, writable: false);
        using var reader = new VorbisReader(ms, closeOnDispose: false);
        var channels = reader.Channels;
        var chunk = new float[4096 * channels];
        var loopLimit = track.Loops ? track.LoopEndSample : track.TotalSamples;
        reader.SamplePosition = Math.Clamp(startSample, 0, Math.Max(0, track.TotalSamples - 1));

        for (var wrapCount = 0; written < srcNeeded;)
        {
            var framesUntilLimit = (int)Math.Min(srcNeeded - written, Math.Max(0, loopLimit - reader.SamplePosition));
            if (framesUntilLimit <= 0)
            {
                if (!track.Loops || ++wrapCount > 8) break;
                reader.SamplePosition = track.LoopStartSample;
                continue;
            }
            var readSamples = reader.ReadSamples(chunk, 0, Math.Min(chunk.Length, framesUntilLimit * channels));
            if (readSamples <= 0)
            {
                if (!track.Loops || ++wrapCount > 8) break;
                reader.SamplePosition = track.LoopStartSample;
                continue;
            }
            var frames = Math.Min(readSamples / channels, srcNeeded - written);
            ScdAudio.DownmixInterleaved(chunk, frames, channels, monoSrc.AsSpan(written, frames));
            written += frames;
        }
        if (written == 0) return null;
        if (track.SampleRate == outputRate)
        {
            var exact = new float[outputSamples];
            Array.Copy(monoSrc, 0, exact, 0, Math.Min(outputSamples, monoSrc.Length));
            return exact;
        }
        return ScdAudio.ResampleExact(monoSrc, track.SampleRate, outputSamples, outputRate);
    }

    internal static float[] ResampleExact(ReadOnlySpan<float> src, int srcRate, int dstLength, int dstRate) =>
        ScdAudio.ResampleExact(src, srcRate, dstLength, dstRate);

    internal static long OggGranuleAtOffset(ReadOnlySpan<byte> oggData, int offset) =>
        offset >= 0 && offset + 14 <= oggData.Length && oggData.Slice(offset, 4).SequenceEqual("OggS"u8)
            ? BinaryPrimitives.ReadInt64LittleEndian(oggData.Slice(offset + 6, 8))
            : -1;

    private static (long Start, long End) ResolveLoopPoints(ScdFile.Audio audio, long totalSamples, int sampleRate)
    {
        if (audio.MarkerChunkHeader is { } m && m.SampleLoopEndPos > m.SampleLoopStartPos && m.SampleLoopStartPos >= 0 && m.SampleLoopEndPos <= totalSamples)
            return (m.SampleLoopStartPos, m.SampleLoopEndPos);
        var desc = audio.AudioBasicDesc;
        if (desc.LoopEnd <= desc.LoopStart) return (0, 0);
        var oggHeaderSize = audio.AudioDataHeader is OggVorbisSeekTableHeader sh ? sh.OggHeaderSize : 0u;
        var step = audio.AudioDataHeader is OggVorbisSeekTableHeader h && h.Step > 0f ? h.Step : 0.1f;
        var loopStart = desc.LoopStart == 0 ? 0 : ResolveByteOffsetToSample(audio.AudioData, audio.SeekTable, desc.LoopStart, oggHeaderSize, step, sampleRate, totalSamples);
        var loopEnd = desc.LoopEnd >= desc.Size ? totalSamples : ResolveByteOffsetToSample(audio.AudioData, audio.SeekTable, desc.LoopEnd, oggHeaderSize, step, sampleRate, totalSamples);
        if (loopStart < 0) loopStart = 0;
        if (loopEnd <= loopStart || loopEnd > totalSamples) loopEnd = totalSamples;
        return loopEnd > loopStart ? (loopStart, loopEnd) : (0, 0);
    }

    private static long ResolveByteOffsetToSample(byte[] oggData, uint[]? seekTable, uint byteOffset, uint oggHeaderSize, float stepSeconds, int sampleRate, long totalSamples)
    {
        var pageOffset = (long)byteOffset + oggHeaderSize;
        if (pageOffset >= 0 && pageOffset + 14 <= oggData.Length)
        {
            var granule = OggGranuleAtOffset(oggData, (int)pageOffset);
            if (granule >= 0 && granule <= totalSamples) return granule;
        }
        if (seekTable is { Length: > 0 })
        {
            var idx = Array.BinarySearch(seekTable, byteOffset);
            if (idx < 0) idx = ~idx;
            return Math.Clamp((long)Math.Round(idx * (double)stepSeconds * sampleRate), 0, totalSamples);
        }
        return 0;
    }

    private static int ResolveAudioIndex(ScdFile scd, uint soundNumber)
    {
        if (scd.AudioDataCount <= 1 || scd.SoundDataCount <= 0) return 0;
        try
        {
            var sound = scd.GetSound((int)Math.Min(soundNumber, (uint)(scd.SoundDataCount - 1)));
            if (sound.TrackInfos is TrackInfo[] { Length: > 0 } tracks) return tracks[0].AudioDataIndex;
            if (sound.TrackInfos is RandomTrackInfo[] { Length: > 0 } rand) return rand[0].BaseInfo.AudioDataIndex;
        }
        catch { }
        return 0;
    }
}

/// <summary>Small thread-safe LRU cache of recently decoded BGM SCD tracks.</summary>
public sealed class OstTrackCache
{
    private readonly LruCache<(string Path, uint Sound), CachedOstTrack> cache;

    public OstTrackCache(int maxEntries = 3) { var cap = Math.Max(1, maxEntries); cache = new(() => cap); }

    public CachedOstTrack? GetOrAdd(string filePath, uint soundNumber, Func<CachedOstTrack?> loader)
    {
        var key = (filePath.ToLowerInvariant(), soundNumber);
        if (cache.TryGet(key, out var hit)) return hit;
        var loaded = loader();
        if (loaded is null) return null;
        cache.Set(key, loaded);
        return loaded;
    }
}
