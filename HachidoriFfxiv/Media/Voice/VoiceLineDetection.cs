using Lumina.Data.Files;
using Lumina.Data.Parsing.Scd;

namespace HachidoriFfxiv.Media;

public enum VoiceLineKind { Cutscene, Battle }

/// <summary>A real voice-acted .scd sound played by FFXIV's sound engine.</summary>
public sealed class VoicePlaybackEvent(string filePath, VoiceLineKind kind, long startTicks)
{
    private long durationBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private long endTicksValue = -1;
    private int languageIndependentState;

    public string FilePath { get; } = filePath;
    public VoiceLineKind Kind { get; } = kind;
    public long StartTicks { get; } = startTicks;
    public string DisplayName => Path.GetFileNameWithoutExtension(FilePath);

    public bool? IsLanguageIndependent
    {
        get => Volatile.Read(ref languageIndependentState) switch { 1 => false, 2 => true, _ => null };
        set => Volatile.Write(ref languageIndependentState, value switch { false => 1, true => 2, null => 0 });
    }

    public double? DurationSeconds
    {
        get { var d = BitConverter.Int64BitsToDouble(Volatile.Read(ref durationBits)); return double.IsNaN(d) ? null : d; }
        set { if (value is { } d && double.IsFinite(d) && d is > 0.05 and < 120.0) Volatile.Write(ref durationBits, BitConverter.DoubleToInt64Bits(d)); }
    }

    public long? EndTicks
    {
        get { var t = Volatile.Read(ref endTicksValue); return t < 0 ? null : t; }
        set { if (value is { } t && t >= StartTicks) Volatile.Write(ref endTicksValue, t); }
    }
}

/// <summary>Classifies FFXIV .scd resource paths as voiced dialogue and estimates voice durations.</summary>
public static partial class VoiceLinePath
{
    public const int MinVoicedScdBytes = 1024;
    private static readonly string[] VoiceLanguageCodes = ["ja", "en", "de", "fr"];

    [GeneratedRegex(@"^(bgcommon|music|sound/(battle|foot|instruments|strm|vfx|voice/Vo_Emote|zingle))/", RegexOptions.IgnoreCase)]
    private static partial Regex IgnoredSoundRegex();

    [GeneratedRegex(@"^cut/.*/(vo_|voice)", RegexOptions.IgnoreCase)]
    private static partial Regex CutsceneVoiceRegex();

    [GeneratedRegex(@"^sound/.*/Vo_Line/", RegexOptions.IgnoreCase)]
    private static partial Regex BattleVoiceRegex();

    public static string? Normalize(string? rawPath) =>
        string.IsNullOrWhiteSpace(rawPath) ? null : rawPath.Trim().Replace('\\', '/');

    public static bool TryGetLanguageCode(string? rawPath, out string prefix, out string langCode)
    {
        (prefix, langCode) = (string.Empty, string.Empty);
        var path = Normalize(rawPath);
        if (path is not { Length: >= 8 } || !path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) return false;
        var us = path.Length - 7;
        if (path[us] != '_') return false;
        var code = path.Substring(us + 1, 2).ToLowerInvariant();
        if (code is not ("ja" or "en" or "de" or "fr")) return false;
        (prefix, langCode) = (path[..(us + 1)], code);
        return true;
    }

    public static IReadOnlyList<string> SiblingLanguagePaths(string? rawPath)
    {
        if (!TryGetLanguageCode(rawPath, out var prefix, out var current)) return [];
        var order = current == "ja" ? ["en", "de", "fr"] : current == "en" ? ["ja", "de", "fr"] : VoiceLanguageCodes;
        var siblings = new List<string>(3);
        foreach (var code in order) if (code != current) siblings.Add($"{prefix}{code}.scd");
        return siblings;
    }

    public static bool IsLanguageIndependentVoice(string? rawPath, Func<string, byte[]?> readFileBytes)
    {
        var path = Normalize(rawPath);
        if (path is null) return false;
        if (!TryGetLanguageCode(path, out _, out _)) return true;
        var cur = readFileBytes(path);
        if (cur is not { Length: > 0 }) return false;
        foreach (var sibling in SiblingLanguagePaths(path))
        {
            var sib = readFileBytes(sibling);
            if (sib is { Length: > 0 }) return cur.Length == sib.Length && cur.AsSpan().SequenceEqual(sib);
        }
        return false;
    }

    public static bool IsVoiceLine(string? rawPath, out VoiceLineKind kind)
    {
        kind = VoiceLineKind.Cutscene;
        var path = Normalize(rawPath);
        if (path is null || !path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) || IgnoredSoundRegex().IsMatch(path)) return false;
        if (CutsceneVoiceRegex().IsMatch(path)) { kind = VoiceLineKind.Cutscene; return true; }
        if (BattleVoiceRegex().IsMatch(path)) { kind = VoiceLineKind.Battle; return true; }
        return false;
    }

    public static bool IsValidVoiceSize(long fileSize) => fileSize <= 0 || fileSize >= MinVoicedScdBytes;

    public static double? EstimateScdDurationSeconds(ScdFile scd)
    {
        if (scd.AudioDataCount <= 0) return null;
        try
        {
            var audio = scd.GetAudio(0);
            var desc = audio.AudioBasicDesc;
            double? sec = desc.Format switch
            {
                AudioFormat.OggVorbis when ScdAudio.TryReadVorbisHeader(audio.AudioData, out var sr, out _, out var total) => total / (double)sr,
                AudioFormat.MsAdpcm when audio.AudioDataHeader is AdpcmWaveFormat a && desc.Size > 0 =>
                    a.BlockAlign > 0 && a.SamplesPerBlock > 0 && desc.Rate > 0 ? (desc.Size / (double)a.BlockAlign) * a.SamplesPerBlock / desc.Rate
                    : a.AvgBytesPerSec > 0 ? desc.Size / (double)a.AvgBytesPerSec : null,
                _ => null,
            };
            return sec is { } d && double.IsFinite(d) && d is > 0.05 and < 120.0 ? d : null;
        }
        catch { return null; }
    }
}

/// <summary>Pure timestamp-based matcher linking VoicePlaybackEvents to dialogue spans.</summary>
public static class VoiceLineAssociation
{
    public const double PreLineWindowSeconds = 0.65;

    public static bool ShouldTransferToNewLine(
        long prevSpanStart, VoicePlaybackEvent prevSpanVoice, long newLineStart, long ticksPerSecond,
        string? prevSpeaker = null, string? prevText = null, string? newSpeaker = null, string? newText = null)
    {
        var beforeNewLine = newLineStart - prevSpanVoice.StartTicks;
        if (beforeNewLine < 0 || beforeNewLine > (long)(PreLineWindowSeconds * ticksPerSecond)) return false;
        if (prevSpanVoice.StartTicks - prevSpanStart > beforeNewLine) return true;
        if (string.IsNullOrEmpty(prevText)) return false;
        return (string.IsNullOrEmpty(prevSpeaker) && !string.IsNullOrEmpty(newSpeaker) && prevText == newSpeaker)
            || (!string.IsNullOrEmpty(newText) && newText.Length > prevText.Length && newText.StartsWith(prevText, StringComparison.Ordinal));
    }

    public static VoicePlaybackEvent? FindUnclaimedPreLineVoice(
        IReadOnlyList<VoicePlaybackEvent> recentVoices, HashSet<VoicePlaybackEvent> claimedVoices,
        long newLineStart, bool isBattleTalk, long ticksPerSecond)
    {
        var preWindow = (long)(PreLineWindowSeconds * ticksPerSecond);
        var preferredKind = isBattleTalk ? VoiceLineKind.Battle : VoiceLineKind.Cutscene;
        VoicePlaybackEvent? fallback = null;
        for (var i = recentVoices.Count - 1; i >= 0; i--)
        {
            var v = recentVoices[i];
            if (claimedVoices.Contains(v)) continue;
            var delta = newLineStart - v.StartTicks;
            if (delta < -ticksPerSecond / 20) continue;
            if (delta > preWindow) break;
            if (v.Kind == preferredKind) return v;
            fallback ??= v;
        }
        return fallback;
    }
}

/// <summary>Pure decision policy for voiced dialogue blur.</summary>
public static class VoicedDialogueBlurPolicy
{
    public const double PostVoiceRevealGraceSeconds = 0.25;
    public const double VoiceFinishedIndicatorGraceSeconds = 0.08;
    private static readonly char[] SpeakerSeparators = [',', '、', ';', '\n', '\r'];

    public static bool ShouldBlur(
        bool enabled, bool exceptNonSpoken, bool revealAfterVoice, bool includeBattleTalk,
        bool isDialogue, bool isBattleTalk, string? speaker, VoicePlaybackEvent? voice,
        long nowTicks, long ticksPerSecond, string? excludedSpeakers = null) =>
        enabled && isDialogue && (!isBattleTalk || includeBattleTalk) && voice is not null
        && (!exceptNonSpoken || voice.IsLanguageIndependent is false)
        && !MatchesExcludedSpeaker(speaker, excludedSpeakers)
        && (!revealAfterVoice || !HasVoiceFinished(voice, nowTicks, ticksPerSecond));

    public static bool MatchesExcludedSpeaker(string? speaker, string? excludedList)
    {
        if (string.IsNullOrWhiteSpace(speaker) || string.IsNullOrWhiteSpace(excludedList)) return false;
        var target = speaker.Trim();
        foreach (var raw in excludedList.Split(SpeakerSeparators, StringSplitOptions.RemoveEmptyEntries))
            if (raw.Trim() is { Length: > 0 } entry && string.Equals(target, entry, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool HasVoiceFinished(VoicePlaybackEvent voice, long nowTicks, long ticksPerSecond) =>
        SecondsSinceVoiceFinished(voice, nowTicks, ticksPerSecond, PostVoiceRevealGraceSeconds) is not null;

    public static double? SecondsSinceVoiceFinished(VoicePlaybackEvent voice, long nowTicks, long ticksPerSecond, double graceSeconds = VoiceFinishedIndicatorGraceSeconds)
    {
        if (ticksPerSecond <= 0) return null;
        var grace = (long)(Math.Max(0.0, graceSeconds) * ticksPerSecond);
        long? finishedAt = voice.EndTicks is { } endTicks ? endTicks + grace
            : voice.DurationSeconds is { } duration ? voice.StartTicks + (long)(duration * ticksPerSecond) + grace : null;
        return finishedAt is { } at && nowTicks >= at ? (nowTicks - at) / (double)ticksPerSecond : null;
    }
}
