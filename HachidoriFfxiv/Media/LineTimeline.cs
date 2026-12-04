using HachidoriFfxiv.Capture;

namespace HachidoriFfxiv.Media;

/// <summary>When a dialogue line was on screen, on the Stopwatch clock.</summary>
public sealed class LineSpan
{
    public required GameLine Line { get; init; }
    public required long Start { get; init; }
    public long? End { get; set; }
    public BgmSnapshot? Bgm { get; init; }
    public VoicePlaybackEvent? Voice { get; set; }
    public byte[]? ScreenshotJpeg { get; set; }
    public byte[]? ReplayAudio { get; set; }
    public bool ReplayAudioIsTts { get; set; }
    internal string? NormalizedText { get; set; }
}

/// <summary>Recent dialogue and battle-talk lines with their on-screen times, cached media, and native voice events.</summary>
public sealed class LineTimeline(Func<int>? maxScreenshots = null, Func<int>? maxReplayAudio = null)
{
    public const int MaxCachedScreenshots = 40, MaxCachedReplayAudio = 40;
    private readonly Func<int> screenshotLimit = maxScreenshots ?? (() => MaxCachedScreenshots), replayAudioLimit = maxReplayAudio ?? (() => MaxCachedReplayAudio);
    private readonly List<LineSpan> spans = [];
    private readonly List<VoicePlaybackEvent> recentVoices = [];
    private readonly HashSet<VoicePlaybackEvent> claimedVoices = [];
    private readonly object gate = new();
    private volatile int openSpanCount;
    private volatile bool hasOpenTalk, hasOpenBattleTalk;

    public (int Spans, int OpenSpans, int RecentVoices) TimelineStats() { lock (gate) return (spans.Count, openSpanCount, recentVoices.Count); }

    public (int Screenshots, long ScreenshotBytes, int ReplayAudios, long ReplayAudioBytes) CacheStats()
    {
        lock (gate)
        {
            int shots = 0, audios = 0; long shotBytes = 0, audioBytes = 0;
            foreach (var s in spans)
            {
                if (s.ScreenshotJpeg is { Length: > 0 } jpg) { shots++; shotBytes += jpg.Length; }
                if (s.ReplayAudio is { Length: > 0 } aud) { audios++; audioBytes += aud.Length; }
            }
            return (shots, shotBytes, audios, audioBytes);
        }
    }

    public void ClearMediaCaches() { lock (gate) foreach (var s in spans) (s.ScreenshotJpeg, s.ReplayAudio, s.ReplayAudioIsTts) = (null, null, false); }
    public void TrimMediaCaches() { lock (gate) TrimMediaCachesLocked(); }

    private void TrimMediaCachesLocked()
    {
        int maxShots = Math.Max(0, screenshotLimit()), maxAudios = Math.Max(0, replayAudioLimit()), keptShots = 0, keptAudios = 0;
        for (var i = spans.Count - 1; i >= 0; i--)
        {
            if (spans[i].ScreenshotJpeg is not null && ++keptShots > maxShots) spans[i].ScreenshotJpeg = null;
            if (spans[i].ReplayAudio is not null && ++keptAudios > maxAudios) (spans[i].ReplayAudio, spans[i].ReplayAudioIsTts) = (null, false);
        }
    }

    public void OnLine(GameLine line, long now, BgmSnapshot? bgm = null)
    {
        if (line.Source is not (LineSource.Talk or LineSource.BattleTalk)) return;
        var isBattle = line.Source == LineSource.BattleTalk;
        lock (gate)
        {
            LineSpan? previousOpen = null;
            if (openSpanCount > 0)
            {
                for (var i = 0; i < spans.Count; i++)
                {
                    if (spans[i].End is not null) continue;
                    if (spans[i].Line.Source == line.Source) previousOpen = spans[i];
                    spans[i].End = now;
                }
                (openSpanCount, hasOpenTalk, hasOpenBattleTalk) = (0, false, false);
            }

            var voice = VoiceLineAssociation.FindUnclaimedPreLineVoice(recentVoices, claimedVoices, now, isBattle, Stopwatch.Frequency);
            if (voice is not null) claimedVoices.Add(voice);
            else if (previousOpen?.Voice is { } prev && VoiceLineAssociation.ShouldTransferToNewLine(previousOpen.Start, prev, now, Stopwatch.Frequency, previousOpen.Line.Speaker, previousOpen.Line.Text, line.Speaker, line.Text))
                (previousOpen.Voice, voice) = (null, prev);

            spans.Add(new() { Line = line, Start = now, Bgm = bgm, Voice = voice, NormalizedText = Normalize(line.Text) });
            openSpanCount++;
            if (isBattle) hasOpenBattleTalk = true; else hasOpenTalk = true;

            if (spans.Count > 200)
            {
                var remove = spans.Count - 200;
                for (var i = 0; i < remove; i++) if (spans[i].End is null) openSpanCount = Math.Max(0, openSpanCount - 1);
                spans.RemoveRange(0, remove);
                if (openSpanCount == 0) (hasOpenTalk, hasOpenBattleTalk) = (false, false);
            }
        }
    }

    public void OnVoicePlayed(VoicePlaybackEvent voice)
    {
        lock (gate)
        {
            recentVoices.Add(voice);
            if (recentVoices.Count > 64) { claimedVoices.Remove(recentVoices[0]); recentVoices.RemoveAt(0); }
            var preferred = voice.Kind == VoiceLineKind.Battle ? LineSource.BattleTalk : LineSource.Talk;
            LineSpan? cand = null;
            for (var i = spans.Count - 1; i >= 0; i--)
            {
                var s = spans[i];
                if (s.End is not null || s.Voice is not null) continue;
                if (s.Line.Source == preferred) { cand = s; break; }
                cand ??= s;
            }
            if (cand is not null) { cand.Voice = voice; claimedVoices.Add(voice); }
        }
    }

    public void OnWindows(bool talkVisible, bool battleTalkVisible, long now)
    {
        if (openSpanCount == 0 || ((!hasOpenTalk || talkVisible) && (!hasOpenBattleTalk || battleTalkVisible))) return;
        lock (gate)
        {
            if (openSpanCount == 0) return;
            var remaining = 0; bool openTalk = false, openBattle = false;
            for (var i = spans.Count - 1; i >= 0; i--)
            {
                var open = spans[i];
                if (open.End is not null) continue;
                var isTalk = open.Line.Source == LineSource.Talk;
                if (!(isTalk ? talkVisible : battleTalkVisible)) open.End = now;
                else { remaining++; if (isTalk) openTalk = true; else openBattle = true; }
            }
            (openSpanCount, hasOpenTalk, hasOpenBattleTalk) = (remaining, openTalk, openBattle);
        }
    }

    public long? EndOf(LineSpan span) { lock (gate) return span.End; }
    public VoicePlaybackEvent? VoiceOf(LineSpan span) { lock (gate) return span.Voice; }
    public byte[]? ScreenshotOf(LineSpan span) { lock (gate) return span.ScreenshotJpeg; }
    public (byte[]? Audio, bool IsTts) ReplayAudioOf(LineSpan span) { lock (gate) return (span.ReplayAudio, span.ReplayAudioIsTts); }

    public LineSpan? CurrentOpenSpan(LineSource source)
    {
        lock (gate) { for (var i = spans.Count - 1; i >= 0; i--) if (spans[i].End is null && spans[i].Line.Source == source) return spans[i]; return null; }
    }

    public bool SetReplayAudio(long lineId, byte[] audio, bool isTts)
    {
        if (audio.Length == 0) return false;
        lock (gate)
        {
            if (FindByIdLocked(lineId) is not { } target || Math.Max(0, replayAudioLimit()) == 0) return false;
            if (isTts && target.ReplayAudio is { Length: > 0 } && !target.ReplayAudioIsTts) return false;
            (target.ReplayAudio, target.ReplayAudioIsTts) = (audio, isTts);
            TrimMediaCachesLocked();
            return true;
        }
    }

    public bool SetScreenshot(long lineId, byte[] jpeg)
    {
        if (jpeg.Length == 0) return false;
        lock (gate)
        {
            if (FindByIdLocked(lineId) is not { } target || Math.Max(0, screenshotLimit()) == 0) return false;
            target.ScreenshotJpeg = jpeg;
            TrimMediaCachesLocked();
            return true;
        }
    }

    public LineSpan? FindById(long lineId) { if (lineId <= 0) return null; lock (gate) return FindByIdLocked(lineId); }
    private LineSpan? FindByIdLocked(long lineId) { for (var i = spans.Count - 1; i >= 0; i--) if (spans[i].Line.Id == lineId) return spans[i]; return null; }
    public LineSpan? Resolve(long? lineId, string? sentence) => lineId is { } id && FindById(id) is { } exact ? exact : string.IsNullOrEmpty(sentence) ? null : Find(sentence);

    public LineSpan? Find(string sentence)
    {
        var wanted = Normalize(sentence);
        if (wanted.Length == 0) return null;
        lock (gate)
        {
            LineSpan? partial = null;
            for (var i = spans.Count - 1; i >= 0; i--)
            {
                var text = spans[i].NormalizedText ??= Normalize(spans[i].Line.Text);
                if (text == wanted) return spans[i];
                if (partial is null && text.Length > 0 && (text.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(text, StringComparison.Ordinal))) partial = spans[i];
            }
            return partial;
        }
    }

    private static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        Span<char> buf = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        var count = 0;
        foreach (var c in text) if (!char.IsWhiteSpace(c) && c != '　') buf[count++] = c;
        return count == text.Length ? text : count == 0 ? string.Empty : new string(buf[..count]);
    }
}
