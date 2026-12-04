using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;
using HachidoriFfxiv.Audio;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace HachidoriFfxiv.Media;

/// <summary>How background music (BGM) is mixed with FFXIV voice lines on mined cards.</summary>
public enum VoiceBgmMixMode { MatchInGame, CustomOstMix, VoiceOnly }

/// <summary>Voice-line clips: detection, trimming, levelling, OST mixing, and Ogg Opus encoding.</summary>
public static class AudioClips
{
    internal const int FramesPerSecond = 50;
    internal const int VoiceOnsetFrames = 75;
    internal const float OstPreRollSeconds = 0.35f;
    internal const float OstPostRollSeconds = 0.45f;
    internal const float InGameEqualSliderOstLevel = 0.45f;
    private const int VoicePauseFrames = 60;
    private const float OstFadeInSeconds = 0.25f;
    private const float OstFadeOutSeconds = 0.40f;

    public static float[] FrameLevels(ReadOnlySpan<float> samples, int sampleRate)
    {
        var frame = Math.Max(1, sampleRate / FramesPerSecond);
        var count = samples.Length / frame;
        var levels = new float[count];
        var vecLen = Vector<float>.Count;
        for (var f = 0; f < count; f++)
        {
            var slice = samples.Slice(f * frame, frame);
            double sum = 0;
            var i = 0;
            if (Vector.IsHardwareAccelerated && slice.Length >= vecLen)
            {
                var vSum = Vector<float>.Zero;
                for (; i <= slice.Length - vecLen; i += vecLen) { var v = new Vector<float>(slice.Slice(i, vecLen)); vSum += v * v; }
                sum = Vector.Sum(vSum);
            }
            for (; i < slice.Length; i++) sum += slice[i] * slice[i];
            levels[f] = (float)Math.Sqrt(sum / frame);
        }
        return levels;
    }

    private static float Percentile(float[] values, float p)
    {
        if (values.Length == 0) return 0;
        Span<float> sorted = values.Length <= 512 ? stackalloc float[values.Length] : new float[values.Length];
        values.AsSpan().CopyTo(sorted);
        sorted.Sort();
        return sorted[Math.Clamp((int)(p * (sorted.Length - 1)), 0, sorted.Length - 1)];
    }

    internal static (int Start, int End, bool Finished)? FindVoice(float[] before, ReadOnlySpan<float> levels, float ratio)
    {
        float baseline = Percentile(before, 0.5f), loudBg = Percentile(before, 0.9f);
        var onsetLevel = Math.Max(0.01f, Math.Max(baseline * ratio, loudBg * 1.15f));
        var speechLevel = Math.Max(0.006f, Math.Max(baseline * 1.2f, loudBg * 1.05f));
        const int sustained = 3;
        int run = 0, start = -1;
        for (var i = 0; i < Math.Min(levels.Length, VoiceOnsetFrames); i++)
        {
            run = levels[i] >= onsetLevel ? run + 1 : 0;
            if (run == sustained) { start = i + 1 - run; break; }
        }
        if (start < 0) return null;

        var end = start + sustained;
        var leadIn = Math.Max(0, start - FramesPerSecond / 5);
        while (start > leadIn && levels[start - 1] >= speechLevel) start--;
        for (var i = end; i < levels.Length; i++)
        {
            run = levels[i] >= speechLevel ? run + 1 : 0;
            if (run >= sustained) end = i + 1;
            if (run == 0 && i + 1 - end >= VoicePauseFrames) return (start, end, true);
        }
        return (start, end, false);
    }

    public static float[] Trim(float[] samples, int sampleRate, float padSeconds = 0.15f)
    {
        var levels = FrameLevels(samples, sampleRate);
        if (levels.Length == 0) return samples;
        var threshold = Math.Max(0.006f, Percentile(levels, 0.95f) * 0.12f);
        var first = Array.FindIndex(levels, l => l >= threshold);
        var last = Array.FindLastIndex(levels, l => l >= threshold);
        if (first < 0) return samples;
        var frame = Math.Max(1, sampleRate / FramesPerSecond);
        var pad = (int)(sampleRate * padSeconds);
        return samples[Math.Max(0, first * frame - pad)..Math.Min(samples.Length, (last + 1) * frame + pad)];
    }

    public static float[] Normalize(float[] samples)
    {
        var peak = FindPeak(samples);
        if (peak <= 0) return samples;
        var result = new float[samples.Length];
        ScaleInto(samples, result, Math.Min(4f, 0.891f / peak));
        return result;
    }

    internal static float FindPeak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        int i = 0, vecLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && samples.Length >= vecLen)
        {
            var vMax = Vector<float>.Zero;
            for (; i <= samples.Length - vecLen; i += vecLen)
                vMax = Vector.Max(vMax, Vector.Abs(new Vector<float>(samples.Slice(i, vecLen))));
            for (var k = 0; k < vecLen; k++) peak = Math.Max(peak, vMax[k]);
        }
        for (; i < samples.Length; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
        return peak;
    }

    private static void ScaleInto(ReadOnlySpan<float> src, Span<float> dst, float gain)
    {
        int i = 0, vecLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && src.Length >= vecLen)
        {
            var vGain = new Vector<float>(gain);
            for (; i <= src.Length - vecLen; i += vecLen)
                (new Vector<float>(src.Slice(i, vecLen)) * vGain).CopyTo(dst.Slice(i, vecLen));
        }
        for (; i < src.Length; i++) dst[i] = src[i] * gain;
    }

    public static byte[] EncodeOpus(float[] samples, int sampleRate, int bitrate = 48000)
    {
        using var output = new MemoryStream();
        var encoder = OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = bitrate;
        var ogg = new OpusOggWriteStream(encoder, output, null, sampleRate, 5, true);
        ogg.WriteSamples(samples, 0, samples.Length);
        ogg.Finish();
        return output.ToArray();
    }

    public static (float[] Samples, int SampleRate) DecodeWav(byte[] wav)
    {
        using var reader = new WaveFileReader(new MemoryStream(wav));
        return ReadAllMono(reader.ToSampleProvider());
    }

    public static (float[] Samples, int SampleRate)? DecodeAudio(byte[] data)
    {
        if (data.Length < 4) return null;
        if (Extension(data) == "wav") return DecodeWav(data);
        try { using var stream = PronunciationDecoder.Open(data); return ReadAllMono(stream.ToSampleProvider()); }
        catch { return null; }
    }

    private static (float[] Samples, int SampleRate) ReadAllMono(ISampleProvider provider)
    {
        if (provider.WaveFormat.Channels == 2) provider = new StereoToMonoSampleProvider(provider);
        else if (provider.WaveFormat.Channels > 2) throw new InvalidDataException("Only mono and stereo TTS audio is supported.");
        var rate = provider.WaveFormat.SampleRate;
        var buffer = new float[rate];
        var list = new List<float>(rate * 2);
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            var start = list.Count;
            CollectionsMarshal.SetCount(list, start + read);
            buffer.AsSpan(0, read).CopyTo(CollectionsMarshal.AsSpan(list).Slice(start, read));
        }
        return (list.ToArray(), rate);
    }

    public static float[] Resample(float[] samples, int srcRate, int dstRate) =>
        samples.Length == 0 || srcRate <= 0 || dstRate <= 0 || srcRate == dstRate
            ? samples
            : ScdAudio.ResampleExact(samples, srcRate, Math.Max(1, (int)Math.Round(samples.Length * (double)dstRate / srcRate)), dstRate);

    public static float ComputeInGameOstLevel(float musicVolume, float voiceVolume, bool bgmMuted)
    {
        if (bgmMuted || !float.IsFinite(musicVolume) || musicVolume <= 0.001f) return 0f;
        var effectiveVoice = float.IsFinite(voiceVolume) ? Math.Clamp(voiceVolume, 0.1f, 1f) : 1f;
        return Math.Clamp(Math.Clamp(musicVolume, 0f, 1f) / effectiveVoice * InGameEqualSliderOstLevel, 0.02f, 1.0f);
    }

    public static (float[] Speech, int PreSamples, int PostSamples, int TotalSamples) PrepareTtsForOst(
        float[] ttsSamples, int ttsRate, int outputRate = 48000, float preRollSeconds = OstPreRollSeconds, float postRollSeconds = OstPostRollSeconds) =>
        PrepareSpeechForOst(ttsSamples, ttsRate, outputRate, preRollSeconds, postRollSeconds, trim: true);

    public static (float[] Speech, int PreSamples, int PostSamples, int TotalSamples) PrepareVoiceForOst(
        float[] voiceSamples, int voiceRate, int outputRate = 48000, float preRollSeconds = OstPreRollSeconds, float postRollSeconds = OstPostRollSeconds) =>
        PrepareSpeechForOst(voiceSamples, voiceRate, outputRate, preRollSeconds, postRollSeconds, trim: false);

    private static (float[] Speech, int PreSamples, int PostSamples, int TotalSamples) PrepareSpeechForOst(
        float[] samples, int rate, int outputRate, float preRollSeconds, float postRollSeconds, bool trim)
    {
        var speech = Resample(trim ? Trim(samples, rate, padSeconds: 0.08f) : samples, rate, outputRate);
        int pre = Math.Max(0, (int)Math.Round(preRollSeconds * outputRate)), post = Math.Max(0, (int)Math.Round(postRollSeconds * outputRate));
        return (speech, pre, post, pre + speech.Length + post);
    }

    public static (float[] Samples, bool MixedOst) MixTtsWithOst(
        float[] ttsSamples, int ttsRate, float[] ostSamples48k, float ostVolume, int outputRate = 48000, float preRollSeconds = OstPreRollSeconds, float postRollSeconds = OstPostRollSeconds) =>
        MixPreparedSpeechWithOst(ttsSamples, ttsRate, PrepareTtsForOst(ttsSamples, ttsRate, outputRate, preRollSeconds, postRollSeconds), ostSamples48k, ostVolume, outputRate, trimFallback: true);

    public static (float[] Samples, bool MixedOst) MixVoiceWithOst(
        float[] voiceSamples, int voiceRate, float[] ostSamples48k, float ostVolume, int outputRate = 48000, float preRollSeconds = OstPreRollSeconds, float postRollSeconds = OstPostRollSeconds) =>
        MixPreparedSpeechWithOst(voiceSamples, voiceRate, PrepareVoiceForOst(voiceSamples, voiceRate, outputRate, preRollSeconds, postRollSeconds), ostSamples48k, ostVolume, outputRate, trimFallback: false);

    internal static (float[] Samples, bool MixedOst) MixPreparedTtsWithOst(
        float[] rawTtsSamples, int rawTtsRate, (float[] Speech, int PreSamples, int PostSamples, int TotalSamples) prepared, float[] ostSamples48k, float ostVolume, int outputRate = 48000) =>
        MixPreparedSpeechWithOst(rawTtsSamples, rawTtsRate, prepared, ostSamples48k, ostVolume, outputRate, trimFallback: true);

    internal static (float[] Samples, bool MixedOst) MixPreparedVoiceWithOst(
        float[] rawVoiceSamples, int rawVoiceRate, (float[] Speech, int PreSamples, int PostSamples, int TotalSamples) prepared, float[] ostSamples48k, float ostVolume, int outputRate = 48000) =>
        MixPreparedSpeechWithOst(rawVoiceSamples, rawVoiceRate, prepared, ostSamples48k, ostVolume, outputRate, trimFallback: false);

    private static (float[] Samples, bool MixedOst) MixPreparedSpeechWithOst(
        float[] rawSpeechSamples, int rawSpeechRate, (float[] Speech, int PreSamples, int PostSamples, int TotalSamples) prepared,
        float[] ostSamples48k, float ostVolume, int outputRate, bool trimFallback)
    {
        var (speech, preSamples, postSamples, totalSamples) = prepared;
        if (speech.Length == 0) return (speech, false);

        var speechPeak = FindPeak(speech);
        var leveledSpeech = new float[speech.Length];
        ScaleInto(speech, leveledSpeech, speechPeak > 0f ? Math.Min(4f, 0.80f / speechPeak) : 1f);

        var ostLen = Math.Min(totalSamples, ostSamples48k.Length);
        float ostPeak = 0f;
        double ostSumSq = 0;
        for (var i = 0; i < ostLen; i++) { var v = ostSamples48k[i]; ostPeak = Math.Max(ostPeak, Math.Abs(v)); ostSumSq += (double)v * v; }

        var clampedOstVol = Math.Clamp(ostVolume, 0.02f, 1.0f);
        if (ostLen == 0 || ostPeak <= 1e-4f)
            return (Normalize(trimFallback ? Trim(rawSpeechSamples, rawSpeechRate) : speech), false);

        var ostRms = (float)Math.Sqrt(ostSumSq / ostLen);
        var speechLevels = FrameLevels(leveledSpeech, outputRate);
        var speechRms = speechLevels.Length > 0 ? Math.Max(0.05f, Percentile(speechLevels, 0.75f)) : 0.16f;
        var ostGain = ostRms > 1e-4f ? Math.Clamp(speechRms * clampedOstVol / ostRms, 0f, 2.5f) : 0f;
        var maxOstPeak = Math.Clamp(0.45f * clampedOstVol / 0.28f, 0.15f, 0.75f);
        if (ostPeak * ostGain > maxOstPeak) ostGain = maxOstPeak / ostPeak;

        var fadeIn = Math.Min(Math.Max(preSamples, 1), Math.Max(1, (int)Math.Round(OstFadeInSeconds * outputRate)));
        var fadeOut = Math.Min(Math.Max(postSamples, 1), Math.Max(1, (int)Math.Round(OstFadeOutSeconds * outputRate)));
        var fadeOutStart = Math.Max(0, totalSamples - fadeOut);

        var mixed = new float[totalSamples];
        var peak = 0f;
        for (var i = 0; i < totalSamples; i++)
        {
            var ost = i < ostLen ? ostSamples48k[i] * ostGain : 0f;
            if (ost != 0f)
            {
                if (i < fadeIn) ost *= 0.5f * (1f - MathF.Cos(MathF.PI * i / fadeIn));
                if (i >= fadeOutStart) ost *= 0.5f * (1f + MathF.Cos(MathF.PI * (i - fadeOutStart) / fadeOut));
            }
            var sample = ost + (i >= preSamples && i < preSamples + leveledSpeech.Length ? leveledSpeech[i - preSamples] : 0f);
            mixed[i] = sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }
        if (peak > 0.891f) ScaleInto(mixed, mixed, 0.891f / peak);
        return (mixed, true);
    }

    public static string? Extension(byte[] data) => data switch
    {
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', ..] => "wav",
        [(byte)'O', (byte)'g', (byte)'g', (byte)'S', ..] => "ogg",
        [(byte)'I', (byte)'D', (byte)'3', ..] => "mp3",
        [0xFF, var b, ..] when (b & 0xE0) == 0xE0 => "mp3",
        [_, _, _, _, (byte)'f', (byte)'t', (byte)'y', (byte)'p', ..] => "m4a",
        _ => null,
    };
}
