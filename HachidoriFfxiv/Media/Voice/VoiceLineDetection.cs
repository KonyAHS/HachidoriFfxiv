using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Scd;
using NVorbis;

namespace HachidoriFfxiv.Media;

/// <summary>Whether a game voice .scd belongs to cutscene dialogue or battle/field dialogue.</summary>
public enum VoiceLineKind
{
    Cutscene,
    Battle,
}

/// <summary>A real voice-acted .scd sound played by FFXIV's sound engine.</summary>
public sealed class VoicePlaybackEvent
{
    private long durationBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private long endTicksValue = -1;
    // 0 = unknown/resolving, 1 = localized speech (differs across languages), 2 = language-independent (dragonspeak/creatures).
    private int languageIndependentState;

    public VoicePlaybackEvent(string filePath, VoiceLineKind kind, long startTicks)
    {
        FilePath = filePath;
        Kind = kind;
        StartTicks = startTicks;
    }

    public string FilePath { get; }
    public VoiceLineKind Kind { get; }
    public long StartTicks { get; }

    /// <summary>
    /// True when this voice .scd is language-independent (identical audio across game languages
    /// or lacking a language tag — e.g. Dragonspeak and creature vocalizations that don't speak
    /// localized words). False for localized voice acting; null while resolving asynchronously.
    /// </summary>
    public bool? IsLanguageIndependent
    {
        get => System.Threading.Volatile.Read(ref languageIndependentState) switch
        {
            1 => false,
            2 => true,
            _ => null,
        };
        set => System.Threading.Volatile.Write(ref languageIndependentState, value switch
        {
            false => 1,
            true => 2,
            null => 0,
        });
    }

    /// <summary>Exact duration of the voice .scd in seconds, resolved asynchronously from Lumina.</summary>
    public double? DurationSeconds
    {
        get
        {
            var d = BitConverter.Int64BitsToDouble(System.Threading.Volatile.Read(ref durationBits));
            return double.IsNaN(d) ? null : d;
        }
        set
        {
            if (value is { } d && double.IsFinite(d) && d > 0.05 && d < 120.0)
                System.Threading.Volatile.Write(ref durationBits, BitConverter.DoubleToInt64Bits(d));
        }
    }

    /// <summary>Observed Stopwatch timestamp when SoundManager stopped playing this voice, if tracked.</summary>
    public long? EndTicks
    {
        get
        {
            var t = System.Threading.Volatile.Read(ref endTicksValue);
            return t < 0 ? null : t;
        }
        set
        {
            if (value is { } t && t >= StartTicks)
                System.Threading.Volatile.Write(ref endTicksValue, t);
        }
    }

    public string DisplayName => Path.GetFileNameWithoutExtension(FilePath);
}

/// <summary>
/// Classifies FFXIV .scd resource paths as voiced dialogue (matching TextToTalk / Echokraut's
/// proven rules) and estimates voice clip durations from Lumina <see cref="ScdFile"/> headers.
/// </summary>
public static class VoiceLinePath
{
    /// <summary>
    /// Square Enix ships empty or header-only stub .scd files (~1 B or ~416 B) for cut lines.
    /// Real voice clips are always well above 1 KB.
    /// </summary>
    public const int MinVoicedScdBytes = 1024;

    private static readonly Regex IgnoredSoundRegex = new(
        @"^(bgcommon|music|sound/(battle|foot|instruments|strm|vfx|voice/Vo_Emote|zingle))/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CutsceneVoiceRegex = new(
        @"^cut/.*/(vo_|voice)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BattleVoiceRegex = new(
        @"^sound/.*/Vo_Line/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] VoiceLanguageCodes = ["ja", "en", "de", "fr"];

    /// <summary>Normalizes slashes and trims a game sound path.</summary>
    public static string? Normalize(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        return rawPath.Trim().Replace('\\', '/');
    }

    /// <summary>
    /// Splits a normalized voice .scd path ending in <c>_ja.scd</c>, <c>_en.scd</c>, <c>_de.scd</c>,
    /// or <c>_fr.scd</c> into its prefix (including the trailing underscore) and lowercase language code.
    /// </summary>
    public static bool TryGetLanguageCode(string? rawPath, out string prefix, out string langCode)
    {
        prefix = string.Empty;
        langCode = string.Empty;
        var path = Normalize(rawPath);
        if (path is null || path.Length < 8 || !path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            return false;

        var underscoreIndex = path.Length - 7;
        if (path[underscoreIndex] != '_')
            return false;

        var code = path.Substring(underscoreIndex + 1, 2).ToLowerInvariant();
        if (code is not ("ja" or "en" or "de" or "fr"))
            return false;

        prefix = path[..(underscoreIndex + 1)];
        langCode = code;
        return true;
    }

    /// <summary>
    /// Returns sibling language paths (e.g. <c>_en.scd</c>, <c>_de.scd</c>, <c>_fr.scd</c> for a
    /// <c>_ja.scd</c> voice line) in preferred comparison order.
    /// </summary>
    public static IReadOnlyList<string> SiblingLanguagePaths(string? rawPath)
    {
        if (!TryGetLanguageCode(rawPath, out var prefix, out var current))
            return [];

        var preferredOrder = current == "ja"
            ? new[] { "en", "de", "fr" }
            : current == "en"
                ? new[] { "ja", "de", "fr" }
                : VoiceLanguageCodes;

        var siblings = new List<string>(3);
        foreach (var code in preferredOrder)
        {
            if (code == current)
                continue;
            siblings.Add($"{prefix}{code}.scd");
        }
        return siblings;
    }

    /// <summary>
    /// Determines whether a voiced .scd file is language-independent (such as Dragonspeak or
    /// creature/monster vocalizations that do not speak localized words).
    /// <para>
    /// In FFXIV, Square Enix ships bit-for-bit identical .scd audio across all 4 language tracks
    /// (<c>_ja</c>, <c>_en</c>, <c>_de</c>, <c>_fr</c>) whenever a speaker does not speak localized
    /// words (e.g., Hraesvelgr, Nidhogg, Tiamat, Vidofnir, Vrtra, Azdaja, dragon/creature battle
    /// roars, chirps, etc.), whereas localized voice acting differs per language.
    /// </para>
    /// </summary>
    public static bool IsLanguageIndependentVoice(string? rawPath, Func<string, byte[]?> readFileBytes)
    {
        var path = Normalize(rawPath);
        if (path is null)
            return false;

        // A voice .scd without a _ja/_en/_de/_fr language tag is inherently language-independent.
        if (!TryGetLanguageCode(path, out _, out _))
            return true;

        var currentBytes = readFileBytes(path);
        if (currentBytes is null || currentBytes.Length == 0)
            return false;

        foreach (var sibling in SiblingLanguagePaths(path))
        {
            var siblingBytes = readFileBytes(sibling);
            if (siblingBytes is null || siblingBytes.Length == 0)
                continue;
            return currentBytes.Length == siblingBytes.Length
                && currentBytes.AsSpan().SequenceEqual(siblingBytes);
        }

        return false;
    }

    /// <summary>Returns true when <paramref name="rawPath"/> is a voiced dialogue .scd file.</summary>
    public static bool IsVoiceLine(string? rawPath, out VoiceLineKind kind)
    {
        kind = VoiceLineKind.Cutscene;
        var path = Normalize(rawPath);
        if (path is null || !path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IgnoredSoundRegex.IsMatch(path))
            return false;
        if (CutsceneVoiceRegex.IsMatch(path))
        {
            kind = VoiceLineKind.Cutscene;
            return true;
        }
        if (BattleVoiceRegex.IsMatch(path))
        {
            kind = VoiceLineKind.Battle;
            return true;
        }
        return false;
    }

    /// <summary>Returns true if a ResourceHandle FileSize indicates a real voice clip rather than a stub.</summary>
    public static bool IsValidVoiceSize(long fileSize) => fileSize <= 0 || fileSize >= MinVoicedScdBytes;

    /// <summary>
    /// Reads the duration (in seconds) of a voice <see cref="ScdFile"/> without decoding the audio body.
    /// Supports both MS-ADPCM (used for most FFXIV cutscene voices) and Ogg Vorbis.
    /// </summary>
    public static double? EstimateScdDurationSeconds(ScdFile scd)
    {
        if (scd.AudioDataCount <= 0)
            return null;

        try
        {
            var audio = scd.GetAudio(0);
            var desc = audio.AudioBasicDesc;
            switch (desc.Format)
            {
                case AudioFormat.OggVorbis:
                    if (audio.AudioData is { Length: >= 28 } ogg && ogg.AsSpan(0, 4).SequenceEqual("OggS"u8))
                    {
                        using var ms = new MemoryStream(ogg, writable: false);
                        using var reader = new VorbisReader(ms, closeOnDispose: false);
                        if (reader.SampleRate > 0 && reader.TotalSamples > 0)
                        {
                            var sec = reader.TotalSamples / (double)reader.SampleRate;
                            if (double.IsFinite(sec) && sec > 0.05 && sec < 120.0)
                                return sec;
                        }
                    }
                    break;

                case AudioFormat.MsAdpcm:
                    if (audio.AudioDataHeader is AdpcmWaveFormat adpcm && desc.Size > 0)
                    {
                        double? sec = null;
                        if (adpcm.BlockAlign > 0 && adpcm.SamplesPerBlock > 0 && desc.Rate > 0)
                            sec = (desc.Size / (double)adpcm.BlockAlign) * adpcm.SamplesPerBlock / desc.Rate;
                        else if (adpcm.AvgBytesPerSec > 0)
                            sec = desc.Size / (double)adpcm.AvgBytesPerSec;

                        if (sec is { } d && double.IsFinite(d) && d > 0.05 && d < 120.0)
                            return d;
                    }
                    break;
            }
        }
        catch
        {
            // Fall through to null when an SCD uses an unusual codec or layout.
        }

        return null;
    }
}

/// <summary>
/// Pure timestamp-based matcher linking <see cref="VoicePlaybackEvent"/>s to dialogue spans.
/// Handles both orderings observed in FFXIV:
/// - Voice starts just before the dialogue addon updates (common in cutscenes, ~0–600 ms early)
/// - Voice starts after the dialogue box appears (including dramatic pauses while the line stays open)
/// </summary>
public static class VoiceLineAssociation
{
    /// <summary>
    /// Maximum time a voice event may precede a newly captured dialogue line and still belong to it.
    /// In FFXIV, PlaySpecificSound often fires on the same frame or a few frames before TextCapture polls Talk.
    /// </summary>
    public const double PreLineWindowSeconds = 0.65;

    /// <summary>
    /// When a voice event arrives while <paramref name="openSpanStart"/> is open, returns whether
    /// a newly arriving line at <paramref name="newLineStart"/> should claim that voice from the previous line.
    /// </summary>
    public static bool ShouldTransferToNewLine(
        long prevSpanStart,
        VoicePlaybackEvent prevSpanVoice,
        long newLineStart,
        long ticksPerSecond,
        string? prevSpeaker = null,
        string? prevText = null,
        string? newSpeaker = null,
        string? newText = null)
    {
        var preWindow = (long)(PreLineWindowSeconds * ticksPerSecond);
        var beforeNewLine = newLineStart - prevSpanVoice.StartTicks;
        if (beforeNewLine < 0 || beforeNewLine > preWindow)
            return false;

        var afterPrevStart = prevSpanVoice.StartTicks - prevSpanStart;
        // If the voice fired right before the new line appeared and noticeably after the previous
        // line started, it belonged to the incoming line (e.g. unvoiced line -> voiced line).
        if (afterPrevStart > beforeNewLine)
            return true;

        // If the previous span was a transient speaker-only frame or partial prefix of the incoming
        // line within the pre-line window, transfer the voice to the complete line.
        if (!string.IsNullOrEmpty(prevText))
        {
            if (string.IsNullOrEmpty(prevSpeaker)
                && !string.IsNullOrEmpty(newSpeaker)
                && string.Equals(prevText, newSpeaker, StringComparison.Ordinal))
                return true;

            if (!string.IsNullOrEmpty(newText)
                && newText.Length > prevText.Length
                && newText.StartsWith(prevText, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Finds the most recent unclaimed voice event in <paramref name="recentVoices"/> that fired
    /// shortly before <paramref name="newLineStart"/> (within <see cref="PreLineWindowSeconds"/>).
    /// Prefers events whose <see cref="VoiceLineKind"/> matches <paramref name="isBattleTalk"/>.
    /// </summary>
    public static VoicePlaybackEvent? FindUnclaimedPreLineVoice(
        IReadOnlyList<VoicePlaybackEvent> recentVoices,
        HashSet<VoicePlaybackEvent> claimedVoices,
        long newLineStart,
        bool isBattleTalk,
        long ticksPerSecond)
    {
        var preWindow = (long)(PreLineWindowSeconds * ticksPerSecond);
        var preferredKind = isBattleTalk ? VoiceLineKind.Battle : VoiceLineKind.Cutscene;
        VoicePlaybackEvent? fallback = null;

        for (var i = recentVoices.Count - 1; i >= 0; i--)
        {
            var v = recentVoices[i];
            if (claimedVoices.Contains(v))
                continue;
            var delta = newLineStart - v.StartTicks;
            if (delta < -ticksPerSecond / 20) // ignore future events beyond 50 ms jitter
                continue;
            if (delta > preWindow)
                break;

            if (v.Kind == preferredKind)
                return v;
            fallback ??= v;
        }

        return fallback;
    }
}

/// <summary>
/// Pure decision policy for voiced dialogue blur, shared between the live overlay and regression checks.
/// </summary>
public static class VoicedDialogueBlurPolicy
{
    /// <summary>Grace period after a voice clip finishes before auto-reveal kicks in.</summary>
    public const double PostVoiceRevealGraceSeconds = 0.25;

    /// <summary>Short settle margin before lighting up the "voice finished" indicator.</summary>
    public const double VoiceFinishedIndicatorGraceSeconds = 0.08;

    private static readonly char[] SpeakerSeparators = [',', '、', ';', '\n', '\r'];

    /// <summary>
    /// Returns true when a live dialogue line should be blurred for listening practice.
    /// </summary>
    public static bool ShouldBlur(
        bool enabled,
        bool exceptNonSpoken,
        bool revealAfterVoice,
        bool includeBattleTalk,
        bool isDialogue,
        bool isBattleTalk,
        string? speaker,
        VoicePlaybackEvent? voice,
        long nowTicks,
        long ticksPerSecond,
        string? excludedSpeakers = null)
    {
        if (!enabled || !isDialogue)
            return false;

        if (isBattleTalk && !includeBattleTalk)
            return false;

        if (voice is null)
            return false;

        if (exceptNonSpoken)
        {
            // While null (brief ~1ms uncached resolution window) or true (Dragonspeak / non-spoken
            // creature vocalization shared identically across languages), never blur.
            if (voice.IsLanguageIndependent is not false)
                return false;
        }

        if (MatchesExcludedSpeaker(speaker, excludedSpeakers))
            return false;

        if (revealAfterVoice && HasVoiceFinished(voice, nowTicks, ticksPerSecond))
            return false;

        return true;
    }

    /// <summary>True when <paramref name="speaker"/> matches any entry in a comma/newline-separated exclusion list.</summary>
    public static bool MatchesExcludedSpeaker(string? speaker, string? excludedList)
    {
        if (string.IsNullOrWhiteSpace(speaker) || string.IsNullOrWhiteSpace(excludedList))
            return false;

        var target = speaker.Trim();
        foreach (var rawEntry in excludedList.Split(SpeakerSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = rawEntry.Trim();
            if (entry.Length > 0 && string.Equals(target, entry, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>True once a voice clip has finished playing (by observed SoundManager end time or SCD duration).</summary>
    public static bool HasVoiceFinished(VoicePlaybackEvent voice, long nowTicks, long ticksPerSecond) =>
        SecondsSinceVoiceFinished(voice, nowTicks, ticksPerSecond, PostVoiceRevealGraceSeconds) is not null;

    /// <summary>
    /// Returns seconds elapsed since <paramref name="voice"/> finished (plus <paramref name="graceSeconds"/>),
    /// or null if it is still playing or its end cannot be determined yet.
    /// </summary>
    public static double? SecondsSinceVoiceFinished(
        VoicePlaybackEvent voice,
        long nowTicks,
        long ticksPerSecond,
        double graceSeconds = VoiceFinishedIndicatorGraceSeconds)
    {
        if (ticksPerSecond <= 0)
            return null;

        var grace = (long)(Math.Max(0.0, graceSeconds) * ticksPerSecond);
        if (voice.EndTicks is { } endTicks)
        {
            var finishedAt = endTicks + grace;
            return nowTicks >= finishedAt ? (nowTicks - finishedAt) / (double)ticksPerSecond : null;
        }

        if (voice.DurationSeconds is { } duration)
        {
            var finishedAt = voice.StartTicks + (long)(duration * ticksPerSecond) + grace;
            return nowTicks >= finishedAt ? (nowTicks - finishedAt) / (double)ticksPerSecond : null;
        }

        return null;
    }
}
