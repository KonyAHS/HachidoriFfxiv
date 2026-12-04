namespace HachidoriFfxiv;

public enum HostOsKind { Windows, Linux, MacOs, Unknown }

/// <summary>Detects native Windows vs Wine/Proton/Steam Deck/macOS and exposes compatibility capability flags.</summary>
public sealed class PlatformInfo
{
    private static readonly Lazy<PlatformInfo> LazyCurrent = new(DetectLive);
    private static readonly string[] WineHostBinDirs = [@"Z:\run\host\usr\bin", @"Z:\usr\bin", @"Z:\usr\local\bin", @"Z:\opt\homebrew\bin", @"Z:\opt\local\bin", @"Z:\app\bin", @"Z:\nix\var\nix\profiles\default\bin"];

    public static PlatformInfo Current => LazyCurrent.Value;

    public PlatformInfo(bool isWine, string? wineVersion, HostOsKind hostOs, bool isSteamDeck, bool isGamescope, bool isDirectCompositionAvailable, Version osVersion, string? hostHomePosix = null, string? hostConfigPosix = null)
    {
        (IsWine, WineVersion, HostOs, IsSteamDeck, IsGamescope, IsDirectCompositionAvailable, OsVersion) = (isWine, wineVersion, hostOs, isSteamDeck, isGamescope, isDirectCompositionAvailable, osVersion);
        HostHomePosix = string.IsNullOrWhiteSpace(hostHomePosix) ? null : hostHomePosix.TrimEnd('/');
        HostConfigPosix = string.IsNullOrWhiteSpace(hostConfigPosix) ? null : hostConfigPosix.TrimEnd('/');
    }

    public bool IsWine { get; }
    public string? WineVersion { get; }
    public HostOsKind HostOs { get; }
    public bool IsSteamDeck { get; }
    public bool IsGamescope { get; }
    public bool IsDirectCompositionAvailable { get; }
    public Version OsVersion { get; }
    public string? HostHomePosix { get; }
    public string? HostConfigPosix { get; }
    public string? HostHomeWindows => PosixToWinePath(HostHomePosix);
    public string? HostConfigWindows => PosixToWinePath(HostConfigPosix);
    public string? HostDownloadsWindows => HostHomeWindows is { } h ? Path.Combine(h, "Downloads") : null;
    public bool IsNativeWindows => !IsWine && HostOs == HostOsKind.Windows;
    public bool SupportsWebView2Overlay => IsNativeWindows && IsDirectCompositionAvailable;
    public bool SupportsProcessAudioLoopback => IsNativeWindows && OsVersion >= new Version(10, 0, 19041);
    public bool HasCompatibilityFallbacks => !SupportsWebView2Overlay || !SupportsProcessAudioLoopback;

    public string NormalizeHostPath(string? rawPath) => NormalizeHostPath(rawPath, IsWine, HostHomePosix);

    public static string NormalizeHostPath(string? rawPath, bool isWine, string? hostHomePosix = null)
    {
        var trimmed = (rawPath ?? string.Empty).Trim().Trim('"');
        if (!isWine || trimmed.Length == 0) return trimmed;
        if ((trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal)) && !string.IsNullOrWhiteSpace(hostHomePosix))
            trimmed = hostHomePosix.TrimEnd('/') + (trimmed.Length > 1 ? trimmed[1..] : string.Empty);
        return trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal) ? PosixToWinePath(trimmed) ?? trimmed : trimmed;
    }

    public static string? PosixToWinePath(string? posixPath) =>
        posixPath?.Trim() is { Length: > 0 } clean && clean.StartsWith('/') ? @"Z:\" + clean.TrimStart('/').Replace('/', '\\') : null;

    public string? FindAppDataFile(params string[] relativeSegments)
    {
        var roots = new List<string>(4);
        if (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is { Length: > 0 } appData) roots.Add(appData);
        if (IsWine)
        {
            if (HostConfigWindows is { } hostCfg) roots.Add(hostCfg);
            if (HostHomeWindows is { } hostHome) { roots.Add(Path.Combine(hostHome, ".config")); roots.Add(Path.Combine(hostHome, "Library", "Application Support")); }
        }
        return roots.Select(r => Path.Combine([r, .. relativeSegments])).FirstOrDefault(File.Exists);
    }

    internal IEnumerable<string> EnumerateExecutableCandidates(string baseName, string? configured = null, IEnumerable<string>? extraPaths = null, bool includeCmdAndBat = false, bool preferExtrasBeforePath = false)
    {
        var norm = NormalizeHostPath(configured);
        if (norm.Length > 0) { yield return norm; yield break; }
        if (preferExtrasBeforePath && extraPaths is not null) foreach (var p in extraPaths) if (!string.IsNullOrWhiteSpace(p)) yield return p;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = dir.Trim('"');
            if (clean.Length == 0) continue;
            yield return Path.Combine(clean, baseName + ".exe");
            if (includeCmdAndBat) { yield return Path.Combine(clean, baseName + ".cmd"); yield return Path.Combine(clean, baseName + ".bat"); }
            if (IsWine) yield return Path.Combine(clean, baseName);
        }

        if (!preferExtrasBeforePath && extraPaths is not null) foreach (var p in extraPaths) if (!string.IsNullOrWhiteSpace(p)) yield return p;
        if (IsWine)
        {
            if (HostHomeWindows is { } hostHome) yield return Path.Combine(hostHome, ".local", "bin", baseName);
            foreach (var dir in WineHostBinDirs) yield return Path.Combine(dir, baseName);
        }
    }

    public string DisplayName => IsSteamDeck ? (IsGamescope ? "Steam Deck (SteamOS · Gaming Mode)" : "Steam Deck (SteamOS / Proton)")
        : IsWine ? (string.IsNullOrWhiteSpace(WineVersion) ? "" : $" {WineVersion}") is var v ? HostOs switch { HostOsKind.MacOs => $"macOS (XIV on Mac / Wine{v})", HostOsKind.Linux => $"Linux (Wine / Proton{v})", _ => $"Wine{v}" } : ""
        : OsVersion.Major >= 10 && OsVersion.Build >= 22000 ? "Windows 11"
        : OsVersion.Major >= 10 ? (OsVersion.Build >= 19041 ? "Windows 10" : $"Windows 10 (build {OsVersion.Build})")
        : $"Windows ({OsVersion.Major}.{OsVersion.Minor})";

    public static PlatformInfo Classify(string? wineVersion, string? wineHostSysname, Func<string, string?> getEnv, bool hasMacSystemPlist, string? linuxOsRelease, bool hasDirectComposition, Version osVersion)
    {
        static bool AnyEnv(Func<string, string?> g, params string[] names) => names.Any(n => !string.IsNullOrWhiteSpace(g(n)));
        var isWine = !string.IsNullOrWhiteSpace(wineVersion) || AnyEnv(getEnv, "XL_WINEONLINUX", "WINEPREFIX", "PROTON_VERSION", "STEAM_COMPAT_DATA_PATH");
        var hostOs = !isWine ? HostOsKind.Windows
            : string.Equals(wineHostSysname, "Darwin", StringComparison.OrdinalIgnoreCase) || hasMacSystemPlist ? HostOsKind.MacOs
            : string.Equals(wineHostSysname, "Linux", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(linuxOsRelease) || AnyEnv(getEnv, "XL_WINEONLINUX", "PROTON_VERSION", "STEAM_COMPAT_DATA_PATH") ? HostOsKind.Linux
            : HostOsKind.Unknown;

        var isGamescope = !string.IsNullOrWhiteSpace(getEnv("GAMESCOPE_WAYLAND_DISPLAY")) || string.Equals(getEnv("STEAM_GAMEPADUI"), "1", StringComparison.Ordinal) || (getEnv("XDG_CURRENT_DESKTOP")?.Contains("gamescope", StringComparison.OrdinalIgnoreCase) == true);
        var osReleaseIsSteamDeck = !string.IsNullOrWhiteSpace(linuxOsRelease) && (linuxOsRelease.Contains("ID=steamos", StringComparison.OrdinalIgnoreCase) || linuxOsRelease.Contains("ID=\"steamos\"", StringComparison.OrdinalIgnoreCase) || linuxOsRelease.Contains("VARIANT_ID=steamdeck", StringComparison.OrdinalIgnoreCase) || linuxOsRelease.Contains("VARIANT_ID=\"steamdeck\"", StringComparison.OrdinalIgnoreCase));
        var isSteamDeck = isWine && hostOs != HostOsKind.MacOs && (string.Equals(getEnv("SteamDeck"), "1", StringComparison.Ordinal) || string.Equals(getEnv("STEAM_DECK"), "1", StringComparison.Ordinal) || string.Equals(getEnv("SteamOS"), "1", StringComparison.Ordinal) || osReleaseIsSteamDeck || isGamescope);
        if (isSteamDeck) hostOs = HostOsKind.Linux;

        var (hostHomePosix, hostConfigPosix) = isWine ? ResolveHostHome(hostOs, getEnv) : (null, null);
        return new PlatformInfo(isWine, string.IsNullOrWhiteSpace(wineVersion) ? null : wineVersion.Trim(), hostOs, isSteamDeck, isGamescope, !isWine && hasDirectComposition, osVersion, hostHomePosix, hostConfigPosix);
    }

    internal static (string? HomePosix, string? ConfigPosix) ResolveHostHome(HostOsKind hostOs, Func<string, string?> getEnv)
    {
        var rawHome = getEnv("HOME")?.Trim();
        var home = !string.IsNullOrWhiteSpace(rawHome) && rawHome.StartsWith('/') ? rawHome.TrimEnd('/')
            : (getEnv("USER")?.Trim() is { Length: > 0 } u ? u : getEnv("LOGNAME")?.Trim()) is { Length: > 0 } user ? (hostOs == HostOsKind.MacOs ? $"/Users/{user}" : $"/home/{user}") : null;
        var xdg = hostOs == HostOsKind.MacOs ? null : getEnv("XDG_CONFIG_HOME")?.Trim();
        var config = hostOs == HostOsKind.MacOs ? (home is not null ? $"{home}/Library/Application Support" : null)
            : (!string.IsNullOrWhiteSpace(xdg) && xdg.StartsWith('/') ? xdg.TrimEnd('/') : home is not null ? $"{home}/.config" : null);
        return (home, config);
    }

    private static PlatformInfo DetectLive()
    {
        var (wineVersion, wineHostSysname) = QueryWineFromNtdll();
        var maybeWine = !string.IsNullOrWhiteSpace(wineVersion) || new[] { "XL_WINEONLINUX", "WINEPREFIX", "PROTON_VERSION", "STEAM_COMPAT_DATA_PATH" }.Any(k => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k)));
        bool hasMacPlist = false; string? osRelease = null;
        if (maybeWine)
        {
            try { hasMacPlist = File.Exists(@"Z:\System\Library\CoreServices\SystemVersion.plist"); } catch { }
            if (!hasMacPlist) try { if (File.Exists(@"Z:\etc\os-release")) { var t = File.ReadAllText(@"Z:\etc\os-release"); osRelease = t.Length > 4096 ? t[..4096] : t; } } catch { }
        }
        return Classify(wineVersion, wineHostSysname, Environment.GetEnvironmentVariable, hasMacPlist, osRelease, !maybeWine && ProbeDirectComposition(), Environment.OSVersion.Version);
    }

    private static unsafe (string? Version, string? HostSysname) QueryWineFromNtdll()
    {
        try
        {
            if (!NativeLibrary.TryLoad("ntdll.dll", out var ntdll)) return (null, null);
            string? version = null, sysname = null;
            if (NativeLibrary.TryGetExport(ntdll, "wine_get_version", out var getVer) && ((delegate* unmanaged[Cdecl]<nint>)getVer)() is var ptr && ptr != 0) version = Marshal.PtrToStringAnsi(ptr);
            if (version is not null && NativeLibrary.TryGetExport(ntdll, "wine_get_host_version", out var getHost)) { nint sysPtr = 0, relPtr = 0; ((delegate* unmanaged[Cdecl]<nint*, nint*, void>)getHost)(&sysPtr, &relPtr); if (sysPtr != 0) sysname = Marshal.PtrToStringAnsi(sysPtr); }
            return (version, sysname);
        }
        catch { return (null, null); }
    }

    private static bool ProbeDirectComposition()
    {
        try { if (!NativeLibrary.TryLoad("dcomp.dll", out var dcomp)) return false; try { return NativeLibrary.TryGetExport(dcomp, "DCompositionCreateDevice", out _); } finally { NativeLibrary.Free(dcomp); } }
        catch { return false; }
    }
}
