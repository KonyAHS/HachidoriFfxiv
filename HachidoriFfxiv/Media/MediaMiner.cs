using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Media;

/// <summary>Summary of cached media available for a captured dialogue line.</summary>
public readonly record struct LineMediaStatus(bool HasScreenshot, bool HasVoice, bool HasClip);

/// <summary>
/// Card media from the game itself, replacing GSM: a screenshot (sent with the note through
/// Hachidori), the line's voice recorded from the game or spoken by a TTS engine, and a GIF of
/// the line. Audio and GIF are attached through AnkiConnect once Hachidori has added the note.
/// </summary>
public sealed class MediaMiner : IDisposable
{
    private readonly Configuration config;
    private readonly TextCapture capture;
    private GameAudioRecorder? recorder;
    private int recorderBufferSeconds;

    public MediaMiner(Configuration config, TextCapture capture, Func<string?>? ankiApiKey = null)
    {
        this.config = config;
        this.capture = capture;
        Timeline = new LineTimeline(
            () => config.CacheLineScreenshots ? Math.Clamp(config.MaxCachedScreenshots, 0, 100) : 0,
            () => config.CacheReplayAudio ? Math.Clamp(config.MaxCachedReplayAudio, 0, 100) : 0);
        Frames = new GameFrames(config)
        {
            IsLineStillOpen = id => Timeline.FindById(id) is { } s && Timeline.EndOf(s) is null,
            GetLineStopInfo = GetLineClipStopInfo,
        };
        Voices = new VoiceLineTracker(config.VoiceLoadSoundFileSigOverride, config.VoicePlaySpecificSoundSigOverride);
        Tts = new TtsClient(config);
        Anki = new AnkiConnect(() => config.AnkiConnectUrl, ankiApiKey);
        Translator = new Translator(config);
        capture.LineCaptured += OnLine;
        Voices.VoicePlayed += OnVoicePlayed;
        Frames.ClipReady += OnClip;
        Frames.LineScreenshotReady += OnLineScreenshot;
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

    /// <summary>Whether anything beyond Hachidori's own note needs AnkiConnect.</summary>
    public bool AttachesMedia => config.RecordVoiceLines || Tts.Enabled || config.CaptureGif || config.TranslationEnabled;

    private bool NeedsBgmTracking =>
        (Tts.Enabled && config.TtsInjectOst)
        || (config.RecordVoiceLines && config.VoiceBgmMixMode != VoiceBgmMixMode.VoiceOnly);

    private void OnVoicePlayed(VoicePlaybackEvent voice) => Timeline.OnVoicePlayed(voice);

    private void OnLineScreenshot(long lineId, byte[] jpeg) => Timeline.SetScreenshot(lineId, jpeg);

    private LineClipStopInfo GetLineClipStopInfo(long lineId)
    {
        var span = Timeline.FindById(lineId);
        if (span is null)
            return new LineClipStopInfo(Ended: true, EndTicks: null);
        if (Timeline.EndOf(span) is { } lineEnd)
            return new LineClipStopInfo(Ended: true, EndTicks: lineEnd);
        var voice = Timeline.VoiceOf(span);
        if (voice is not null)
        {
            var now = Stopwatch.GetTimestamp();
            var settleTicks = (long)Math.Round(ClipBudget.VoiceEndSettleSeconds * Stopwatch.Frequency);
            var minOpenEnd = span.Start + Stopwatch.Frequency / 2;
            if (voice.EndTicks is { } voiceEnd)
            {
                var stopAt = Math.Max(minOpenEnd, voiceEnd + settleTicks);
                if (now >= stopAt)
                    return new LineClipStopInfo(Ended: true, EndTicks: stopAt);
            }
            else if (voice.DurationSeconds is { } dur && dur > 0)
            {
                var stopAt = Math.Max(minOpenEnd, voice.StartTicks + (long)Math.Round((dur + ClipBudget.VoiceEndSettleSeconds) * Stopwatch.Frequency));
                if (now >= stopAt)
                    return new LineClipStopInfo(Ended: true, EndTicks: stopAt);
            }
        }
        return new LineClipStopInfo(Ended: false, EndTicks: null);
    }

    private void OnLine(GameLine line)
    {
        var now = Stopwatch.GetTimestamp();
        BgmSnapshot? bgm = null;
        if (line.Source is LineSource.Talk or LineSource.BattleTalk && NeedsBgmTracking)
            bgm = Bgm.CaptureNow(now);
        Timeline.OnLine(line, now, bgm);
        if (line.Source is LineSource.Talk or LineSource.BattleTalk)
            Frames.OnLineStarted(now, line.Id);
    }

    /// <summary>Call once per frame from UiBuilder.Draw.</summary>
    public void Draw()
    {
        var now = Stopwatch.GetTimestamp();
        Timeline.OnWindows(capture.TalkVisible, capture.BattleTalkVisible, now);
        Frames.PollActiveLine(now);
        Frames.Draw();
        Voices.Update(now);
        if (NeedsBgmTracking || config.RecordVoiceLines)
            Bgm.Update(now);
        var wantedBuffer = Math.Clamp(config.VoiceBufferSeconds, 30, 300);
        // On Wine/Linux/Steam Deck/macOS (and pre-2004 Windows), per-process WASAPI loopback is unavailable.
        // When native voice hooks are active (or on macOS where CoreAudio has no loopback), clean game-file
        // .scd voice + OST extraction avoids system-wide audio bleed and saves the ~23 MB loopback ring buffer.
        var needLoopbackRecorder = config.RecordVoiceLines
            && (PlatformInfo.Current.SupportsProcessAudioLoopback
                || (PlatformInfo.Current.HostOs != HostOsKind.MacOs && !Voices.HooksActive));
        if (needLoopbackRecorder && (recorder is null || (recorderBufferDirty && recorderBufferSeconds != wantedBuffer)))
        {
            recorderBufferDirty = false;
            var oldRecorder = recorder;
            recorder = new GameAudioRecorder(wantedBuffer);
            recorderBufferSeconds = wantedBuffer;
            recorder.Start();
            if (oldRecorder is not null)
                _ = Task.Run(() => { try { oldRecorder.Dispose(); } catch { } });
        }
        else if (!needLoopbackRecorder && recorder is not null)
        {
            recorderBufferDirty = false;
            var oldRecorder = recorder;
            recorder = null;
            recorderBufferSeconds = 0;
            _ = Task.Run(() => { try { oldRecorder.Dispose(); } catch { } });
        }
    }

    /// <summary>Cached media badges for one captured line, for the backlog drawer.</summary>
    public LineMediaStatus GetLineMediaStatus(long lineId)
    {
        var span = Timeline.FindById(lineId);
        if (span is null)
            return default;
        var hasShot = Timeline.ScreenshotOf(span) is { Length: > 0 };
        var (cachedAudio, cachedIsTts) = Timeline.ReplayAudioOf(span);
        var hasVoice = Timeline.VoiceOf(span) is not null || (cachedAudio is { Length: > 0 } && !cachedIsTts);
        bool hasClip;
        lock (clips)
            hasClip = clips.Any(c => c.Start == span.Start);
        return new LineMediaStatus(hasShot, hasVoice, hasClip);
    }

    /// <summary>True when <paramref name="lineId"/> has a replayable cached voice, loopback recording, or TTS fallback.</summary>
    public bool CanReplayLineVoice(long lineId)
    {
        var span = Timeline.FindById(lineId);
        if (span is null)
            return false;
        if (Timeline.VoiceOf(span) is not null)
            return true;
        if (Timeline.ReplayAudioOf(span).Audio is { Length: > 0 })
            return true;
        if (Tts.Enabled)
            return true;
        if (config.RecordVoiceLines && !Voices.HooksActive && recorder is { Running: true } rec)
        {
            var ring = rec.Ring;
            if (ring.Written > 0)
            {
                var startIdx = ring.IndexAt(span.Start) - ring.SampleRate * 3 / 10;
                if (Math.Max(0, ring.Written - ring.Capacity) <= Math.Max(0, startIdx))
                    return true;
            }
        }
        return false;
    }

    /// <summary>The cached JPEG captured while <paramref name="lineId"/> was on screen, if still retained.</summary>
    public byte[]? GetLineScreenshot(long lineId) =>
        Timeline.FindById(lineId) is { } span ? Timeline.ScreenshotOf(span) : null;

    /// <summary>
    /// Decodes playable audio for replaying a captured line (returns cached bytes immediately on repeat,
    /// else prefers clean native SCD voice extraction, else loopback recording, else TTS when enabled).
    /// </summary>
    public async Task<byte[]?> GetLineVoiceReplayAsync(long lineId)
    {
        var span = Timeline.FindById(lineId);
        if (span is null)
            return null;

        var voice = Timeline.VoiceOf(span);
        var (cachedAudio, cachedIsTts) = Timeline.ReplayAudioOf(span);
        if (cachedAudio is { Length: > 0 } && (!cachedIsTts || voice is null))
            return cachedAudio;

        // If replayed moments after a line appeared while still open, allow a brief window for delayed voice onset.
        if (voice is null && Voices.HooksActive && Timeline.EndOf(span) is null)
        {
            var waitUntil = span.Start + (long)(1.8 * Stopwatch.Frequency);
            while (voice is null && Timeline.EndOf(span) is null && Stopwatch.GetTimestamp() < waitUntil)
            {
                await Task.Delay(60).ConfigureAwait(false);
                voice = Timeline.VoiceOf(span);
            }
        }

        if (voice is not null)
        {
            var clean = await Task.Run(() => TryExtractCleanVoiceFromScd(voice, "Voice line replay")).ConfigureAwait(false);
            if (clean is { Length: > 0 })
            {
                Timeline.SetReplayAudio(lineId, clean, isTts: false);
                return clean;
            }
        }

        if (config.RecordVoiceLines && recorder is { Running: true } rec)
        {
            var clip = await Task.Run(() => VoiceClipAsync(rec, span)).ConfigureAwait(false);
            if (clip is { Length: > 0 })
            {
                Timeline.SetReplayAudio(lineId, clip, isTts: false);
                return clip;
            }
        }

        if (Tts.Enabled)
        {
            var bgmSnapshot = ResolveBgmForTts(span);
            var (data, _, _, _) = await SynthesizeTtsAsync(span.Line.Text, bgmSnapshot).ConfigureAwait(false);
            if (data is { Length: > 0 })
            {
                if (Timeline.EndOf(span) is not null)
                    Timeline.SetReplayAudio(lineId, data, isTts: true);
                return data;
            }
        }

        return null;
    }

    /// <summary>
    /// A JPEG of the game for {screenshot}, or null when it is turned off.
    /// When mining a past dialogue line whose window has already moved on, returns that line's
    /// cached JPEG instead of capturing the unrelated current screen.
    /// </summary>
    public async Task<ScreenshotMedia?> ScreenshotAsync(long? lineId = null, string? sentence = null)
    {
        if (!config.CaptureScreenshot)
            return null;

        var span = Timeline.Resolve(lineId, sentence);
        if (span is not null && Timeline.EndOf(span) is not null)
        {
            var cached = Timeline.ScreenshotOf(span);
            if (cached is { Length: > 0 })
                return MakeScreenshotMedia(cached);
            // The line already ended and its cached still was evicted or never captured:
            // avoid attaching an unrelated current-screen frame.
            return null;
        }

        try
        {
            var jpeg = await Frames.ScreenshotAsync().ConfigureAwait(false);
            return MakeScreenshotMedia(jpeg);
        }
        catch when (span is not null && Timeline.ScreenshotOf(span) is { Length: > 0 } fallback)
        {
            return MakeScreenshotMedia(fallback);
        }
    }

    private static ScreenshotMedia MakeScreenshotMedia(byte[] jpeg) =>
        new(Guid.NewGuid().ToString("N"), $"hachidori-screenshot-{Guid.NewGuid():D}.jpg", Convert.ToBase64String(jpeg));

    /// <summary>Adds the sentence audio and GIF to a note Hachidori just added. Returns a short summary.</summary>
    public async Task<string> AttachAsync(long noteId, string sentence, string? screenshotFile, long? lineId = null)
    {
        var op = DiagnosticLog.NewOp("attach");
        var started = DiagnosticLog.Now();
        var span = Timeline.Resolve(lineId, sentence);
        var notes = new List<string>();
        var warnings = new List<string>();

        var audioTask = SentenceAudioAsync(span, sentence);
        var gifTask = config.CaptureGif ? AnimationAsync(span) : Task.FromResult<(byte[] Data, string Ext, string? Note)?>(null);
        var translationTask = config.TranslationEnabled ? TranslateAsync(span, sentence) : Task.FromResult<string?>(null);
        (byte[] Data, string Ext, string Kind)? audio = null;
        (byte[] Data, string Ext, string? Note)? gif = null;
        string? translation = null;
        try { audio = await audioTask.ConfigureAwait(false); }
        catch (Exception ex) { warnings.Add($"audio: {ex.Message}"); }
        try { gif = await gifTask.ConfigureAwait(false); }
        catch (Exception ex) { warnings.Add($"animation: {ex.Message}"); }
        try { translation = await translationTask.ConfigureAwait(false); }
        catch (Exception ex) { warnings.Add($"translation: {ex.Message}"); }
        if (audio is null && gif is null && translation is null)
        {
            var elapsedEmpty = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("media.attach", elapsedEmpty, ok: warnings.Count == 0);
            if (warnings.Count > 0)
                DiagnosticLog.Write("media", $"Attach skipped ({string.Join("; ", warnings)})", DiagLevel.Warn, op, Math.Round(elapsedEmpty, 1));
            return warnings.Count > 0 ? string.Join("; ", warnings) : string.Empty;
        }

        var fields = await Anki.FieldsAsync(noteId, lifetime.Token).ConfigureAwait(false);
        var updates = new Dictionary<string, string>();
        var uploadedMedia = new List<string>();
        string? replacedScreenshot = null;
        long totalBytes = 0;
        try
        {
            if (audio is { } a)
            {
                var field = MediaFields.SentenceAudioField(fields, config.SentenceAudioField);
                if (field is null)
                {
                    warnings.Add("no sentence audio field (set it in Settings → Mining)");
                }
                else
                {
                    var file = await Anki.StoreMediaAsync($"hachidori-ffxiv-{Guid.NewGuid():N}.{a.Ext}", a.Data, lifetime.Token).ConfigureAwait(false);
                    uploadedMedia.Add(file);
                    var current = fields.First(f => f.Name == field).Value;
                    updates[field] = current.Trim().Length == 0 ? $"[sound:{file}]" : $"{current}[sound:{file}]";
                    notes.Add(a.Kind);
                    totalBytes += a.Data.Length;
                }
            }

            if (gif is { } anim)
            {
                if (anim.Note is not null)
                    warnings.Add(anim.Note);
                var field = MediaFields.GifField(fields, config.GifField, screenshotFile, config.GifReplacesScreenshot);
                if (field is null)
                {
                    warnings.Add("no GIF field (set it in Settings → Mining)");
                }
                else
                {
                    var file = await Anki.StoreMediaAsync($"hachidori-ffxiv-{Guid.NewGuid():N}.{anim.Ext}", anim.Data, lifetime.Token).ConfigureAwait(false);
                    uploadedMedia.Add(file);
                    var current = updates.TryGetValue(field, out var pending) ? pending : fields.First(f => f.Name == field).Value;
                    var updated = MediaFields.WithGif(current, file, screenshotFile);
                    updates[field] = updated;
                    if (config.GifReplacesScreenshot
                        && !string.IsNullOrWhiteSpace(screenshotFile)
                        && current.Contains(screenshotFile, StringComparison.Ordinal)
                        && !updated.Contains(screenshotFile, StringComparison.Ordinal))
                    {
                        replacedScreenshot = screenshotFile;
                    }
                    notes.Add($"{anim.Ext.ToUpperInvariant()} ({anim.Data.Length / 1024} KB)");
                    totalBytes += anim.Data.Length;
                }
            }

            if (translation is not null)
            {
                var field = fields.FirstOrDefault(f => string.Equals(f.Name, config.TranslationField.Trim(), StringComparison.OrdinalIgnoreCase)).Name;
                if (field is null)
                {
                    warnings.Add($"no “{config.TranslationField}” field for the translation");
                }
                else if (fields.First(f => f.Name == field).Value.Trim().Length == 0)
                {
                    updates[field] = System.Net.WebUtility.HtmlEncode(translation).Replace("\n", "<br>");
                    notes.Add("translation");
                }
            }

            if (updates.Count > 0)
                await Anki.UpdateFieldsAsync(noteId, updates, lifetime.Token).ConfigureAwait(false);
        }
        catch
        {
            foreach (var uploaded in uploadedMedia)
                await Anki.DeleteMediaAsync(uploaded, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (replacedScreenshot is not null)
            await Anki.DeleteMediaAsync(replacedScreenshot, CancellationToken.None).ConfigureAwait(false);
        var elapsed = PerfTelemetry.ElapsedMs(started);
        PerfTelemetry.RecordOp("media.attach", elapsed, ok: warnings.Count == 0, bytes: totalBytes);
        DiagnosticLog.Write("media", $"Attach finished (audio={audio is not null}, anim={gif?.Ext ?? "none"}, translation={translation is not null}, warnings={warnings.Count})",
            warnings.Count > 0 ? DiagLevel.Warn : DiagLevel.Info, op, Math.Round(elapsed, 1));
        var summary = notes.Count > 0 ? $"Added {string.Join(" and ", notes)}." : string.Empty;
        return warnings.Count > 0 ? $"{summary} Skipped {string.Join("; ", warnings)}.".Trim() : summary;
    }

    /// <summary>The game's voice for the line, else TTS for the sentence (optionally mixed with clean OST), as (bytes, extension, description).</summary>
    private async Task<(byte[] Data, string Ext, string Kind)?> SentenceAudioAsync(LineSpan? span, string sentence)
    {
        if (config.RecordVoiceLines && span is not null
            && (recorder is { Running: true } || Voices.HooksActive || Timeline.VoiceOf(span) is not null))
        {
            var clip = await Task.Run(() => VoiceClipAsync(recorder, span)).ConfigureAwait(false);
            if (clip is not null)
                return (clip, "ogg", "voice line");
        }

        if (!Tts.Enabled)
            return null;
        var text = span?.Line.Text ?? sentence;
        var bgmSnapshot = ResolveBgmForTts(span);
        var (data, ext, mixedOst, _) = await SynthesizeTtsAsync(text, bgmSnapshot).ConfigureAwait(false);
        return (data, ext, mixedOst ? "TTS + OST audio" : "TTS audio");
    }

    /// <summary>Tests TTS synthesis (and clean OST injection when enabled) for Settings → Mining.</summary>
    public async Task<(byte[] Data, string Ext, bool MixedOst, BgmSnapshot? Bgm)> TestTtsAsync(string text)
    {
        var bgmSnapshot = config.TtsInjectOst ? Bgm.CurrentAt(Stopwatch.GetTimestamp()) : null;
        return await SynthesizeTtsAsync(text, bgmSnapshot).ConfigureAwait(false);
    }

    private BgmSnapshot? ResolveBgmForTts(LineSpan? span)
    {
        if (!config.TtsInjectOst)
            return null;
        return span?.Bgm ?? Bgm.CurrentAt(Stopwatch.GetTimestamp());
    }

    private async Task<(byte[] Data, string Ext, bool MixedOst, BgmSnapshot? Bgm)> SynthesizeTtsAsync(string text, BgmSnapshot? bgmSnapshot)
    {
        var speech = await Tts.SpeakAsync(text).ConfigureAwait(false);
        var decoded = AudioClips.DecodeAudio(speech);
        if (decoded is null)
            return (speech, AudioClips.Extension(speech) ?? "mp3", false, null);

        var (samples, rate) = decoded.Value;
        if (config.TtsInjectOst)
        {
            if (bgmSnapshot is null)
            {
                DiagnosticLog.Write("ost", "Skipped OST mix into TTS: no active BGM track detected.");
            }
            else if ((config.TtsOstRespectMute || config.TtsOstMatchInGameMix) && bgmSnapshot.Muted)
            {
                DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: game BGM is muted ({bgmSnapshot.DisplayName}).");
            }
            else
            {
                var ostVolume = config.TtsOstMatchInGameMix
                    ? AudioClips.ComputeInGameOstLevel(bgmSnapshot.MusicVolume, bgmSnapshot.VoiceVolume, bgmSnapshot.Muted)
                    : config.TtsOstVolume;
                if (ostVolume <= 0.001f)
                {
                    DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: effective OST level is 0 ({bgmSnapshot.DisplayName}).");
                }
                else
                {
                    const int outputRate = 48000;
                    var prepared = AudioClips.PrepareTtsForOst(samples, rate, outputRate);
                    var ostStartSeconds = Math.Max(0.0, bgmSnapshot.ElapsedSeconds - AudioClips.OstPreRollSeconds);
                    var ostSlice = await Task.Run(() => Bgm.ExtractSlice(bgmSnapshot, ostStartSeconds, prepared.TotalSamples, outputRate)).ConfigureAwait(false);
                    if (ostSlice is null)
                    {
                        DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: failed to extract slice from {bgmSnapshot.FilePath} @ {ostStartSeconds:0.0}s.");
                    }
                    else
                    {
                        var (mixed, mixedOst) = AudioClips.MixPreparedTtsWithOst(samples, rate, prepared, ostSlice, ostVolume, outputRate);
                        if (mixedOst)
                        {
                            var sourceTag = config.TtsOstMatchInGameMix ? $"in-game {ostVolume:0.00}" : $"custom {ostVolume:0.00}";
                            DiagnosticLog.Write("ost", $"Mixed {bgmSnapshot.DisplayName} @ {ostStartSeconds:0.0}s ({(bgmSnapshot.FromEngineClock ? "engine" : "wall")} clock, {sourceTag}) into TTS ({mixed.Length / (double)outputRate:0.0}s).");
                            return (AudioClips.EncodeOpus(mixed, outputRate, bitrate: 64000), "ogg", true, bgmSnapshot);
                        }
                        DiagnosticLog.Write("ost", $"Skipped OST mix into TTS: extracted OST slice was silent ({bgmSnapshot.DisplayName} @ {ostStartSeconds:0.0}s).");
                    }
                }
            }
        }

        if (AudioClips.Extension(speech) == "wav")
            return (AudioClips.EncodeOpus(AudioClips.Normalize(AudioClips.Trim(samples, rate)), rate), "ogg", false, null);

        return (speech, AudioClips.Extension(speech) ?? "mp3", false, null);
    }

    /// <summary>The line's audio from the game recording or clean SCD extraction, or null when the line was not voiced.</summary>
    private async Task<byte[]?> VoiceClipAsync(GameAudioRecorder? rec, LineSpan span)
    {
        // Primary path: authoritative native voice playback events (LoadSoundFile + PlaySpecificSound hooks
        // and SoundManager active-pool companion, matching TextToTalk / Echokraut).
        var detectedVoice = Timeline.VoiceOf(span);
        if (Voices.HooksActive)
        {
            // If mined right after the line appeared, wait briefly for a delayed voice onset while the line stays open.
            var waitUntil = span.Start + (long)(1.8 * Stopwatch.Frequency);
            while (detectedVoice is null && Timeline.EndOf(span) is null && Stopwatch.GetTimestamp() < waitUntil)
            {
                await Task.Delay(80).ConfigureAwait(false);
                detectedVoice = Timeline.VoiceOf(span);
            }

            if (detectedVoice is null)
            {
                DiagnosticLog.Write("voice", $"No native voice matched {span.Line.Source} span (chars={span.Line.Text.Length}); falling back to TTS.");
                return null;
            }

            return await RecordConfirmedVoiceAsync(rec, span, detectedVoice).ConfigureAwait(false);
        }

        if (detectedVoice is not null)
            return await RecordConfirmedVoiceAsync(rec, span, detectedVoice).ConfigureAwait(false);

        if (rec is not { Running: true } || rec.Ring.Written == 0)
            return null;

        // Fallback when native sound hooks are unavailable: RMS voice-over-background detector.
        var ring = rec.Ring;
        var rate = ring.SampleRate;
        var frameSize = rate / AudioClips.FramesPerSecond;
        var start = ring.IndexAt(span.Start) - rate * 3 / 10;
        var startTicks = span.Start - (long)(0.3 * Stopwatch.Frequency);
        var maxEnd = start + rate * (long)Math.Clamp(config.MaxLineSeconds, 3, 60);
        var beforeSamples = ring.Read(start - rate * 2, start);
        PluginAudio.MaskOverlappingSamples(beforeSamples, startTicks - 2 * Stopwatch.Frequency, rate);
        var before = AudioClips.FrameLevels(beforeSamples, rate);
        var ratio = Math.Clamp(config.VoiceDetectionRatio, 1.1f, 10f);
        var levels = new List<float>();
        while (rec.Running && Math.Max(0, ring.Written - ring.Capacity) <= Math.Max(0, start))
        {
            var lineEnd = Timeline.EndOf(span);
            var boundary = lineEnd is { } ticks ? ring.IndexAt(ticks) : long.MaxValue;
            var limit = Math.Min(boundary, maxEnd);
            // Allow packets to arrive before treating missing samples as quiet.
            var recordedThrough = ring.IndexAt(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 10);
            var scanEnd = Math.Min(limit, recordedThrough);
            var count = (int)(Math.Max(0, scanEnd - start) / frameSize);
            if (count > levels.Count)
            {
                var chunkOffset = levels.Count * frameSize;
                var samples = ring.Read(start + chunkOffset, start + count * frameSize);
                var chunkStartTicks = startTicks + (long)(chunkOffset * (double)Stopwatch.Frequency / rate);
                PluginAudio.MaskOverlappingSamples(samples, chunkStartTicks, rate);
                levels.AddRange(AudioClips.FrameLevels(samples, rate));
            }

            var voice = AudioClips.FindVoice(before, CollectionsMarshal.AsSpan(levels)[..count], ratio);
            if (voice is { } range && (scanEnd >= limit || range.Finished))
            {
                var from = start + range.Start * frameSize - rate;
                var to = start + range.End * frameSize + rate;
                var availableEnd = Math.Min(to, boundary);
                if (recordedThrough >= availableEnd)
                {
                    var clip = ring.Read(from, availableEnd);
                    // Fill any padding after the dialogue ends with silence.
                    Array.Resize(ref clip, (int)(to - from));
                    return AudioClips.EncodeOpus(AudioClips.Normalize(clip), rate);
                }
            }
            else if (voice is null && (scanEnd >= limit || count >= AudioClips.VoiceOnsetFrames))
            {
                return null;
            }

            // If mined during playback, wait for the rest of the line and its padding.
            await Task.Delay(150).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Builds a voice clip for a line confirmed voiced by FFXIV's sound engine, respecting
    /// <see cref="Configuration.VoiceBgmMixMode"/> (live in-game mix, clean SCD voice + custom OST level,
    /// or clean SCD voice only).
    /// </summary>
    private async Task<byte[]?> RecordConfirmedVoiceAsync(GameAudioRecorder? rec, LineSpan span, VoicePlaybackEvent voice)
    {
        var mixMode = config.VoiceBgmMixMode;
        if (mixMode == VoiceBgmMixMode.VoiceOnly)
        {
            var dry = TryExtractCleanVoiceFromScd(voice, "Voice-only card mix");
            if (dry is not null)
                return dry;
        }
        else if (mixMode == VoiceBgmMixMode.CustomOstMix)
        {
            var bgmSnapshot = span.Bgm ?? Bgm.CurrentAt(voice.StartTicks);
            var custom = TryExtractVoiceFromScdWithOst(
                voice,
                bgmSnapshot,
                config.VoiceOstVolume,
                config.VoiceOstRespectMute,
                "Custom voice + BGM card mix");
            if (custom is not null)
                return custom;
        }

        if (!PlatformInfo.Current.SupportsProcessAudioLoopback)
        {
            var cleanGameMix = TryExtractScdFallbackForMode(voice, span, "Clean game-file voice mix (no system audio bleed)");
            if (cleanGameMix is not null)
                return cleanGameMix;
        }

        if (rec is not { Running: true } || rec.Ring.Written == 0)
        {
            return TryExtractScdFallbackForMode(voice, span, "Loopback unavailable");
        }

        var ring = rec.Ring;
        var rate = ring.SampleRate;
        var voiceStartIdx = ring.IndexAt(voice.StartTicks);
        var from = Math.Max(0, voiceStartIdx - rate * 3 / 10);
        var maxEnd = voiceStartIdx + rate * (long)Math.Clamp(config.MaxLineSeconds, 3, 60);

        // Give the async SCD header lookup a short window to supply exact clip duration.
        if (voice.DurationSeconds is null)
        {
            var durDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
            while (voice.DurationSeconds is null && Stopwatch.GetTimestamp() < durDeadline)
                await Task.Delay(25).ConfigureAwait(false);
        }

        long finalEnd = from;
        while (rec.Running && Math.Max(0, ring.Written - ring.Capacity) <= from)
        {
            var lineEnd = Timeline.EndOf(span);
            var boundary = lineEnd is { } ticks ? ring.IndexAt(ticks) : long.MaxValue;
            var limit = Math.Min(boundary, maxEnd);
            var recordedThrough = ring.IndexAt(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 10);

            if (voice.DurationSeconds is { } dur)
            {
                var desiredEnd = voiceStartIdx + (long)Math.Round((dur + 0.6) * rate);
                var targetEnd = Math.Min(limit, desiredEnd);
                if (recordedThrough >= targetEnd)
                {
                    finalEnd = targetEnd;
                    break;
                }
            }
            else if (voice.EndTicks is { } endTicks)
            {
                var desiredEnd = ring.IndexAt(endTicks) + rate * 5 / 10;
                var targetEnd = Math.Min(limit, desiredEnd);
                if (recordedThrough >= targetEnd)
                {
                    finalEnd = targetEnd;
                    break;
                }
            }
            else
            {
                if (lineEnd is not null && recordedThrough >= limit)
                {
                    finalEnd = limit;
                    break;
                }
                if (recordedThrough >= maxEnd)
                {
                    finalEnd = maxEnd;
                    break;
                }
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        if (finalEnd <= from)
        {
            var cleanScd = TryExtractScdFallbackForMode(voice, span, "Loopback buffer aged out");
            if (cleanScd is not null)
                return cleanScd;
            DiagnosticLog.Write("voice", $"No loopback audio window available for {voice.DisplayName} (evicted or ended before start); falling back to TTS.");
            return null;
        }

        // If the plugin played pronunciation audio while this voice line was being captured,
        // process/system loopback will contain that pronunciation mixed over the game voice.
        // Reconstruct cleanly from FFXIV's .scd files (matching in-game OST ratio in MatchInGame mode).
        var clipFromTicks = voice.StartTicks + (long)((from - voiceStartIdx) * (double)Stopwatch.Frequency / rate);
        var clipEndTicks = voice.StartTicks + (long)((finalEnd - voiceStartIdx) * (double)Stopwatch.Frequency / rate);
        if (PluginAudio.Overlaps(clipFromTicks, clipEndTicks))
        {
            var cleanScd = TryExtractScdFallbackForMode(voice, span, "Plugin pronunciation overlapped loopback");
            if (cleanScd is not null)
                return cleanScd;
            DiagnosticLog.Write("voice", $"Plugin pronunciation overlapped loopback for {voice.DisplayName}, and direct SCD decode was unavailable; using loopback clip.");
        }

        var clip = ring.Read(from, finalEnd);
        var peak = 0f;
        foreach (var s in clip)
            peak = Math.Max(peak, Math.Abs(s));
        if (peak <= 1e-4f)
        {
            DiagnosticLog.Write("voice", $"Loopback clip for {voice.DisplayName} was digital silence (game muted?); falling back to TTS.");
            return null;
        }

        DiagnosticLog.Write("voice", $"Recorded game voice {voice.DisplayName} ({clip.Length / (double)rate:0.0}s, scdDur={(voice.DurationSeconds is { } d ? $"{d:0.0}s" : "n/a")}).");
        return AudioClips.EncodeOpus(AudioClips.Normalize(clip), rate);
    }

    private byte[]? TryExtractScdFallbackForMode(VoicePlaybackEvent voice, LineSpan span, string reason)
    {
        if (config.VoiceBgmMixMode == VoiceBgmMixMode.VoiceOnly)
            return TryExtractCleanVoiceFromScd(voice, reason);

        var bgmSnapshot = span.Bgm ?? Bgm.CurrentAt(voice.StartTicks);
        if (config.VoiceBgmMixMode == VoiceBgmMixMode.CustomOstMix)
            return TryExtractVoiceFromScdWithOst(voice, bgmSnapshot, config.VoiceOstVolume, config.VoiceOstRespectMute, reason);

        var inGameOstLevel = bgmSnapshot is not null
            ? AudioClips.ComputeInGameOstLevel(bgmSnapshot.MusicVolume, bgmSnapshot.VoiceVolume, bgmSnapshot.Muted)
            : 0f;
        return TryExtractVoiceFromScdWithOst(voice, bgmSnapshot, inGameOstLevel, respectMute: true, reason);
    }

    private byte[]? TryExtractVoiceFromScdWithOst(
        VoicePlaybackEvent voice,
        BgmSnapshot? bgmSnapshot,
        float ostVolume,
        bool respectMute,
        string reason)
    {
        try
        {
            var scd = DalamudServices.DataManager?.GetFile<Lumina.Data.Files.ScdFile>(voice.FilePath);
            if (scd is null)
                return null;
            var decoded = ScdVoiceExtractor.TryDecode(scd);
            if (decoded is not { } audio || audio.Samples.Length == 0)
                return null;

            const int outputRate = 48000;
            var samples48k = AudioClips.Resample(audio.Samples, audio.SampleRate, outputRate);
            var peak = 0f;
            foreach (var s in samples48k)
                peak = Math.Max(peak, Math.Abs(s));
            if (peak <= 1e-4f)
                return null;

            if (ostVolume > 0.001f && bgmSnapshot is not null && !(respectMute && bgmSnapshot.Muted))
            {
                var prepared = AudioClips.PrepareVoiceForOst(audio.Samples, audio.SampleRate, outputRate);
                var delta = Math.Max(0.0, (voice.StartTicks - bgmSnapshot.CapturedAtTicks) / (double)Stopwatch.Frequency);
                var ostStartSeconds = Math.Max(0.0, bgmSnapshot.ElapsedSeconds + delta - AudioClips.OstPreRollSeconds);
                var ostSlice = Bgm.ExtractSlice(bgmSnapshot, ostStartSeconds, prepared.TotalSamples, outputRate);
                if (ostSlice is not null)
                {
                    var (mixed, mixedOst) = AudioClips.MixPreparedVoiceWithOst(audio.Samples, audio.SampleRate, prepared, ostSlice, ostVolume, outputRate);
                    if (mixedOst)
                    {
                        DiagnosticLog.Write("voice", $"{reason} for {voice.DisplayName}; mixed clean SCD voice + {bgmSnapshot.DisplayName} @ {ostStartSeconds:0.0}s (ostLevel={ostVolume:0.00}, {mixed.Length / (double)outputRate:0.0}s).");
                        return AudioClips.EncodeOpus(mixed, outputRate, bitrate: 64000);
                    }
                }
            }

            DiagnosticLog.Write("voice", $"{reason} for {voice.DisplayName}; extracted clean voice directly from SCD ({samples48k.Length / (double)outputRate:0.0}s).");
            return AudioClips.EncodeOpus(AudioClips.Normalize(samples48k), outputRate);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("voice", $"Clean SCD voice+OST extraction failed for {voice.DisplayName}: {ex.Message}");
            return null;
        }
    }

    private static byte[]? TryExtractCleanVoiceFromScd(VoicePlaybackEvent voice, string reason)
    {
        try
        {
            var scd = DalamudServices.DataManager?.GetFile<Lumina.Data.Files.ScdFile>(voice.FilePath);
            if (scd is null)
                return null;
            var decoded = ScdVoiceExtractor.TryDecode(scd);
            if (decoded is not { } audio || audio.Samples.Length == 0)
                return null;
            var samples48k = AudioClips.Resample(audio.Samples, audio.SampleRate, 48000);
            var peak = 0f;
            foreach (var s in samples48k)
                peak = Math.Max(peak, Math.Abs(s));
            if (peak <= 1e-4f)
                return null;
            DiagnosticLog.Write("voice", $"{reason} for {voice.DisplayName}; extracted clean voice directly from SCD ({samples48k.Length / 48000.0:0.0}s).");
            return AudioClips.EncodeOpus(AudioClips.Normalize(samples48k), 48000);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("voice", $"Clean SCD voice extraction failed for {voice.DisplayName}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The line with GSM-style dialogue context: up to N captured lines before and after it.</summary>
    private Task<string?> TranslateAsync(LineSpan? span, string sentence)
    {
        var history = capture.HistorySnapshot().Where(l => l.Source is LineSource.Talk or LineSource.BattleTalk).ToList();
        var index = span is null ? -1 : history.IndexOf(span.Line);
        var n = config.DialogueContextLength;
        List<string> context;
        if (n == 0 || history.Count == 0)
            context = [];
        else if (n < 0)
            context = history.Select(l => l.Text).ToList();
        else if (index < 0)
            context = history.Skip(Math.Max(0, history.Count - n)).Select(l => l.Text).ToList();
        else
            context = history.Skip(Math.Max(0, index - n)).Take(Math.Min(history.Count, index + 1 + n) - Math.Max(0, index - n)).Select(l => l.Text).ToList();
        var text = span?.Line.Text ?? sentence;
        return Translator.TranslateAsync(text, context, span?.Line.Speaker ?? string.Empty, "FINAL FANTASY XIV", lifetime.Token)!;
    }

    private sealed class CachedClipEntry
    {
        public required long Start { get; init; }
        public double CaptureFps { get; init; }
        public AnimationFormat EncodedFormat { get; set; }
        public bool IsEager { get; init; }
        public List<GifFrame>? RawFrames { get; set; }
        public Task<(byte[] Data, string Ext, string? Note)>? Encoded { get; set; }
        public CancellationTokenSource? Cancel { get; set; }

        public long ApproximateBytes()
        {
            if (Encoded is { IsCompletedSuccessfully: true })
                return Encoded.Result.Data.Length;
            if (RawFrames is { Count: > 0 } raw)
                return raw.Sum(f => (long)f.Rgba.Length);
            return 0;
        }
    }

    private readonly CancellationTokenSource lifetime = new();
    private readonly object ffmpegGate = new();
    private volatile bool recorderBufferDirty;
    private string? ffmpegPath;
    private string? ffmpegConfigured;
    private readonly LinkedList<CachedClipEntry> clips = new();

    // Bounded background encode pool; effective concurrency respects config.MaxConcurrentEncodes.
    private readonly object encodeGate = new();
    private readonly Queue<TaskCompletionSource> encodeWaiters = new();
    private int activeEncodes;

    public (int Clips, long ClipBytes) ClipCacheStats()
    {
        lock (clips)
        {
            long bytes = 0;
            foreach (var c in clips)
                bytes += c.ApproximateBytes();
            return (clips.Count, bytes);
        }
    }

    public (int Total, int Encoded, int Raw, int InFlight, long TotalBytes, long EncodedBytes, long RawBytes, int ActiveEncodes, int QueuedEncodes) ClipQueueStats()
    {
        int total, encoded = 0, raw = 0, inFlight = 0;
        long totalBytes = 0, encodedBytes = 0, rawBytes = 0;
        lock (clips)
        {
            total = clips.Count;
            foreach (var c in clips)
            {
                if (c.Encoded is { IsCompletedSuccessfully: true })
                {
                    encoded++;
                    var len = c.Encoded.Result.Data.Length;
                    encodedBytes += len;
                    totalBytes += len;
                }
                else
                {
                    if (c.Encoded is { IsCompleted: false }) inFlight++;
                    if (c.RawFrames is { Count: > 0 } rf)
                    {
                        raw++;
                        long len = 0;
                        foreach (var f in rf) len += f.Rgba.Length;
                        rawBytes += len;
                        totalBytes += len;
                    }
                }
            }
        }
        int active, queued;
        lock (encodeGate)
        {
            active = activeEncodes;
            queued = encodeWaiters.Count;
        }
        return (total, encoded, raw, inFlight, totalBytes, encodedBytes, rawBytes, active, queued);
    }

    /// <summary>Clears cached screenshots, replay audio, buffered frames, and clips immediately.</summary>
    public void ClearCaches()
    {
        Timeline.ClearMediaCaches();
        Frames.ClearBuffers();
        lock (clips)
        {
            foreach (var clip in clips)
                CancelClip(clip);
            clips.Clear();
        }
    }

    /// <summary>Enforces updated cache caps from <see cref="Configuration"/> immediately.</summary>
    public void ApplyPerformanceSettings()
    {
        recorderBufferDirty = true;
        capture.TrimHistory();
        Timeline.TrimMediaCaches();
        Frames.ApplyPerformanceSettings();
        var cap = config.CaptureGif ? Math.Clamp(config.MaxCachedClips, 0, 40) : 0;
        lock (clips)
        {
            if (!config.EagerEncodeClips)
            {
                // Cancel in-flight eager background encodes when switching to On-Demand mode.
                for (var node = clips.First; node is not null;)
                {
                    var next = node.Next;
                    if (node.Value.IsEager && node.Value.Encoded is { IsCompleted: false })
                    {
                        CancelClip(node.Value);
                        clips.Remove(node);
                    }
                    node = next;
                }
            }
            while (clips.Count > cap)
            {
                var evicted = clips.First!.Value;
                clips.RemoveFirst();
                CancelClip(evicted);
            }
            TrimRawClipsToBudgetLocked();
        }
        WakeEncodeWaiters();
    }

    /// <summary>
    /// Stores captured clip frames for a completed line. When <see cref="Configuration.EagerEncodeClips"/>
    /// is off (default), raw frames are kept cheaply and encoded on demand only when the user mines,
    /// avoiding continuous background FFmpeg CPU spikes during cutscenes.
    /// </summary>
    private void OnClip(CapturedClip clip)
    {
        var cap = Math.Clamp(config.MaxCachedClips, 0, 40);
        if (cap <= 0 || clip.Frames.Count < 2)
            return;

        var fps = double.IsFinite(clip.Fps) ? Math.Clamp(clip.Fps, 1.0, 30.0) : Math.Clamp(config.GifFps, 2, 24);
        CachedClipEntry entry;
        if (config.EagerEncodeClips)
        {
            PerfTelemetry.Increment("media.clips.queued_eager");
            var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            entry = new CachedClipEntry
            {
                Start = clip.StartTicks,
                CaptureFps = fps,
                EncodedFormat = config.AnimationFormat,
                IsEager = true,
                RawFrames = clip.Frames,
                Cancel = cts,
            };
            entry.Encoded = Task.Run(() => EncodeClipAsync(entry, clip.Frames, fps, cts.Token));
        }
        else
        {
            PerfTelemetry.Increment("media.clips.cached_raw");
            entry = new CachedClipEntry
            {
                Start = clip.StartTicks,
                CaptureFps = fps,
                RawFrames = clip.Frames,
            };
        }

        lock (clips)
        {
            // In eager mode (High preset), cap concurrent raw uncompressed clip frames waiting for FFmpeg
            // so rapid-fire cutscenes cannot snowball LOH memory while encodes are backlogged.
            if (config.EagerEncodeClips)
            {
                var maxQueuedRaw = Math.Max(3, Math.Clamp(config.MaxConcurrentEncodes, 1, 4) + 2);
                var queuedRaw = 0;
                for (var node = clips.Last; node is not null;)
                {
                    var prev = node.Previous;
                    if (node.Value.RawFrames is not null)
                    {
                        queuedRaw++;
                        if (queuedRaw >= maxQueuedRaw)
                        {
                            // Cancel the oldest still-unencoded eager clip so its raw frames free immediately.
                            PerfTelemetry.Increment("media.clips.evicted_raw");
                            CancelClip(node.Value);
                            clips.Remove(node);
                        }
                    }
                    node = prev;
                }
            }

            clips.AddLast(entry);
            while (clips.Count > cap)
            {
                var evicted = clips.First!.Value;
                clips.RemoveFirst();
                CancelClip(evicted);
            }
            TrimRawClipsToBudgetLocked();
        }
    }

    /// <summary>
    /// Enforces a total raw RGBA byte ceiling across unencoded cached clips in whole-line mode
    /// so long dialogue lines cannot balloon plugin memory, always preserving the newest clip.
    /// </summary>
    private void TrimRawClipsToBudgetLocked()
    {
        if (!config.GifWholeLine || clips.Count <= 1)
            return;

        long totalRawBytes = 0;
        foreach (var c in clips)
        {
            if (c.RawFrames is { Count: > 0 } rf)
            {
                foreach (var f in rf)
                    totalRawBytes += f.Rgba.Length;
            }
        }
        if (totalRawBytes <= ClipBudget.MaxCachedRawClipBytes)
            return;

        for (var node = clips.First; node is not null && node != clips.Last && totalRawBytes > ClipBudget.MaxCachedRawClipBytes;)
        {
            var next = node.Next;
            if (node.Value.RawFrames is { Count: > 0 } rf)
            {
                long bytes = 0;
                foreach (var f in rf)
                    bytes += f.Rgba.Length;
                PerfTelemetry.Increment("media.clips.evicted_raw");
                CancelClip(node.Value);
                clips.Remove(node);
                totalRawBytes -= bytes;
            }
            node = next;
        }
    }

    private static void CancelClip(CachedClipEntry entry)
    {
        entry.RawFrames = null;
        if (entry.Cancel is not { } cts)
            return;
        PerfTelemetry.Increment("media.clips.canceled");
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        if (entry.Encoded is { } encoded)
            _ = encoded.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        else
            cts.Dispose();
    }

    private void WakeEncodeWaiters()
    {
        var limit = Math.Clamp(config.MaxConcurrentEncodes, 1, 4);
        lock (encodeGate)
        {
            while (activeEncodes < limit && encodeWaiters.Count > 0)
            {
                var waiter = encodeWaiters.Dequeue();
                if (waiter.TrySetResult())
                    activeEncodes++;
            }
        }
    }

    private async Task<(byte[] Data, string Ext, string? Note)> EncodeClipAsync(CachedClipEntry entry, List<GifFrame> frames, double fps, CancellationToken ct)
    {
        try
        {
            return await EncodeGatedAsync(frames, fps, ct).ConfigureAwait(false);
        }
        finally
        {
            // Release raw uncompressed frames immediately once encoded, failed, or canceled.
            entry.RawFrames = null;
        }
    }

    private async Task<(byte[] Data, string Ext, string? Note)> EncodeGatedAsync(IReadOnlyList<GifFrame> frames, double fps, CancellationToken ct)
    {
        TaskCompletionSource? waiter = null;
        lock (encodeGate)
        {
            ct.ThrowIfCancellationRequested();
            var limit = Math.Clamp(config.MaxConcurrentEncodes, 1, 4);
            if (activeEncodes < limit)
            {
                activeEncodes++;
            }
            else
            {
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                encodeWaiters.Enqueue(waiter);
            }
        }

        if (waiter is not null)
        {
            using var reg = ct.Register(static s => ((TaskCompletionSource)s!).TrySetCanceled(), waiter);
            await waiter.Task.ConfigureAwait(false);
        }

        try
        {
            return await EncodeAsync(frames, fps, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (encodeGate)
            {
                activeEncodes = Math.Max(0, activeEncodes - 1);
                var limit = Math.Clamp(config.MaxConcurrentEncodes, 1, 4);
                while (activeEncodes < limit && encodeWaiters.Count > 0)
                {
                    var next = encodeWaiters.Dequeue();
                    if (next.TrySetResult())
                        activeEncodes++;
                }
            }
        }
    }

    private async Task<(byte[] Data, string Ext, string? Note)> EncodeAsync(IReadOnlyList<GifFrame> frames, double fps, CancellationToken ct = default)
    {
        var started = DiagnosticLog.Now();
        var ffmpeg = config.AnimationFormat != AnimationFormat.Gif ? FfmpegPath : null;
        var clampedFps = double.IsFinite(fps) ? Math.Clamp(fps, 1.0, 30.0) : Math.Clamp(config.GifFps, 2, 24);
        try
        {
            var result = await AnimationEncoder.EncodeAsync(frames, clampedFps, config.AnimationFormat, ffmpeg,
                Math.Clamp(config.AvifCrf, 10, 55), Math.Clamp(config.WebpQuality, 30, 100), ct).ConfigureAwait(false);
            var elapsed = PerfTelemetry.ElapsedMs(started);
            PerfTelemetry.RecordOp("media.clip_encode", elapsed, ok: true, bytes: result.Data.Length);
            PerfTelemetry.Increment("media.clips.encoded");
            DiagnosticLog.Write("media", $"Encoded {frames.Count} frames ({frames[0].Width}x{frames[0].Height} @ {clampedFps:0.#} fps) -> {result.Extension} ({result.Data.Length / 1024} KB){(result.Note is not null ? $"; note={result.Note}" : "")}",
                result.Note is not null ? DiagLevel.Warn : DiagLevel.Debug, ms: Math.Round(elapsed, 1));
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            PerfTelemetry.RecordOp("media.clip_encode", PerfTelemetry.ElapsedMs(started), ok: false);
            PerfTelemetry.Increment("media.clips.failed");
            throw;
        }
    }

    /// <summary>FFmpeg for AVIF, looked up once per configured path.</summary>
    public string? FfmpegPath
    {
        get
        {
            var configured = config.FfmpegPath;
            lock (ffmpegGate)
            {
                if (ffmpegConfigured != configured)
                {
                    var found = Ffmpeg.Find(configured);
                    ffmpegPath = found;
                    ffmpegConfigured = configured;
                }
                return ffmpegPath;
            }
        }
    }

    /// <summary>Forces FFmpeg path re-detection (e.g. after managed FFmpeg download).</summary>
    public void RefreshFfmpegPath()
    {
        Ffmpeg.ClearCache();
        lock (ffmpegGate)
        {
            ffmpegConfigured = null;
            ffmpegPath = null;
        }
    }

    private Task<(byte[] Data, string Ext, string? Note)>? TryGetCachedClipEncodeTask(LineSpan span)
    {
        lock (clips)
        {
            var entry = clips.FirstOrDefault(c => c.Start == span.Start);
            if (entry is null)
                return null;
            // Drop sticky failed/canceled encodes or format-mismatched eager clips if raw frames or live buffer can re-encode.
            if (entry.Encoded is { IsFaulted: true } or { IsCanceled: true }
                || (entry.Encoded is { IsCompletedSuccessfully: true } && entry.EncodedFormat != config.AnimationFormat))
            {
                entry.Encoded = null;
            }
            if (entry.Encoded is null && entry.RawFrames is { Count: >= 2 } raw)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                entry.Cancel = cts;
                entry.EncodedFormat = config.AnimationFormat;
                var fps = entry.CaptureFps > 0 ? entry.CaptureFps : Math.Clamp(config.GifFps, 2, 24);
                entry.Encoded = Task.Run(() => EncodeClipAsync(entry, raw, fps, cts.Token));
            }
            return entry.Encoded;
        }
    }

    private bool IsVoiceStillPlaying(LineSpan span)
    {
        var voice = Timeline.VoiceOf(span);
        if (voice is null)
            return false;
        var now = Stopwatch.GetTimestamp();
        var settleTicks = (long)Math.Round(ClipBudget.VoiceEndSettleSeconds * Stopwatch.Frequency);
        if (voice.EndTicks is { } endTicks)
            return now < endTicks + settleTicks;
        if (voice.DurationSeconds is { } dur && dur > 0)
            return now < voice.StartTicks + (long)Math.Round((dur + ClipBudget.VoiceEndSettleSeconds) * Stopwatch.Frequency);
        return now < voice.StartTicks + 2 * Stopwatch.Frequency;
    }

    private async Task<(byte[] Data, string Ext, string? Note)?> AnimationAsync(LineSpan? span)
    {
        if (span is not null)
        {
            if (TryGetCachedClipEncodeTask(span) is { } encoded)
            {
                try
                {
                    return await encoded.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    // Evicted while this mine was looking it up: fall through to live snapshot / rolling buffer.
                }
            }

            // In whole-line mode, if mined while the line is still open:
            // - Wait for a confirmed voice line to finish speaking (up to GifMaxSeconds or early line close).
            // - For unvoiced lines, wait at most ~1 s only if fewer than 2 frames have arrived yet, then snapshot immediately.
            if (config.GifWholeLine && Timeline.EndOf(span) is null)
            {
                var maxEnd = span.Start + Stopwatch.Frequency * ClipBudget.ClampMaxSeconds(config.GifMaxSeconds);
                while (!lifetime.IsCancellationRequested
                       && Timeline.EndOf(span) is null
                       && Stopwatch.GetTimestamp() < maxEnd)
                {
                    if (TryGetCachedClipEncodeTask(span) is not null)
                        break;
                    var waitForVoice = IsVoiceStillPlaying(span);
                    var needInitialFrames = !waitForVoice
                        && Frames.SnapshotActiveLine(span.Line.Id) is null
                        && Stopwatch.GetTimestamp() < span.Start + Stopwatch.Frequency;
                    if (!waitForVoice && !needInitialFrames)
                        break;
                    await Task.Delay(100, lifetime.Token).ConfigureAwait(false);
                }

                if (TryGetCachedClipEncodeTask(span) is { } completed)
                {
                    try
                    {
                        return await completed.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                    {
                        // Fall through to live snapshot / rolling buffer.
                    }
                }

                if (Frames.SnapshotActiveLine(span.Line.Id) is { Frames.Count: >= 2 } liveWholeLine)
                {
                    return await Task.Run(() => EncodeGatedAsync(liveWholeLine.Frames, liveWholeLine.Fps, lifetime.Token), lifetime.Token).ConfigureAwait(false);
                }
            }
        }

        // Mined within the line's first seconds (fixed mode) or fallback for Chat/Manual lines.
        // If a historical line already ended and its clip was evicted, skip animation so its
        // cached still screenshot is kept rather than attaching frames from the live scene.
        var historicalEnded = span is not null && Timeline.EndOf(span) is not null;
        var from = span?.Start ?? Stopwatch.GetTimestamp() - Stopwatch.Frequency * (long)Math.Clamp(config.GifSeconds, 1, 10);
        var fallback = Frames.FramesFromWithFps(from, allowLatestFallback: !historicalEnded);
        if (fallback is not { Frames.Count: >= 2 } clip)
        {
            if (historicalEnded)
                return null;
            throw new InvalidOperationException(Frames.Error ?? "no frames recorded yet");
        }
        return await Task.Run(() => EncodeGatedAsync(clip.Frames, clip.Fps, lifetime.Token), lifetime.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { lifetime.Cancel(); } catch { }
        capture.LineCaptured -= OnLine;
        Voices.VoicePlayed -= OnVoicePlayed;
        Frames.ClipReady -= OnClip;
        Frames.LineScreenshotReady -= OnLineScreenshot;
        lock (clips)
        {
            foreach (var clip in clips)
                CancelClip(clip);
            clips.Clear();
        }
        recorder?.Dispose();
        Voices.Dispose();
        Frames.Dispose();
        Tts.Dispose();
        Translator.Dispose();
        Anki.Dispose();
        lifetime.Dispose();
    }
}
