using System.Net;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using Lumina.Data.Files;

namespace HachidoriFfxiv.Media;

public readonly record struct LineMediaStatus(bool HasScreenshot, bool HasVoice, bool HasClip);

/// <summary>Card media from FFXIV: screenshots, game voice / TTS + OST audio, animations, and translations.</summary>
public sealed class MediaMiner : IDisposable
{
    private readonly Configuration config;
    private readonly TextCapture capture;
    private readonly StoryText story;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object ffmpegGate = new();
    private readonly ClipCache clipCache;
    private GameAudioRecorder? recorder;
    private int recorderBufferSeconds;
    private volatile bool recorderBufferDirty, gameFileVoiceFailed;
    private string? ffmpegPath, ffmpegConfigured;

    public MediaMiner(Configuration config, TextCapture capture, StoryText story, Func<string?>? ankiApiKey = null)
    {
        (this.config, this.capture, this.story) = (config, capture, story);
        Timeline = new LineTimeline(() => config.CacheLineScreenshots ? Math.Clamp(config.MaxCachedScreenshots, 0, 100) : 0, () => config.CacheReplayAudio ? Math.Clamp(config.MaxCachedReplayAudio, 0, 100) : 0);
        Frames = new GameFrames(config) { IsLineStillOpen = id => Timeline.FindById(id) is { } s && Timeline.EndOf(s) is null, GetLineStopInfo = GetLineClipStopInfo };
        (Voices, Tts, Anki, Translator) = (new(config.VoiceLoadSoundFileSigOverride, config.VoicePlaySpecificSoundSigOverride), new(config), new(() => config.AnkiConnectUrl, ankiApiKey), new(config));
        clipCache = new ClipCache(config, () => FfmpegPath, lifetime.Token);
        capture.LineCaptured += OnLine; Voices.VoicePlayed += OnVoicePlayed; Frames.ClipReady += clipCache.Add; Frames.LineScreenshotReady += OnLineScreenshot;
    }

    public GameFrames Frames { get; }
    public LineTimeline Timeline { get; }
    public VoiceLineTracker Voices { get; }
    public BgmTracker Bgm { get; } = new();
    public PluginAudioTracker PluginAudio { get; } = new();
    public TtsClient Tts { get; }
    public AnkiConnect Anki { get; }
    public Translator Translator { get; }
    public GameAudioRecorder? Recorder => recorder;
    public bool AttachesMedia => config.RecordVoiceLines || Tts.Enabled || config.CaptureGif || config.TranslationEnabled;
    /// <summary>Cards take the voice from the game's sound files. Recording is the fallback when that is not possible.</summary>
    private bool UsesGameFileVoice => config.RecordVoiceLines && !PerformancePresets.RecordsLiveAudio(config);
    private bool NeedsLoopback => config.RecordVoiceLines
        && (!UsesGameFileVoice || !Voices.HooksActive || gameFileVoiceFailed)
        && (PlatformInfo.Current.SupportsProcessAudioLoopback || (PlatformInfo.Current.HostOs != HostOsKind.MacOs && !Voices.HooksActive));
    private bool NeedsBgmTracking => (Tts.Enabled && config.TtsInjectOst) || (config.RecordVoiceLines && config.VoiceBgmMixMode != VoiceBgmMixMode.VoiceOnly);

    public (int Clips, long ClipBytes) ClipCacheStats() => clipCache.Stats();
    public (int Total, int Encoded, int Raw, int InFlight, long TotalBytes, long EncodedBytes, long RawBytes, int ActiveEncodes, int QueuedEncodes) ClipQueueStats() => clipCache.QueueStats();
    public string? FfmpegPath { get { var c = config.FfmpegPath; lock (ffmpegGate) { if (ffmpegConfigured != c) (ffmpegPath, ffmpegConfigured) = (Ffmpeg.Find(c), c); return ffmpegPath; } } }
    public void RefreshFfmpegPath() { Ffmpeg.ClearCache(); lock (ffmpegGate) (ffmpegConfigured, ffmpegPath) = (null, null); }
    public void ClearCaches() { Timeline.ClearMediaCaches(); Frames.ClearBuffers(); clipCache.Clear(); }
    public void ApplyPerformanceSettings() { recorderBufferDirty = true; capture.TrimHistory(); Timeline.TrimMediaCaches(); Frames.ApplyPerformanceSettings(); clipCache.ApplySettings(); }
    public byte[]? GetLineScreenshot(long lineId) => Timeline.FindById(lineId) is { } s ? Timeline.ScreenshotOf(s) : null;

    private void OnVoicePlayed(VoicePlaybackEvent voice) => Timeline.OnVoicePlayed(voice);
    private void OnLineScreenshot(long lineId, byte[] jpeg) => Timeline.SetScreenshot(lineId, jpeg);

    private static long? VoiceSettleEndTicks(VoicePlaybackEvent voice) =>
        voice.EndTicks is { } end ? end + (long)Math.Round(ClipBudget.VoiceEndSettleSeconds * Stopwatch.Frequency)
        : voice.DurationSeconds is > 0 and var dur ? voice.StartTicks + (long)Math.Round((dur + ClipBudget.VoiceEndSettleSeconds) * Stopwatch.Frequency) : null;

    private LineClipStopInfo GetLineClipStopInfo(long lineId)
    {
        var span = Timeline.FindById(lineId);
        if (span is null) return new(true, null);
        if (Timeline.EndOf(span) is { } lineEnd) return new(true, lineEnd);
        if (Timeline.VoiceOf(span) is { } voice && VoiceSettleEndTicks(voice) is { } settleEnd && Math.Max(span.Start + Stopwatch.Frequency / 2, settleEnd) is var stopAt && Stopwatch.GetTimestamp() >= stopAt)
            return new(true, stopAt);
        return new(false, null);
    }

    private void OnLine(GameLine line)
    {
        var (now, isDialogue) = (Stopwatch.GetTimestamp(), line.Source is LineSource.Talk or LineSource.BattleTalk);
        Timeline.OnLine(line, now, isDialogue && NeedsBgmTracking ? Bgm.CaptureNow(now) : null);
        if (isDialogue) Frames.OnLineStarted(now, line.Id);
    }

    public void Draw()
    {
        var now = Stopwatch.GetTimestamp();
        Timeline.OnWindows(capture.TalkVisible, capture.BattleTalkVisible, now);
        Frames.PollActiveLine(now); Frames.Draw(); Voices.Update(now);
        if (NeedsBgmTracking || config.RecordVoiceLines) Bgm.Update(now);

        var wantedBuffer = Math.Clamp(config.VoiceBufferSeconds, 30, 300);
        var needLoopback = NeedsLoopback;
        if (needLoopback && (recorder is null || (recorderBufferDirty && recorderBufferSeconds != wantedBuffer)))
        {
            recorderBufferDirty = false; var old = recorder;
            (recorder, recorderBufferSeconds) = (new GameAudioRecorder(wantedBuffer), wantedBuffer);
            recorder.Start();
            if (old is not null) _ = Task.Run(() => { try { old.Dispose(); } catch { } });
        }
        else if (!needLoopback && recorder is not null)
        {
            recorderBufferDirty = false; var old = recorder; (recorder, recorderBufferSeconds) = (null, 0);
            _ = Task.Run(() => { try { old.Dispose(); } catch { } });
        }
    }

    public LineMediaStatus GetLineMediaStatus(long lineId)
    {
        if (Timeline.FindById(lineId) is not { } span) return default;
        var (cachedAudio, cachedIsTts) = Timeline.ReplayAudioOf(span);
        return new(Timeline.ScreenshotOf(span) is { Length: > 0 }, Timeline.VoiceOf(span) is not null || (cachedAudio is { Length: > 0 } && !cachedIsTts), clipCache.HasClipAt(span.Start));
    }

    public bool CanReplayLineVoice(long lineId)
    {
        if (Timeline.FindById(lineId) is not { } span) return false;
        if (Timeline.VoiceOf(span) is not null || Timeline.ReplayAudioOf(span).Audio is { Length: > 0 } || Tts.Enabled) return true;
        return config.RecordVoiceLines && !Voices.HooksActive && recorder is { Running: true } rec && rec.Ring.Written > 0
            && Math.Max(0, rec.Ring.Written - rec.Ring.Capacity) <= Math.Max(0, rec.Ring.IndexAt(span.Start) - rec.Ring.SampleRate * 3 / 10);
    }

    private async Task<VoicePlaybackEvent?> WaitForDelayedVoiceAsync(LineSpan span, int pollMs)
    {
        var voice = Timeline.VoiceOf(span);
        if (voice is not null || !Voices.HooksActive) return voice;
        var waitUntil = span.Start + (long)(1.8 * Stopwatch.Frequency);
        while (voice is null && Timeline.EndOf(span) is null && Stopwatch.GetTimestamp() < waitUntil) { await Task.Delay(pollMs).ConfigureAwait(false); voice = Timeline.VoiceOf(span); }
        return voice;
    }

    /// <summary>The voice of a cutscene line that was not seen playing, found through its text.</summary>
    private async Task<VoicePlaybackEvent?> StoryVoiceAsync(LineSpan span) =>
        span.Line.Source is LineSource.Talk or LineSource.BattleTalk && await story.VoiceFileAsync(span.Line.Text).ConfigureAwait(false) is { } file
            ? new VoicePlaybackEvent(file, VoiceLineKind.Cutscene, span.Start) : null;

    public async Task<byte[]?> GetLineVoiceReplayAsync(long lineId)
    {
        if (Timeline.FindById(lineId) is not { } span) return null;
        var (voice, (cachedAudio, cachedIsTts)) = (Timeline.VoiceOf(span), Timeline.ReplayAudioOf(span));
        if (cachedAudio is { Length: > 0 } && (!cachedIsTts || voice is null)) return cachedAudio;

        voice ??= await WaitForDelayedVoiceAsync(span, 60).ConfigureAwait(false) ?? await StoryVoiceAsync(span).ConfigureAwait(false);
        if (voice is not null && await Task.Run(() => TryExtractVoiceFromScd(voice, null, 0f, false, "Voice line replay")).ConfigureAwait(false) is { Length: > 0 } clean)
            { Timeline.SetReplayAudio(lineId, clean, false); return clean; }
        if (config.RecordVoiceLines && recorder is { Running: true } rec && await Task.Run(() => VoiceClipAsync(rec, span)).ConfigureAwait(false) is { Length: > 0 } clip)
            { Timeline.SetReplayAudio(lineId, clip, false); return clip; }
        if (Tts.Enabled && (await SynthesizeTtsAsync(span.Line.Text, ResolveBgmForTts(span)).ConfigureAwait(false)).Data is { Length: > 0 } data)
            { if (Timeline.EndOf(span) is not null) Timeline.SetReplayAudio(lineId, data, true); return data; }
        return null;
    }

    public async Task<ScreenshotMedia?> ScreenshotAsync(long? lineId = null, string? sentence = null)
    {
        if (!config.CaptureScreenshot) return null;
        var span = Timeline.Resolve(lineId, sentence);
        if (span is not null && Timeline.EndOf(span) is not null) return Timeline.ScreenshotOf(span) is { Length: > 0 } cached ? MakeScreenshotMedia(cached) : null;
        try { return MakeScreenshotMedia(await Frames.ScreenshotAsync().ConfigureAwait(false)); }
        catch when (span is not null && Timeline.ScreenshotOf(span) is { Length: > 0 } fb) { return MakeScreenshotMedia(fb); }
    }

    private static ScreenshotMedia MakeScreenshotMedia(byte[] jpeg) => new(Guid.NewGuid().ToString("N"), $"hachidori-screenshot-{Guid.NewGuid():D}.jpg", Convert.ToBase64String(jpeg));

    public async Task<string> AttachAsync(long noteId, string sentence, string? screenshotFile, long? lineId = null)
    {
        var (op, started, span) = (DiagnosticLog.NewOp("attach"), DiagnosticLog.Now(), Timeline.Resolve(lineId, sentence));
        List<string> notes = [], warnings = [];
        var audioTask = SentenceAudioAsync(span, sentence);
        var gifTask = config.CaptureGif ? AnimationAsync(span) : Task.FromResult<(byte[] Data, string Ext, string? Note)?>(null);
        var translationTask = config.TranslationEnabled ? TranslateAsync(span, sentence) : Task.FromResult<string?>(null);
        (byte[] Data, string Ext, string Kind)? audio = null; (byte[] Data, string Ext, string? Note)? gif = null; string? translation = null;
        try { audio = await audioTask.ConfigureAwait(false); } catch (Exception ex) { warnings.Add($"audio: {ex.Message}"); }
        try { gif = await gifTask.ConfigureAwait(false); } catch (Exception ex) { warnings.Add($"animation: {ex.Message}"); }
        try { translation = await translationTask.ConfigureAwait(false); } catch (Exception ex) { warnings.Add($"translation: {ex.Message}"); }

        if (audio is null && gif is null && translation is null)
        {
            var elapsedEmpty = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("media.attach", elapsedEmpty, ok: warnings.Count == 0);
            if (warnings.Count > 0) DiagnosticLog.Write("media", $"Attach skipped ({string.Join("; ", warnings)})", DiagLevel.Warn, op, Math.Round(elapsedEmpty, 1));
            return warnings.Count > 0 ? $"Skipped {string.Join("; ", warnings)}." : string.Empty;
        }

        var fields = await Anki.FieldsAsync(noteId, lifetime.Token).ConfigureAwait(false);
        var (updates, uploadedMedia) = (new Dictionary<string, string>(), new List<string>());
        string? replacedScreenshot = null; long totalBytes = 0;
        try
        {
            if (audio is { } a)
            {
                if (MediaFields.SentenceAudioField(fields, config.SentenceAudioField) is not { } field) warnings.Add("no sentence audio field (set it in Settings → Mining)");
                else
                {
                    var file = await Anki.StoreMediaAsync($"hachidori-ffxiv-{Guid.NewGuid():N}.{a.Ext}", a.Data, lifetime.Token).ConfigureAwait(false);
                    uploadedMedia.Add(file);
                    var cur = fields.First(f => f.Name == field).Value;
                    updates[field] = cur.Trim().Length == 0 ? $"[sound:{file}]" : $"{cur}[sound:{file}]";
                    notes.Add(a.Kind); totalBytes += a.Data.Length;
                }
            }
            if (gif is { } anim)
            {
                if (anim.Note is not null) warnings.Add(anim.Note);
                if (MediaFields.GifField(fields, config.GifField, screenshotFile, config.GifReplacesScreenshot) is not { } field) warnings.Add("no GIF field (set it in Settings → Mining)");
                else
                {
                    var file = await Anki.StoreMediaAsync($"hachidori-ffxiv-{Guid.NewGuid():N}.{anim.Ext}", anim.Data, lifetime.Token).ConfigureAwait(false);
                    uploadedMedia.Add(file);
                    var cur = updates.TryGetValue(field, out var pending) ? pending : fields.First(f => f.Name == field).Value;
                    var updated = MediaFields.WithGif(cur, file, screenshotFile);
                    updates[field] = updated;
                    if (config.GifReplacesScreenshot && !string.IsNullOrWhiteSpace(screenshotFile) && cur.Contains(screenshotFile, StringComparison.Ordinal) && !updated.Contains(screenshotFile, StringComparison.Ordinal)) replacedScreenshot = screenshotFile;
                    notes.Add($"{anim.Ext.ToUpperInvariant()} ({anim.Data.Length / 1024} KB)"); totalBytes += anim.Data.Length;
                }
            }
            if (translation is not null)
            {
                var field = fields.FirstOrDefault(f => string.Equals(f.Name, config.TranslationField.Trim(), StringComparison.OrdinalIgnoreCase)).Name;
                if (field is null) warnings.Add($"no “{config.TranslationField}” field for the translation");
                else if (fields.First(f => f.Name == field).Value.Trim().Length == 0) { updates[field] = WebUtility.HtmlEncode(translation).Replace("\n", "<br>"); notes.Add("translation"); }
            }
            if (updates.Count > 0) await Anki.UpdateFieldsAsync(noteId, updates, lifetime.Token).ConfigureAwait(false);
        }
        catch { foreach (var u in uploadedMedia) await Anki.DeleteMediaAsync(u, CancellationToken.None).ConfigureAwait(false); throw; }

        if (replacedScreenshot is not null) await Anki.DeleteMediaAsync(replacedScreenshot, CancellationToken.None).ConfigureAwait(false);
        var elapsed = PerfTelemetry.ElapsedMs(started);
        PerfTelemetry.RecordOp("media.attach", elapsed, ok: warnings.Count == 0, bytes: totalBytes);
        DiagnosticLog.Write("media", $"Attach finished (audio={audio is not null}, anim={gif?.Ext ?? "none"}, translation={translation is not null}, warnings={warnings.Count})", warnings.Count > 0 ? DiagLevel.Warn : DiagLevel.Info, op, Math.Round(elapsed, 1));
        var summary = notes.Count > 0 ? $"Added {string.Join(" and ", notes)}." : string.Empty;
        return warnings.Count > 0 ? $"{summary} Skipped {string.Join("; ", warnings)}.".Trim() : summary;
    }

    private async Task<(byte[] Data, string Ext, string Kind)?> SentenceAudioAsync(LineSpan? span, string sentence)
    {
        if (config.RecordVoiceLines && span is not null
            && await Task.Run(() => VoiceClipAsync(recorder, span)).ConfigureAwait(false) is { } clip)
            return (clip, "ogg", "voice line");
        if (!Tts.Enabled) return null;
        var (data, ext, mixedOst, _) = await SynthesizeTtsAsync(span?.Line.Text ?? sentence, ResolveBgmForTts(span)).ConfigureAwait(false);
        return (data, ext, mixedOst ? "TTS + OST audio" : "TTS audio");
    }

    public Task<(byte[] Data, string Ext, bool MixedOst, BgmSnapshot? Bgm)> TestTtsAsync(string text) => SynthesizeTtsAsync(text, config.TtsInjectOst ? Bgm.CurrentAt(Stopwatch.GetTimestamp()) : null);
    private BgmSnapshot? ResolveBgmForTts(LineSpan? span) => config.TtsInjectOst ? span?.Bgm ?? Bgm.CurrentAt(Stopwatch.GetTimestamp()) : null;

    private async Task<(byte[] Data, string Ext, bool MixedOst, BgmSnapshot? Bgm)> SynthesizeTtsAsync(string text, BgmSnapshot? bgmSnapshot)
    {
        var speech = await Tts.SpeakAsync(text).ConfigureAwait(false);
        if (AudioClips.DecodeAudio(speech) is not { } decoded) return (speech, AudioClips.Extension(speech) ?? "mp3", false, null);

        var (samples, rate) = decoded;
        if (config.TtsInjectOst)
        {
            if (bgmSnapshot is null) DiagnosticLog.Write("ost", "Skipped OST mix into TTS: no active BGM track detected.");
            else if ((config.TtsOstRespectMute || config.TtsOstBalance == TtsOstBalance.MatchInGame) && bgmSnapshot.Muted) DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: game BGM is muted ({bgmSnapshot.DisplayName}).");
            else if (OstBalance.Level(config.TtsOstBalance, config.TtsOstCustomLevel, bgmSnapshot.MusicVolume, bgmSnapshot.VoiceVolume, bgmSnapshot.Muted) is var ostVolume && ostVolume <= 0.001f)
                DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: effective OST level is 0 ({bgmSnapshot.DisplayName}).");
            else
            {
                const int outputRate = 48000;
                var (prepared, ostStart) = (AudioClips.PrepareTtsForOst(samples, rate, outputRate), Math.Max(0.0, bgmSnapshot.ElapsedSeconds - AudioClips.OstPreRollSeconds));
                var ostSlice = await Task.Run(() => Bgm.ExtractSlice(bgmSnapshot, ostStart, prepared.TotalSamples, outputRate)).ConfigureAwait(false);
                if (ostSlice is null) DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: failed to extract slice from {bgmSnapshot.FilePath} @ {ostStart:0.0}s.");
                else if (AudioClips.MixPreparedTtsWithOst(samples, rate, prepared, ostSlice, ostVolume, outputRate) is { MixedOst: true, Samples: var mixed })
                {
                    DiagnosticLog.Write("ost", $"Mixed {bgmSnapshot.DisplayName} @ {ostStart:0.0}s ({(bgmSnapshot.FromEngineClock ? "engine" : "wall")} clock, {config.TtsOstBalance} {ostVolume:0.00}) into TTS ({mixed.Length / (double)outputRate:0.0}s).");
                    return (AudioClips.EncodeOpus(mixed, outputRate, bitrate: 64000), "ogg", true, bgmSnapshot);
                }
                else DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: extracted OST slice was silent ({bgmSnapshot.DisplayName} @ {ostStart:0.0}s).");
            }
        }
        return AudioClips.Extension(speech) == "wav" ? (AudioClips.EncodeOpus(AudioClips.Normalize(AudioClips.Trim(samples, rate)), rate), "ogg", false, null) : (speech, AudioClips.Extension(speech) ?? "mp3", false, null);
    }

    private async Task<byte[]?> VoiceClipAsync(GameAudioRecorder? rec, LineSpan span)
    {
        var detectedVoice = await WaitForDelayedVoiceAsync(span, 80).ConfigureAwait(false);
        if (detectedVoice is not null) return await RecordConfirmedVoiceAsync(rec, span, detectedVoice).ConfigureAwait(false);
        if (await StoryVoiceAsync(span).ConfigureAwait(false) is { } named && TryExtractScdFallbackForMode(named, span, "Voice file found through the line's text") is { } fromText) return fromText;
        if (Voices.HooksActive) { DiagnosticLog.Write("voice", $"No native voice matched {span.Line.Source} span (chars={span.Line.Text.Length}); falling back to TTS."); return null; }
        if (rec is not { Running: true } || rec.Ring.Written == 0) return null;

        var ring = rec.Ring;
        int rate = ring.SampleRate, frameSize = rate / AudioClips.FramesPerSecond;
        long start = ring.IndexAt(span.Start) - rate * 3 / 10, startTicks = span.Start - (long)(0.3 * Stopwatch.Frequency), maxEnd = start + rate * (long)Math.Clamp(config.MaxLineSeconds, 3, 60);
        var beforeSamples = ring.Read(start - rate * 2, start);
        PluginAudio.MaskOverlappingSamples(beforeSamples, startTicks - 2 * Stopwatch.Frequency, rate);
        var (before, ratio, levels) = (AudioClips.FrameLevels(beforeSamples, rate), Math.Clamp(config.VoiceDetectionRatio, 1.1f, 10f), new List<float>());

        while (rec.Running && Math.Max(0, ring.Written - ring.Capacity) <= Math.Max(0, start))
        {
            var lineEnd = Timeline.EndOf(span);
            long boundary = lineEnd is { } ticks ? ring.IndexAt(ticks) : long.MaxValue, limit = Math.Min(boundary, maxEnd);
            long recordedThrough = ring.IndexAt(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 10), scanEnd = Math.Min(limit, recordedThrough);
            var count = (int)(Math.Max(0, scanEnd - start) / frameSize);
            if (count > levels.Count)
            {
                var off = levels.Count * frameSize;
                var samples = ring.Read(start + off, start + count * frameSize);
                PluginAudio.MaskOverlappingSamples(samples, startTicks + (long)(off * (double)Stopwatch.Frequency / rate), rate);
                levels.AddRange(AudioClips.FrameLevels(samples, rate));
            }
            var voice = AudioClips.FindVoice(before, CollectionsMarshal.AsSpan(levels)[..count], ratio);
            if (voice is { } range && (scanEnd >= limit || range.Finished))
            {
                long from = start + range.Start * frameSize - rate, to = start + range.End * frameSize + rate, avail = Math.Min(to, boundary);
                if (recordedThrough >= avail) { var clip = ring.Read(from, avail); Array.Resize(ref clip, (int)(to - from)); return AudioClips.EncodeOpus(AudioClips.Normalize(clip), rate); }
            }
            else if (voice is null && (scanEnd >= limit || count >= AudioClips.VoiceOnsetFrames)) return null;
            await Task.Delay(150).ConfigureAwait(false);
        }
        return null;
    }

    private async Task<byte[]?> RecordConfirmedVoiceAsync(GameAudioRecorder? rec, LineSpan span, VoicePlaybackEvent voice)
    {
        if (UsesGameFileVoice || !PlatformInfo.Current.SupportsProcessAudioLoopback)
        {
            // The whole line is on disk already, so there is no need to wait for it to finish playing.
            if (TryExtractScdFallbackForMode(voice, span, $"Game-file voice ({config.VoiceBgmMixMode})") is { } fromFiles) return fromFiles;
            if (!gameFileVoiceFailed) DiagnosticLog.Write("voice", $"Could not read {voice.DisplayName} from the game files; recording live audio from now on.", DiagLevel.Warn);
            gameFileVoiceFailed = true;
        }
        if (rec is not { Running: true } || rec.Ring.Written == 0) return TryExtractScdFallbackForMode(voice, span, "Loopback unavailable");

        var (ring, rate) = (rec.Ring, rec.Ring.SampleRate);
        long voiceStartIdx = ring.IndexAt(voice.StartTicks), from = Math.Max(0, voiceStartIdx - rate * 3 / 10), maxEnd = voiceStartIdx + rate * (long)Math.Clamp(config.MaxLineSeconds, 3, 60), finalEnd = from;

        if (voice.DurationSeconds is null)
        {
            var durDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
            while (voice.DurationSeconds is null && Stopwatch.GetTimestamp() < durDeadline) await Task.Delay(25).ConfigureAwait(false);
        }

        while (rec.Running && Math.Max(0, ring.Written - ring.Capacity) <= from)
        {
            var lineEnd = Timeline.EndOf(span);
            long limit = Math.Min(lineEnd is { } ticks ? ring.IndexAt(ticks) : long.MaxValue, maxEnd), recordedThrough = ring.IndexAt(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 10);
            long target = voice.DurationSeconds is { } dur ? Math.Min(limit, voiceStartIdx + (long)Math.Round((dur + 0.6) * rate))
                : voice.EndTicks is { } endTicks ? Math.Min(limit, ring.IndexAt(endTicks) + rate * 5 / 10) : lineEnd is not null ? limit : maxEnd;
            if (recordedThrough >= target) { finalEnd = target; break; }
            await Task.Delay(100).ConfigureAwait(false);
        }

        if (finalEnd <= from)
        {
            if (TryExtractScdFallbackForMode(voice, span, "Loopback buffer aged out") is { } cleanScd) return cleanScd;
            DiagnosticLog.Write("voice", $"No loopback audio window available for {voice.DisplayName} (evicted or ended before start); falling back to TTS.");
            return null;
        }

        long clipFrom = voice.StartTicks + (long)((from - voiceStartIdx) * (double)Stopwatch.Frequency / rate), clipEnd = voice.StartTicks + (long)((finalEnd - voiceStartIdx) * (double)Stopwatch.Frequency / rate);
        if (PluginAudio.Overlaps(clipFrom, clipEnd))
        {
            if (TryExtractScdFallbackForMode(voice, span, "Plugin pronunciation overlapped loopback") is { } cleanScd) return cleanScd;
            DiagnosticLog.Write("voice", $"Plugin pronunciation overlapped loopback for {voice.DisplayName}, and direct SCD decode was unavailable; using loopback clip.");
        }

        var clip = ring.Read(from, finalEnd);
        if (AudioClips.FindPeak(clip) <= 1e-4f) { DiagnosticLog.Write("voice", $"Loopback clip for {voice.DisplayName} was digital silence (game muted?); falling back to TTS."); return null; }
        DiagnosticLog.Write("voice", $"Recorded game voice {voice.DisplayName} ({clip.Length / (double)rate:0.0}s, scdDur={(voice.DurationSeconds is { } d ? $"{d:0.0}s" : "n/a")}).");
        return AudioClips.EncodeOpus(AudioClips.Normalize(clip), rate);
    }

    private byte[]? TryExtractScdFallbackForMode(VoicePlaybackEvent voice, LineSpan span, string reason)
    {
        if (config.VoiceBgmMixMode == VoiceBgmMixMode.VoiceOnly) return TryExtractVoiceFromScd(voice, null, 0f, false, reason);
        var bgm = span.Bgm ?? Bgm.CurrentAt(voice.StartTicks);
        if (config.VoiceBgmMixMode == VoiceBgmMixMode.CustomOstMix) return TryExtractVoiceFromScd(voice, bgm, config.VoiceOstVolume, config.VoiceOstRespectMute, reason);
        return TryExtractVoiceFromScd(voice, bgm, bgm is not null ? AudioClips.ComputeInGameOstLevel(bgm.MusicVolume, bgm.VoiceVolume, bgm.Muted) : 0f, true, reason);
    }

    private byte[]? TryExtractVoiceFromScd(VoicePlaybackEvent voice, BgmSnapshot? bgmSnapshot, float ostVolume, bool respectMute, string reason)
    {
        try
        {
            var scd = DalamudServices.DataManager?.GetFile<ScdFile>(voice.FilePath);
            if (scd is null || ScdVoiceExtractor.TryDecode(scd) is not { Samples.Length: > 0 } audio) return null;
            const int outputRate = 48000;
            var samples48k = AudioClips.Resample(audio.Samples, audio.SampleRate, outputRate);
            if (AudioClips.FindPeak(samples48k) <= 1e-4f) return null;

            if (ostVolume > 0.001f && bgmSnapshot is not null && !(respectMute && bgmSnapshot.Muted))
            {
                var prepared = AudioClips.PrepareVoiceForOst(audio.Samples, audio.SampleRate, outputRate);
                var ostStart = Math.Max(0.0, bgmSnapshot.ElapsedSeconds + Math.Max(0.0, (voice.StartTicks - bgmSnapshot.CapturedAtTicks) / (double)Stopwatch.Frequency) - AudioClips.OstPreRollSeconds);
                if (Bgm.ExtractSlice(bgmSnapshot, ostStart, prepared.TotalSamples, outputRate) is { } ostSlice
                    && AudioClips.MixPreparedVoiceWithOst(audio.Samples, audio.SampleRate, prepared, ostSlice, ostVolume, outputRate) is { MixedOst: true, Samples: var mixed })
                {
                    DiagnosticLog.Write("voice", $"{reason} for {voice.DisplayName}; mixed clean SCD voice + {bgmSnapshot.DisplayName} @ {ostStart:0.0}s (ostLevel={ostVolume:0.00}, {mixed.Length / (double)outputRate:0.0}s).");
                    return AudioClips.EncodeOpus(mixed, outputRate, bitrate: 64000);
                }
            }
            DiagnosticLog.Write("voice", $"{reason} for {voice.DisplayName}; extracted clean voice directly from SCD ({samples48k.Length / (double)outputRate:0.0}s).");
            return AudioClips.EncodeOpus(AudioClips.Normalize(samples48k), outputRate);
        }
        catch (Exception ex) { DiagnosticLog.Write("voice", $"Clean SCD voice extraction failed for {voice.DisplayName}: {ex.Message}"); return null; }
    }

    private async Task<string?> TranslateAsync(LineSpan? span, string sentence)
    {
        if (config.UseOfficialTranslation && await OfficialTranslationAsync(span?.Line.Text ?? sentence).ConfigureAwait(false) is { } official) return official;
        var history = capture.HistorySnapshot().Where(static l => l.Source is LineSource.Talk or LineSource.BattleTalk).ToList();
        int index = span is null ? -1 : history.IndexOf(span.Line), n = config.DialogueContextLength;
        List<string> context = n == 0 || history.Count == 0 ? [] : n < 0 ? history.Select(static l => l.Text).ToList()
            : index < 0 ? history.Skip(Math.Max(0, history.Count - n)).Select(static l => l.Text).ToList()
            : history.Skip(Math.Max(0, index - n)).Take(Math.Min(history.Count, index + 1 + n) - Math.Max(0, index - n)).Select(static l => l.Text).ToList();
        return await Translator.TranslateAsync(span?.Line.Text ?? sentence, context, span?.Line.Speaker ?? string.Empty, "FINAL FANTASY XIV", lifetime.Token).ConfigureAwait(false);
    }

    private async Task<string?> OfficialTranslationAsync(string line)
    {
        try
        {
            var official = await story.OfficialAsync(line, config.TranslationProvider == TranslationProvider.DeepL ? config.DeepLTargetLanguage : config.TranslationLanguage).ConfigureAwait(false);
            DiagnosticLog.Write("translate", official is null ? "Not a story line with an official translation; asking the AI provider." : "Used the game's official translation.");
            return official;
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested) { DiagnosticLog.Write("translate", $"Could not read the official translation: {ex.Message}", DiagLevel.Warn); return null; }
    }

    private bool IsVoiceStillPlaying(LineSpan span) => Timeline.VoiceOf(span) is { } v && Stopwatch.GetTimestamp() < (VoiceSettleEndTicks(v) ?? (v.StartTicks + 2 * Stopwatch.Frequency));

    private async Task<(byte[] Data, string Ext, string? Note)?> TryAwaitCachedClipAsync(LineSpan span)
    {
        if (clipCache.TryGetEncodeTask(span.Start) is not { } task) return null;
        try { return await task.ConfigureAwait(false); } catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { return null; }
    }

    private async Task<(byte[] Data, string Ext, string? Note)?> AnimationAsync(LineSpan? span)
    {
        if (span is not null)
        {
            if (await TryAwaitCachedClipAsync(span).ConfigureAwait(false) is { } cached) return cached;
            if (!config.GifWholeLine && config.MaxCachedClips > 0 && Timeline.EndOf(span) is null)
            {
                var clipDeadline = span.Start + Stopwatch.Frequency * (Math.Clamp(config.GifSeconds, 1, 10) + 1);
                while (Stopwatch.GetTimestamp() < clipDeadline && clipCache.TryGetEncodeTask(span.Start) is null) await Task.Delay(100, lifetime.Token).ConfigureAwait(false);
                if (await TryAwaitCachedClipAsync(span).ConfigureAwait(false) is { } full) return full;
            }
            if (config.GifWholeLine && Timeline.EndOf(span) is null)
            {
                var maxEnd = span.Start + Stopwatch.Frequency * ClipBudget.ClampMaxSeconds(config.GifMaxSeconds);
                while (!lifetime.IsCancellationRequested && Timeline.EndOf(span) is null && Stopwatch.GetTimestamp() < maxEnd)
                {
                    if (clipCache.TryGetEncodeTask(span.Start) is not null) break;
                    if (!IsVoiceStillPlaying(span) && !(Frames.SnapshotActiveLine(span.Line.Id) is null && Stopwatch.GetTimestamp() < span.Start + Stopwatch.Frequency)) break;
                    await Task.Delay(100, lifetime.Token).ConfigureAwait(false);
                }
                if (await TryAwaitCachedClipAsync(span).ConfigureAwait(false) is { } completed) return completed;
                if (Frames.SnapshotActiveLine(span.Line.Id) is { Frames.Count: >= 2 } liveWholeLine)
                {
                    try { return await Task.Run(() => clipCache.EncodeGatedAsync(liveWholeLine.Frames, liveWholeLine.Fps, lifetime.Token), lifetime.Token).ConfigureAwait(false); }
                    finally { liveWholeLine.Release(); }
                }
            }
        }
        var historicalEnded = span is not null && Timeline.EndOf(span) is not null;
        var from = span?.Start ?? Stopwatch.GetTimestamp() - Stopwatch.Frequency * (long)Math.Clamp(config.GifSeconds, 1, 10);
        var recorded = Frames.FramesFromWithFps(from, allowLatestFallback: !historicalEnded);
        if (recorded is null && !historicalEnded) recorded = await Frames.RecordNowAsync(lifetime.Token).ConfigureAwait(false);
        if (recorded is not { Frames.Count: >= 2 } clip)
            return historicalEnded ? null : throw new InvalidOperationException(Frames.Error ?? "no frames recorded yet");
        try { return await Task.Run(() => clipCache.EncodeGatedAsync(clip.Frames, clip.Fps, lifetime.Token), lifetime.Token).ConfigureAwait(false); }
        finally { clip.Release(); }
    }

    public void Dispose()
    {
        try { lifetime.Cancel(); } catch { }
        capture.LineCaptured -= OnLine; Voices.VoicePlayed -= OnVoicePlayed; Frames.ClipReady -= clipCache.Add; Frames.LineScreenshotReady -= OnLineScreenshot;
        foreach (IDisposable? d in new IDisposable?[] { clipCache, recorder, Voices, Frames, Tts, Translator, Anki, lifetime }) d?.Dispose();
    }
}
