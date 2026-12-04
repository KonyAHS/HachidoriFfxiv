using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Sound;
using Lumina.Data.Files;
using Lumina.Excel.Sheets;

namespace HachidoriFfxiv.Media;

/// <summary>Tracks FFXIV's active BGM track and timing on the main thread and extracts clean OST slices via Lumina.</summary>
public sealed unsafe class BgmTracker
{
    private const long PollIntervalMs = 200;
    private const double ResumeRememberSeconds = 600.0;

    private readonly object gate = new();
    private readonly OstTrackCache cache = new(maxEntries: 3);
    private readonly Dictionary<ushort, string?> bgmPaths = new();
    private readonly Dictionary<string, (double ElapsedSeconds, long SavedAtTicks)> pausedPositions = new(StringComparer.OrdinalIgnoreCase);

    private long lastPollTicks, trackStartedAtTicks;
    private string? activePath;
    private double lastElapsedSeconds;
    private BgmSnapshot? lastSnapshot;
    private bool bgmMutedInGame;
    private float musicVolumeInGame = 1f, voiceVolumeInGame = 1f;

    public BgmSnapshot? LastSnapshot { get { lock (gate) return lastSnapshot; } }
    public bool BgmMutedInGame { get { lock (gate) return bgmMutedInGame; } }
    public (float MusicVolume, float VoiceVolume, bool BgmMuted) InGameMixLevels { get { lock (gate) return (musicVolumeInGame, voiceVolumeInGame, bgmMutedInGame); } }

    public BgmSnapshot? CurrentAt(long nowTicks)
    {
        lock (gate)
        {
            if (lastSnapshot is null) return null;
            var delta = Math.Max(0.0, (nowTicks - lastSnapshot.CapturedAtTicks) / (double)Stopwatch.Frequency);
            return lastSnapshot with { ElapsedSeconds = lastSnapshot.ElapsedSeconds + delta, CapturedAtTicks = nowTicks };
        }
    }

    public void Update(long nowTicks)
    {
        if (nowTicks - lastPollTicks >= Stopwatch.Frequency * PollIntervalMs / 1000) CaptureNow(nowTicks);
    }

    public BgmSnapshot? CaptureNow(long nowTicks)
    {
        lastPollTicks = nowTicks;
        var (filePath, soundNumber, engineElapsed, trackVolume, muted, musicVolume, voiceVolume) = ReadLiveBgm();
        lock (gate)
        {
            (bgmMutedInGame, musicVolumeInGame, voiceVolumeInGame) = (muted, musicVolume, voiceVolume);
            if (string.IsNullOrEmpty(filePath))
            {
                RememberActiveTrackLocked(nowTicks);
                (activePath, lastSnapshot) = (null, null);
                return null;
            }

            var hasClock = engineElapsed is { } e && double.IsFinite(e) && e is > 0.001 and < 86400.0;
            double elapsed;
            if (!string.Equals(activePath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                RememberActiveTrackLocked(nowTicks);
                activePath = filePath;
                elapsed = hasClock ? engineElapsed!.Value
                    : pausedPositions.TryGetValue(filePath, out var saved) && (nowTicks - saved.SavedAtTicks) / (double)Stopwatch.Frequency <= ResumeRememberSeconds ? saved.ElapsedSeconds
                    : 0.0;
                trackStartedAtTicks = nowTicks - (long)(elapsed * Stopwatch.Frequency);
                DiagnosticLog.Write("ost", $"BGM switched to {filePath} (sound={soundNumber}, elapsed={elapsed:0.0}s, engineClock={hasClock}, vol={trackVolume:0.00}, muted={muted}, busBgm={musicVolume:0.00}, busVoice={voiceVolume:0.00}).");
            }
            else if (hasClock)
            {
                elapsed = engineElapsed!.Value;
                trackStartedAtTicks = nowTicks - (long)(elapsed * Stopwatch.Frequency);
            }
            else elapsed = Math.Max(0.0, (nowTicks - trackStartedAtTicks) / (double)Stopwatch.Frequency);

            lastElapsedSeconds = elapsed;
            return lastSnapshot = new BgmSnapshot(filePath, soundNumber, elapsed, nowTicks, hasClock, muted, musicVolume, voiceVolume);
        }
    }

    public float[]? ExtractSlice(BgmSnapshot snapshot, double startSeconds, int outputSamples, int outputRate = 48000)
    {
        if (string.IsNullOrWhiteSpace(snapshot.FilePath) || outputSamples <= 0) return null;
        try
        {
            var track = cache.GetOrAdd(snapshot.FilePath, snapshot.SoundNumber, () =>
            {
                var scd = DalamudServices.DataManager.GetFile<ScdFile>(snapshot.FilePath);
                if (scd is null) { DiagnosticLog.Write("ost", $"Could not load SCD file: {snapshot.FilePath}"); return null; }
                var loaded = ScdOstExtractor.LoadFromScd(scd, snapshot.FilePath, snapshot.SoundNumber);
                if (loaded is null) DiagnosticLog.Write("ost", $"Unsupported or non-OggVorbis SCD file: {snapshot.FilePath}");
                return loaded;
            });
            return track is null ? null : ScdOstExtractor.ExtractSlice(track, startSeconds, outputSamples, outputRate);
        }
        catch (Exception ex) { DiagnosticLog.Write("ost", $"Failed to extract OST slice for {snapshot.FilePath}: {ex.Message}"); return null; }
    }

    private void RememberActiveTrackLocked(long nowTicks)
    {
        if (string.IsNullOrEmpty(activePath)) return;
        pausedPositions[activePath] = (lastElapsedSeconds, nowTicks);
        if (pausedPositions.Count <= 16) return;
        string? oldest = null;
        var oldestTicks = long.MaxValue;
        foreach (var kv in pausedPositions) if (kv.Value.SavedAtTicks < oldestTicks) { oldestTicks = kv.Value.SavedAtTicks; oldest = kv.Key; }
        if (oldest is not null) pausedPositions.Remove(oldest);
    }

    private (string? FilePath, uint SoundNumber, double? EngineElapsed, float TrackVolume, bool Muted, float MusicVolume, float VoiceVolume) ReadLiveBgm()
    {
        try
        {
            var sm = SoundManager.Instance();
            var muted = false;
            float musicVol = 1f, voiceVol = 1f;
            if (sm != null)
            {
                var masterOff = sm->Disabled || sm->MasterVolume <= 0.001f;
                float rawMusic = ClampUnit(sm->Volume[(int)SoundBus.Music]), csMusic = ClampUnit(sm->CutsceneVolume[(int)SoundBus.Music], 1f);
                float rawVoice = ClampUnit(sm->Volume[(int)SoundBus.Voice]), csVoice = ClampUnit(sm->CutsceneVolume[(int)SoundBus.Voice], 1f);
                musicVol = masterOff || sm->BusMuted[(int)SoundBus.Music] || rawMusic <= 0.001f ? 0f : rawMusic * csMusic;
                muted = musicVol <= 0.001f;
                voiceVol = masterOff || sm->BusMuted[(int)SoundBus.Voice] ? 0f : rawVoice * (csVoice > 0.001f ? csVoice : 1f);
            }

            string? bgmSystemPath = null;
            var explicitSilence = false;
            HashSet<string>? overriddenPaths = null;
            var bgmSystem = BGMSystem.Instance();
            if (bgmSystem != null && bgmSystem->Scenes.Count > 0)
            {
                var count = (int)Math.Min(bgmSystem->Scenes.Count, 32);
                Span<BgmSceneEntry> scenes = stackalloc BgmSceneEntry[count];
                for (var i = 0; i < count; i++) { var s = bgmSystem->Scenes[i]; scenes[i] = new BgmSceneEntry(s.BgmId, s.PlayingBgmId); }
                (bgmSystemPath, explicitSilence, overriddenPaths) = BgmSceneSelector.Select(scenes, ResolveBgmPath);
            }

            if (sm != null && sm->SoundDataPool != null)
            {
                var entries = sm->SoundDataPool->Entries;
                var orchPath = VoiceLinePath.Normalize(sm->OrchestrionPathString);
                (uint Sound, double? Elapsed, float Vol) matched = (0, null, -1f), orch = (0, null, -1f);
                (string? Path, uint Sound, double? Elapsed, float Vol) fallback = (null, 0, null, 0f);

                for (var i = 0; i < entries.Length; i++)
                {
                    ref var data = ref entries[i];
                    if (!data.IsActive || data.IsLoadingSoundResource || data.SoundResourceHandle == null || !data.IsPlaying() || data.GetIsFadingOut()) continue;
                    var rawPath = VoiceLineTracker.ReadSoundPathUtf8(ref data);
                    if (rawPath.IsEmpty) continue;
                    var isOrch = VoiceLineTracker.MatchesNormalizedPathUtf8(rawPath, orchPath);
                    var isBgmSystem = VoiceLineTracker.MatchesNormalizedPathUtf8(rawPath, bgmSystemPath);
                    var isMusic = VoiceLineTracker.StartsWithPathPrefixUtf8(rawPath, "music/"u8);
                    if (!isOrch && !isBgmSystem && !isMusic) continue;

                    var path = isOrch ? orchPath! : isBgmSystem ? bgmSystemPath! : VoiceLineTracker.ReadSoundPath(ref data);
                    if (string.IsNullOrEmpty(path) || BgmSceneSelector.IsNullBgm(path)) continue;

                    var vol = data.GetVolume();
                    var elRaw = data.GetElapsedTime();
                    double? el = float.IsFinite(elRaw) && elRaw is >= 0f and < 86400f ? elRaw : null;

                    if (isOrch && vol > 0.01f && vol > orch.Vol) orch = (data.GetSoundNumber(), el, vol);
                    if (isBgmSystem && vol > matched.Vol) matched = (data.GetSoundNumber(), el, vol);
                    if (isMusic && vol > 0.01f
                        && (overriddenPaths is null || !overriddenPaths.Contains(path) || isOrch)
                        && (!explicitSilence || isOrch || vol >= 0.05f)
                        && vol > fallback.Vol)
                        fallback = (path, data.GetSoundNumber(), el, vol);
                }

                if (orchPath is not null && orch.Vol > 0.01f) return (orchPath, orch.Sound, orch.Elapsed, orch.Vol, muted, musicVol, voiceVol);
                if (bgmSystemPath is not null)
                    return matched.Vol > 0.005f ? (bgmSystemPath, matched.Sound, matched.Elapsed, matched.Vol, muted, musicVol, voiceVol) : (bgmSystemPath, 0, null, 1f, muted, musicVol, voiceVol);
                if (fallback.Path is not null) return (fallback.Path, fallback.Sound, fallback.Elapsed, fallback.Vol, muted, musicVol, voiceVol);
            }
            return (bgmSystemPath, 0, null, bgmSystemPath is not null ? 1f : 0f, muted, musicVol, voiceVol);
        }
        catch (Exception ex) { DiagnosticLog.Write("ost", $"Error reading live BGM state: {ex.Message}"); return (null, 0, null, 0f, false, 1f, 1f); }
    }

    private static float ClampUnit(float value, float fallback = 0f) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : fallback;

    private string? ResolveBgmPath(ushort bgmId)
    {
        if (bgmId == 0) return null;
        if (bgmPaths.TryGetValue(bgmId, out var cached)) return cached;
        string? resolved = null;
        try { if (DalamudServices.DataManager.GetExcelSheet<BGM>() is { } sheet && sheet.TryGetRow(bgmId, out var row)) resolved = VoiceLinePath.Normalize(row.File.ExtractText()); }
        catch { }
        return bgmPaths[bgmId] = resolved;
    }
}
