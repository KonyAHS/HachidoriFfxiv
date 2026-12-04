using System.Buffers.Binary;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Scd;
using NVorbis;

namespace HachidoriFfxiv.Media;

/// <summary>Shared Ogg/Vorbis header, multi-channel downmix, and linear resampling helpers for SCD audio.</summary>
internal static class ScdAudio
{
    internal static bool IsOgg(ReadOnlySpan<byte> data) => data.Length >= 28 && data[..4].SequenceEqual("OggS"u8);

    internal static bool TryReadVorbisHeader(byte[]? oggData, out int sampleRate, out int channels, out long totalSamples)
    {
        (sampleRate, channels, totalSamples) = (0, 0, 0);
        if (oggData is null || !IsOgg(oggData)) return false;
        using var ms = new MemoryStream(oggData, writable: false);
        using var reader = new VorbisReader(ms, closeOnDispose: false);
        (sampleRate, channels, totalSamples) = (reader.SampleRate, reader.Channels, reader.TotalSamples);
        return sampleRate > 0 && channels > 0 && totalSamples > 0;
    }

    internal static void DownmixInterleaved(ReadOnlySpan<float> interleaved, int frames, int channels, Span<float> dst)
    {
        var inv = 1f / channels;
        for (var f = 0; f < frames; f++) { float sum = 0; var b = f * channels; for (var c = 0; c < channels; c++) sum += interleaved[b + c]; dst[f] = sum * inv; }
    }

    internal static void ResampleLinear(ReadOnlySpan<float> src, int srcRate, Span<float> dst, int dstRate)
    {
        if (src.Length == 0 || dst.Length == 0) return;
        double step = (double)srcRate / dstRate; int last = src.Length - 1;
        for (var i = 0; i < dst.Length; i++) { var pos = i * step; var idx = (int)pos; dst[i] = idx >= last ? src[last] : src[idx] + (src[idx + 1] - src[idx]) * (float)(pos - idx); }
    }

    internal static float[] ResampleExact(ReadOnlySpan<float> src, int srcRate, int dstLength, int dstRate) { var dst = new float[dstLength]; ResampleLinear(src, srcRate, dst, dstRate); return dst; }
}

/// <summary>Decodes FFXIV voice ScdFile entries directly to mono float PCM (MS-ADPCM, Ogg Vorbis, or MP3).</summary>
public static class ScdVoiceExtractor
{
    private static readonly int[] AdaptationTable = [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];
    private static readonly short[] DefaultCoefs = [256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232];

    public static unsafe (float[] Samples, int SampleRate)? TryDecode(ScdFile scd)
    {
        if (scd.AudioDataCount <= 0) return null;
        try
        {
            var audio = scd.GetAudio(0);
            var (desc, data) = (audio.AudioBasicDesc, audio.AudioData);
            if (data is not { Length: > 0 }) return null;
            switch (desc.Format)
            {
                case AudioFormat.OggVorbis: return DecodeOggVorbis(data);
                case AudioFormat.MsAdpcm when audio.AudioDataHeader is AdpcmWaveFormat adpcm:
                    int channels = adpcm.Channels > 0 ? adpcm.Channels : (int)desc.Channel, rate = adpcm.SamplesPerSec > 0 ? (int)adpcm.SamplesPerSec : (int)desc.Rate, coefCount = Math.Clamp((int)adpcm.NumCoef, 0, 7);
                    Span<short> coefs = stackalloc short[14];
                    if (coefCount > 0) for (var i = 0; i < coefCount * 2; i++) coefs[i] = adpcm.Coef[i]; else { DefaultCoefs.CopyTo(coefs); coefCount = 7; }
                    return DecodeMsAdpcm(data, channels, adpcm.BlockAlign, adpcm.SamplesPerBlock, coefs[..(coefCount * 2)]) is { Length: > 0 } samples && rate > 0 ? (samples, rate) : null;
                case AudioFormat.Mp3: return AudioClips.DecodeAudio(data);
                default: return null;
            }
        }
        catch { return null; }
    }

    public static (float[] Samples, int SampleRate)? DecodeOggVorbis(byte[] oggData)
    {
        if (!ScdAudio.IsOgg(oggData)) return null;
        using var ms = new MemoryStream(oggData, writable: false);
        using var reader = new VorbisReader(ms, closeOnDispose: false);
        int sr = reader.SampleRate, ch = reader.Channels;
        if (sr <= 0 || ch <= 0) return null;
        var (chunk, mono) = (new float[4096 * ch], new List<float>(reader.TotalSamples is > 0 and < 48000 * 120 ? (int)reader.TotalSamples : 48000));
        for (int read; (read = reader.ReadSamples(chunk, 0, chunk.Length)) > 0;)
        {
            int frames = read / ch, start = mono.Count;
            CollectionsMarshal.SetCount(mono, start + frames);
            ScdAudio.DownmixInterleaved(chunk, frames, ch, CollectionsMarshal.AsSpan(mono).Slice(start, frames));
        }
        return mono.Count > 0 ? (mono.ToArray(), sr) : null;
    }

    public static float[]? DecodeMsAdpcm(ReadOnlySpan<byte> data, int channels, int blockAlign, int samplesPerBlock, ReadOnlySpan<short> coefs)
    {
        if (data.Length == 0 || channels is < 1 or > 2 || blockAlign < 7 * channels) return null;
        var coefTable = coefs.Length >= 2 ? coefs : DefaultCoefs;
        var numCoefs = coefTable.Length / 2;
        if (numCoefs <= 0) return null;
        int headerBytes = 7 * channels, maxInBlock = 2 + ((blockAlign - headerBytes) * 2) / channels, targetPerBlock = samplesPerBlock > 0 ? Math.Min(samplesPerBlock, maxInBlock) : maxInBlock;
        var output = new List<float>(((data.Length + blockAlign - 1) / blockAlign) * Math.Max(2, targetPerBlock));
        Span<int> c1 = stackalloc int[2], c2 = stackalloc int[2], delta = stackalloc int[2], s1 = stackalloc int[2], s2 = stackalloc int[2];
        var invCh = 1f / (channels * 32768f);

        for (var offset = 0; offset + headerBytes <= data.Length; offset += blockAlign)
        {
            var block = data.Slice(offset, Math.Min(blockAlign, data.Length - offset));
            var pos = 0;
            for (var c = 0; c < channels; c++) { var p = Math.Clamp((int)block[pos++], 0, numCoefs - 1); c1[c] = coefTable[p * 2]; c2[c] = coefTable[p * 2 + 1]; }
            for (var c = 0; c < channels; c++) { delta[c] = BinaryPrimitives.ReadInt16LittleEndian(block.Slice(pos, 2)); pos += 2; }
            for (var c = 0; c < channels; c++) { s1[c] = BinaryPrimitives.ReadInt16LittleEndian(block.Slice(pos, 2)); pos += 2; }
            for (var c = 0; c < channels; c++) { s2[c] = BinaryPrimitives.ReadInt16LittleEndian(block.Slice(pos, 2)); pos += 2; }

            float sum2 = 0, sum1 = 0; for (var c = 0; c < channels; c++) { sum2 += s2[c]; sum1 += s1[c]; }
            output.Add(sum2 * invCh); output.Add(sum1 * invCh);

            int emitted = 2, ch = 0; float acc = 0;
            while (pos < block.Length && emitted < targetPerBlock)
            {
                var b = block[pos++];
                for (var shift = 4; shift >= 0 && emitted < targetPerBlock; shift -= 4)
                {
                    var nib = (b >> shift) & 0x0F;
                    var pred = Math.Clamp(((s1[ch] * c1[ch]) + (s2[ch] * c2[ch])) / 256 + (nib >= 8 ? nib - 16 : nib) * delta[ch], short.MinValue, short.MaxValue);
                    (s2[ch], s1[ch], delta[ch]) = (s1[ch], pred, Math.Max(16, (AdaptationTable[nib] * delta[ch]) / 256));
                    acc += pred;
                    if (++ch == channels) { output.Add(acc * invCh); acc = 0; ch = 0; emitted++; }
                }
            }
        }
        return output.Count > 0 ? output.ToArray() : null;
    }
}
