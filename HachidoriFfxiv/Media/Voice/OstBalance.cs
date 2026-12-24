namespace HachidoriFfxiv.Media;

/// <summary>How far the OST sits below a TTS voice.</summary>
public enum TtsOstBalance { Subtle, Balanced, Prominent, MatchInGame, Custom }

/// <summary>Turns an OST balance into a music level and keeps the music at that level by perceived loudness (ITU-R BS.1770 weighting and gating).</summary>
public static class OstBalance
{
    /// <summary>Music/voice loudness ratios: about 20, 16 and 11 dB below the voice.</summary>
    public const float SubtleLevel = 0.10f, BalancedLevel = 0.16f, ProminentLevel = 0.28f;
    private const float MaxGain = 2.5f;
    private const float SwellHeadroom = 1.26f; // +2 dB
    private const double WindowSeconds = 0.4, HopSeconds = 0.1;

    /// <summary>Music level for <paramref name="balance"/>; 0 leaves the TTS dry. TTS ignores the game's voice slider, so in-game matching stays within the preset range.</summary>
    public static float Level(TtsOstBalance balance, float customLevel, float musicVolume, float voiceVolume, bool bgmMuted) => balance switch
    {
        TtsOstBalance.Subtle => SubtleLevel,
        TtsOstBalance.Prominent => ProminentLevel,
        TtsOstBalance.MatchInGame => Math.Min(ProminentLevel, AudioClips.ComputeInGameOstLevel(musicVolume, voiceVolume, bgmMuted, equalSliderLevel: BalancedLevel)),
        TtsOstBalance.Custom => customLevel,
        _ => BalancedLevel,
    };

    public static int DecibelsBelowVoice(float level) => (int)MathF.Round(-20f * MathF.Log10(Math.Max(level, 1e-3f)));

    /// <summary>Perceived loudness as a K-weighted RMS amplitude, ignoring pauses and silence.</summary>
    public static float Loudness(ReadOnlySpan<float> samples, int sampleRate) => GatedLoudness(WindowPowers(samples, sampleRate));

    /// <summary>Scales music to <paramref name="target"/> loudness, turning down passages that swell above it.</summary>
    internal static float[] LevelMusic(ReadOnlySpan<float> music, int sampleRate, float target)
    {
        var powers = WindowPowers(music, sampleRate);
        var loudness = GatedLoudness(powers);
        var result = new float[music.Length];
        if (loudness <= 1e-4f) return result;

        var gain = Math.Min(MaxGain, target / loudness);
        var gains = Array.ConvertAll(powers, p => p > 0 ? Math.Min(gain, target * SwellHeadroom / (float)Math.Sqrt(p)) : gain);
        double hop = Hop(sampleRate), center = Window(sampleRate) / 2.0;
        for (var i = 0; i < music.Length; i++)
        {
            var at = Math.Clamp((i - center) / hop, 0, gains.Length - 1);
            var w = (int)at;
            result[i] = music[i] * float.Lerp(gains[w], gains[Math.Min(w + 1, gains.Length - 1)], (float)(at - w));
        }
        return result;
    }

    private static int Window(int sampleRate) => Math.Max(1, (int)(sampleRate * WindowSeconds));
    private static int Hop(int sampleRate) => Math.Max(1, (int)(sampleRate * HopSeconds));

    private static float GatedLoudness(double[] powers)
    {
        const double absoluteGate = 1e-7; // -70 dB
        static double MeanAbove(double[] values, double gate) => values.Where(p => p > gate).DefaultIfEmpty(0).Average();
        return (float)Math.Sqrt(MeanAbove(powers, Math.Max(absoluteGate, MeanAbove(powers, absoluteGate) * 0.1)));
    }

    /// <summary>K-weighted mean power of overlapping 400 ms windows; clips shorter than one window give a single value.</summary>
    private static double[] WindowPowers(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (samples.Length == 0) return [];
        int window = Math.Min(Window(sampleRate), samples.Length), hop = Hop(sampleRate);
        var energy = new double[samples.Length + 1];
        Biquad shelf = Biquad.HighShelf(sampleRate), highPass = Biquad.HighPass(sampleRate);
        for (var i = 0; i < samples.Length; i++) { var v = highPass.Next(shelf.Next(samples[i])); energy[i + 1] = energy[i] + v * v; }
        var powers = new double[(samples.Length - window) / hop + 1];
        for (var w = 0; w < powers.Length; w++) powers[w] = (energy[w * hop + window] - energy[w * hop]) / window;
        return powers;
    }

    /// <summary>The two BS.1770 K-weighting stages, derived for any sample rate.</summary>
    private struct Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double z1, z2;

        public double Next(double x)
        {
            var y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }

        public static Biquad HighShelf(int sampleRate)
        {
            const double q = 0.7071752369554196;
            double k = Math.Tan(Math.PI * 1681.974450955533 / sampleRate), vh = Math.Pow(10, 3.999843853973347 / 20), vb = Math.Pow(vh, 0.4996667741545416);
            var a0 = 1 + k / q + k * k;
            return new((vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0, 2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
        }

        public static Biquad HighPass(int sampleRate)
        {
            const double q = 0.5003270373238773;
            var k = Math.Tan(Math.PI * 38.13547087602444 / sampleRate);
            var a0 = 1 + k / q + k * k;
            return new(1, -2, 1, 2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
        }
    }
}
