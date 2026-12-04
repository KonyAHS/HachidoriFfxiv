using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Sound;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Lumina.Data.Files;

namespace HachidoriFfxiv.Media;

/// <summary>Detects FFXIV voice-acted dialogue playback via LoadSoundFile/PlaySpecificSound hooks + SoundManager pool companion.</summary>
public sealed unsafe class VoiceLineTracker : IDisposable
{
    private const string LoadSoundFileSigPrimary = "E8 ?? ?? ?? ?? 48 85 C0 75 12 B0 F6", LoadSoundFileSigFallback = "E8 ?? ?? ?? ?? 48 85 C0 75 05 40 B7 F6";
    private const string PlaySpecificSoundSig = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 33 F6 8B DA 48 8B F9 0F BA E2 0F";
    private const long PollIntervalMs = 40;
    private const double DuplicateFireWindowSeconds = 0.12;

    private delegate nint LoadSoundFileDelegate(nint resourceHandlePtr, uint arg2);
    private delegate nint PlaySpecificSoundDelegate(nint soundPtr, int arg2);

    private static readonly int ResourceDataOffset = Marshal.SizeOf<ResourceHandle>(), SoundDataOffset = Marshal.SizeOf<nint>();

    private readonly Hook<LoadSoundFileDelegate>? loadSoundFileHook;
    private readonly Hook<PlaySpecificSoundDelegate>? playSpecificSoundHook;
    private readonly ConcurrentDictionary<nint, (string FilePath, VoiceLineKind Kind)> knownVoiceLines = new();
    private readonly ConcurrentDictionary<string, bool> languageIndependentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> languageCheckInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object fireGate = new();
    private readonly Dictionary<string, VoicePlaybackEvent> recentHookVoices = new(StringComparer.OrdinalIgnoreCase), poolTrackedVoices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float> poolPreloadedVoices = new(StringComparer.OrdinalIgnoreCase);

    private nint lastPlayedPtr;
    private long lastPlayedTicks, lastPollTicks;
    private volatile string? lastVoicePath;
    private volatile int lastVoiceLanguageIndependentState;
    private volatile bool poolAvailable, disposed;

    public VoiceLineTracker(string? loadSigOverride = null, string? playSigOverride = null)
    {
        try
        {
            if (DalamudServices.SigScanner is null || DalamudServices.GameInterop is null) return;
            var loadMatch = ScanFirst(out var loadPtr, ("override", loadSigOverride), ("primary", LoadSoundFileSigPrimary), ("fallback", LoadSoundFileSigFallback));
            if (loadMatch is not null) { loadSoundFileHook = DalamudServices.GameInterop.HookFromAddress<LoadSoundFileDelegate>(loadPtr, LoadSoundFileDetour); loadSoundFileHook.Enable(); }
            var playMatch = ScanFirst(out var playPtr, ("override", playSigOverride), ("primary", PlaySpecificSoundSig));
            if (playMatch is not null) { playSpecificSoundHook = DalamudServices.GameInterop.HookFromAddress<PlaySpecificSoundDelegate>(playPtr, PlaySpecificSoundDetour); playSpecificSoundHook.Enable(); }

            if (HooksActive) { DiagnosticLog.Milestone("voice", $"Hooked LoadSoundFile ({loadMatch} sig, +0x{LoadOffset(loadPtr):x}) and PlaySpecificSound ({playMatch} sig, +0x{LoadOffset(playPtr):x}) for native game voice detection."); SeedKnownVoicesFromPool(); }
            else DiagnosticLog.Milestone("voice", $"Native voice hooks partial/unavailable (load={loadMatch ?? "no match"}, play={playMatch ?? "no match"}); using SoundManager.SoundDataPool + loudness fallback.", DiagLevel.Warn);
        }
        catch (Exception ex) { DiagnosticLog.Fault("voice", ex, "Could not initialize native voice hooks"); loadSoundFileHook?.Dispose(); playSpecificSoundHook?.Dispose(); loadSoundFileHook = null; playSpecificSoundHook = null; }
    }

    private static string? ScanFirst(out nint address, params (string Name, string? Signature)[] signatures)
    {
        address = nint.Zero;
        foreach (var (name, raw) in signatures) if (raw?.Trim() is { Length: > 0 } sig && DalamudServices.SigScanner.TryScanText(sig, out address)) return name;
        return null;
    }

    private static long LoadOffset(nint address) => address == nint.Zero ? 0 : (long)address - (long)DalamudServices.SigScanner.Module.BaseAddress;

    public event Action<VoicePlaybackEvent>? VoicePlayed;
    public bool HooksActive => loadSoundFileHook is not null && playSpecificSoundHook is not null;
    public bool LoadHookActive => loadSoundFileHook is not null;
    public bool PlayHookActive => playSpecificSoundHook is not null;
    public bool PoolAvailable => poolAvailable;
    public int KnownVoiceCount => knownVoiceLines.Count;
    public string? LastVoicePath => lastVoicePath;
    public bool? LastVoiceLanguageIndependent => lastVoiceLanguageIndependentState switch { 1 => false, 2 => true, _ => null };
    public string DetectionModeSummary => HooksActive ? "Native hooks + SoundManager pool" : poolAvailable ? "SoundManager pool (native hooks unavailable)" : "Loudness fallback (native hooks & SoundManager pool unavailable)";

    internal static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0, end = span.Length;
        while (start < end && span[start] <= 0x20) start++;
        while (end > start && span[end - 1] <= 0x20) end--;
        return span[start..end];
    }

    internal static ReadOnlySpan<byte> ReadSoundPathUtf8(ref SoundData data)
    {
        var name = TrimAsciiWhitespace(data.GetFileName().AsSpan());
        if (!name.IsEmpty) return name;
        return data.SoundResourceHandle != null ? TrimAsciiWhitespace(data.SoundResourceHandle->FileName.AsSpan()) : ReadOnlySpan<byte>.Empty;
    }

    internal static bool StartsWithPathPrefixUtf8(ReadOnlySpan<byte> span, ReadOnlySpan<byte> lowerPrefix)
    {
        if (span.Length < lowerPrefix.Length) return false;
        for (var i = 0; i < lowerPrefix.Length; i++)
        {
            var b = span[i];
            if (b == (byte)'\\') b = (byte)'/';
            else if (b is >= (byte)'A' and <= (byte)'Z') b = (byte)(b + 32);
            if (b != lowerPrefix[i]) return false;
        }
        return true;
    }

    internal static bool EndsWithScdUtf8(ReadOnlySpan<byte> span)
    {
        if (span.Length < 4) return false;
        var s = span[^4..];
        return s[0] == (byte)'.'
            && (s[1] | 0x20) == (byte)'s'
            && (s[2] | 0x20) == (byte)'c'
            && (s[3] | 0x20) == (byte)'d';
    }

    internal static bool MatchesNormalizedPathUtf8(ReadOnlySpan<byte> raw, string? normalized)
    {
        if (string.IsNullOrEmpty(normalized) || raw.Length != normalized.Length) return false;
        for (var i = 0; i < raw.Length; i++)
        {
            var b = raw[i];
            if (b == (byte)'\\') b = (byte)'/';
            else if (b is >= (byte)'A' and <= (byte)'Z') b = (byte)(b + 32);
            var c = normalized[i];
            if (c is >= 'A' and <= 'Z') c = (char)(c + 32);
            if (b != c) return false;
        }
        return true;
    }

    internal static bool CouldBeVoiceLineUtf8(ReadOnlySpan<byte> raw)
    {
        var span = TrimAsciiWhitespace(raw);
        if (span.Length < 8 || !EndsWithScdUtf8(span)) return false;
        if (StartsWithPathPrefixUtf8(span, "cut/"u8)) return true;
        if (!StartsWithPathPrefixUtf8(span, "sound/"u8)) return false;
        var rest = span[6..];
        return !StartsWithPathPrefixUtf8(rest, "battle/"u8)
            && !StartsWithPathPrefixUtf8(rest, "foot/"u8)
            && !StartsWithPathPrefixUtf8(rest, "instruments/"u8)
            && !StartsWithPathPrefixUtf8(rest, "strm/"u8)
            && !StartsWithPathPrefixUtf8(rest, "vfx/"u8)
            && !StartsWithPathPrefixUtf8(rest, "zingle/"u8)
            && !StartsWithPathPrefixUtf8(rest, "voice/vo_emote/"u8);
    }

    internal static string? ReadSoundPath(ref SoundData data) =>
        data.GetFileName().ToString() is { Length: > 0 } name && !string.IsNullOrWhiteSpace(name) ? VoiceLinePath.Normalize(name)
        : data.SoundResourceHandle != null ? VoiceLinePath.Normalize(data.SoundResourceHandle->FileName.ToString()) : null;

    public void Update(long nowTicks)
    {
        if (disposed || nowTicks - lastPollTicks < Stopwatch.Frequency * PollIntervalMs / 1000) return;
        lastPollTicks = nowTicks;
        try
        {
            var sm = SoundManager.Instance();
            if (sm == null || sm->SoundDataPool == null) { poolAvailable = false; return; }
            poolAvailable = true;

            var entries = sm->SoundDataPool->Entries;
            HashSet<string>? activeNow = null;
            List<(string Path, VoiceLineKind Kind, float Elapsed, long StartTicks)>? newPoolCandidates = null;
            var hooksActive = HooksActive;

            for (var i = 0; i < entries.Length; i++)
            {
                ref var data = ref entries[i];
                if (!data.IsActive || data.IsLoadingSoundResource || data.SoundResourceHandle == null) continue;
                if (!CouldBeVoiceLineUtf8(ReadSoundPathUtf8(ref data)) || !VoiceLinePath.IsValidVoiceSize(data.SoundResourceHandle->FileSize)) continue;
                var normalized = ReadSoundPath(ref data);
                if (normalized is null || !VoiceLinePath.IsVoiceLine(normalized, out var kind)) continue;

                RegisterResourceHandle((nint)data.SoundResourceHandle, normalized, kind);
                if (!data.IsPlaying()) continue;
                (activeNow ??= new(StringComparer.OrdinalIgnoreCase)).Add(normalized);

                var elapsedRaw = data.GetElapsedTime();
                var elapsed = float.IsFinite(elapsedRaw) && elapsedRaw is >= 0f and < 60f ? elapsedRaw : 0f;
                if (hooksActive)
                {
                    VoicePlaybackEvent? hookEvent = null;
                    lock (fireGate) if (recentHookVoices.TryGetValue(normalized, out var c) && Math.Abs(nowTicks - c.StartTicks) < Stopwatch.Frequency * 30) hookEvent = c;
                    if (hookEvent is not null) poolTrackedVoices.TryAdd(normalized, hookEvent);
                    continue;
                }
                if (poolTrackedVoices.ContainsKey(normalized)) continue;
                if (poolPreloadedVoices.TryGetValue(normalized, out var preloadElapsed))
                {
                    if (elapsed > preloadElapsed + 0.01f) { poolPreloadedVoices.Remove(normalized); poolTrackedVoices[normalized] = EmitVoice(normalized, kind, nowTicks - (long)(elapsed * Stopwatch.Frequency), "pool"); }
                    continue;
                }
                (newPoolCandidates ??= []).Add((normalized, kind, elapsed, nowTicks - (long)(elapsed * Stopwatch.Frequency)));
            }

            if (newPoolCandidates is { Count: > 0 })
            {
                if (newPoolCandidates.Count >= 3 && newPoolCandidates.TrueForAll(static c => c.Kind == VoiceLineKind.Cutscene))
                    foreach (var c in newPoolCandidates) poolPreloadedVoices[c.Path] = c.Elapsed;
                else foreach (var c in newPoolCandidates) poolTrackedVoices[c.Path] = EmitVoice(c.Path, c.Kind, c.StartTicks, "pool");
            }
            PruneInactive(poolPreloadedVoices, activeNow);
            PruneInactive(poolTrackedVoices, activeNow, ev => ev.EndTicks = nowTicks);
        }
        catch { }
    }

    private static void PruneInactive<T>(Dictionary<string, T> map, HashSet<string>? activeNow, Action<T>? onRemove = null)
    {
        if (map.Count == 0) return;
        List<string>? dead = null;
        foreach (var kv in map) if (activeNow is null || !activeNow.Contains(kv.Key)) { onRemove?.Invoke(kv.Value); (dead ??= []).Add(kv.Key); }
        if (dead is not null) foreach (var k in dead) map.Remove(k);
    }

    private nint LoadSoundFileDetour(nint resourceHandlePtr, uint arg2)
    {
        var result = loadSoundFileHook!.Original(resourceHandlePtr, arg2);
        if (disposed || resourceHandlePtr == nint.Zero) return result;
        try
        {
            var handle = (ResourceHandle*)resourceHandlePtr;
            var fileSpan = TrimAsciiWhitespace(handle->FileName.AsSpan());
            if (EndsWithScdUtf8(fileSpan) && Marshal.ReadIntPtr(resourceHandlePtr + ResourceDataOffset) is var dataPtr && dataPtr != nint.Zero)
            {
                if (CouldBeVoiceLineUtf8(fileSpan) && VoiceLinePath.IsValidVoiceSize(handle->FileSize)
                    && VoiceLinePath.Normalize(handle->FileName.ToString()) is { } norm && VoiceLinePath.IsVoiceLine(norm, out var kind))
                {
                    knownVoiceLines[dataPtr] = (norm, kind);
                    PrewarmLanguageCheck(norm);
                }
                else if (!knownVoiceLines.IsEmpty) knownVoiceLines.TryRemove(dataPtr, out _);
            }
        }
        catch (Exception ex) { DiagnosticLog.Write("voice", $"LoadSoundFile detour error: {ex.Message}"); }
        return result;
    }

    private nint PlaySpecificSoundDetour(nint soundPtr, int arg2)
    {
        var result = playSpecificSoundHook!.Original(soundPtr, arg2);
        if (disposed || soundPtr == nint.Zero) return result;
        try
        {
            var dataPtr = Marshal.ReadIntPtr(soundPtr + SoundDataOffset);
            if (dataPtr != nint.Zero && knownVoiceLines.TryGetValue(dataPtr, out var info))
            {
                var (now, duplicate) = (Stopwatch.GetTimestamp(), false);
                lock (fireGate) { if (dataPtr == lastPlayedPtr && (now - lastPlayedTicks) < (long)(DuplicateFireWindowSeconds * Stopwatch.Frequency)) duplicate = true; else (lastPlayedPtr, lastPlayedTicks) = (dataPtr, now); }
                if (!duplicate) EmitVoice(info.FilePath, info.Kind, now, "hook");
            }
        }
        catch (Exception ex) { DiagnosticLog.Write("voice", $"PlaySpecificSound detour error: {ex.Message}"); }
        return result;
    }

    private VoicePlaybackEvent EmitVoice(string filePath, VoiceLineKind kind, long startTicks, string source)
    {
        lastVoicePath = filePath;
        var ev = new VoicePlaybackEvent(filePath, kind, startTicks);
        if (languageIndependentCache.TryGetValue(filePath, out var cachedLangIndep)) { ev.IsLanguageIndependent = cachedLangIndep; lastVoiceLanguageIndependentState = cachedLangIndep ? 2 : 1; }
        else lastVoiceLanguageIndependentState = 0;

        if (source == "hook")
            lock (fireGate)
            {
                recentHookVoices[filePath] = ev;
                if (recentHookVoices.Count > 32)
                {
                    var cutoff = startTicks - Stopwatch.Frequency * 60;
                    foreach (var k in recentHookVoices.Where(kv => kv.Value.StartTicks < cutoff).Select(kv => kv.Key).ToList()) recentHookVoices.Remove(k);
                }
            }

        DiagnosticLog.Write("voice", $"Detected voiced line ({source}, {kind}{(ev.IsLanguageIndependent == true ? ", non-language" : "")}): {filePath}");
        _ = Task.Run(() =>
        {
            try
            {
                if (ev.IsLanguageIndependent is null)
                {
                    var langIndep = ResolveLanguageIndependent(filePath);
                    ev.IsLanguageIndependent = langIndep;
                    if (string.Equals(lastVoicePath, filePath, StringComparison.OrdinalIgnoreCase)) lastVoiceLanguageIndependentState = langIndep ? 2 : 1;
                    if (langIndep) DiagnosticLog.Write("voice", $"Classified non-language voice (dragonspeak/creature): {filePath}");
                }
                if (DalamudServices.DataManager?.GetFile<ScdFile>(filePath) is { } scd) ev.DurationSeconds = VoiceLinePath.EstimateScdDurationSeconds(scd);
            }
            catch { }
        });
        try { VoicePlayed?.Invoke(ev); } catch (Exception ex) { DiagnosticLog.Write("voice", $"VoicePlayed handler error: {ex.Message}"); }
        return ev;
    }

    private void PrewarmLanguageCheck(string path)
    {
        if (disposed || languageIndependentCache.ContainsKey(path) || !languageCheckInFlight.TryAdd(path, 0)) return;
        _ = Task.Run(() => { try { if (!disposed) _ = ResolveLanguageIndependent(path); } catch { } finally { languageCheckInFlight.TryRemove(path, out _); } });
    }

    private bool ResolveLanguageIndependent(string path)
    {
        if (languageIndependentCache.TryGetValue(path, out var cached)) return cached;
        var result = VoiceLinePath.IsLanguageIndependentVoice(path, p => { try { return DalamudServices.DataManager?.GetFile(p)?.Data; } catch { return null; } });
        if (languageIndependentCache.Count > 2048) languageIndependentCache.Clear();
        return languageIndependentCache[path] = result;
    }

    private void SeedKnownVoicesFromPool()
    {
        try
        {
            var sm = SoundManager.Instance();
            if (sm == null || sm->SoundDataPool == null) return;
            var entries = sm->SoundDataPool->Entries;
            var seeded = 0;
            for (var i = 0; i < entries.Length; i++)
            {
                ref var data = ref entries[i];
                if (data.IsActive && !data.IsLoadingSoundResource && data.SoundResourceHandle != null
                    && ReadSoundPath(ref data) is { } path && VoiceLinePath.IsVoiceLine(path, out var kind) && VoiceLinePath.IsValidVoiceSize(data.SoundResourceHandle->FileSize)
                    && RegisterResourceHandle((nint)data.SoundResourceHandle, path, kind)) seeded++;
            }
            if (seeded > 0) DiagnosticLog.Write("voice", $"Seeded {seeded} already-loaded voice line(s) from SoundManager pool.");
        }
        catch { }
    }

    private bool RegisterResourceHandle(nint resourceHandlePtr, string normalizedPath, VoiceLineKind kind)
    {
        if (resourceHandlePtr == nint.Zero || Marshal.ReadIntPtr(resourceHandlePtr + ResourceDataOffset) is var dataPtr && dataPtr == nint.Zero) return false;
        var added = !knownVoiceLines.ContainsKey(dataPtr);
        knownVoiceLines[dataPtr] = (normalizedPath, kind);
        if (added) PrewarmLanguageCheck(normalizedPath);
        return added;
    }

    public void Dispose()
    {
        disposed = true;
        loadSoundFileHook?.Dispose(); playSpecificSoundHook?.Dispose();
        knownVoiceLines.Clear(); languageIndependentCache.Clear(); languageCheckInFlight.Clear();
        lock (fireGate) recentHookVoices.Clear();
        poolTrackedVoices.Clear(); poolPreloadedVoices.Clear();
    }
}
