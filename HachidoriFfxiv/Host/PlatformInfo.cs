using System;
using System.IO;
using System.Runtime.InteropServices;

namespace HachidoriFfxiv;

/// <summary>Underlying host operating system, including when running FFXIV/Dalamud through Wine or Proton.</summary>
public enum HostOsKind
{
    Windows,
    Linux,
    MacOs,
    Unknown,
}

/// <summary>
/// Detects whether FFXIV + Dalamud is running on native Windows, Linux (XIVLauncher.Core / Wine / Proton),
/// Steam Deck (SteamOS / Gamescope), or macOS (XIV on Mac / CrossOver), and exposes capability flags so
/// Windows-only features (WebView2 + DirectComposition, per-process WASAPI loopback) fall back cleanly.
/// </summary>
public sealed class PlatformInfo
{
    private static readonly Lazy<PlatformInfo> LazyCurrent = new(DetectLive);

    public static PlatformInfo Current => LazyCurrent.Value;

    public PlatformInfo(
        bool isWine,
        string? wineVersion,
        HostOsKind hostOs,
        bool isSteamDeck,
        bool isGamescope,
        bool isDirectCompositionAvailable,
        Version osVersion,
        string? hostHomePosix = null,
        string? hostConfigPosix = null)
    {
        IsWine = isWine;
        WineVersion = wineVersion;
        HostOs = hostOs;
        IsSteamDeck = isSteamDeck;
        IsGamescope = isGamescope;
        IsDirectCompositionAvailable = isDirectCompositionAvailable;
        OsVersion = osVersion;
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

    /// <summary>Underlying Unix host home directory (e.g. <c>/home/deck</c> or <c>/Users/alice</c>) when running under Wine/Proton.</summary>
    public string? HostHomePosix { get; }

    /// <summary>Underlying Unix host config root (e.g. <c>/home/deck/.config</c> or <c>/Users/alice/Library/Application Support</c>).</summary>
    public string? HostConfigPosix { get; }

    /// <summary>Wine <c>Z:\</c>-mapped path to <see cref="HostHomePosix"/>, or null on native Windows.</summary>
    public string? HostHomeWindows => PosixToWinePath(HostHomePosix);

    /// <summary>Wine <c>Z:\</c>-mapped path to <see cref="HostConfigPosix"/>, or null on native Windows.</summary>
    public string? HostConfigWindows => PosixToWinePath(HostConfigPosix);

    /// <summary>Wine <c>Z:\</c>-mapped path to the host's Downloads folder, or null on native Windows.</summary>
    public string? HostDownloadsWindows => HostHomeWindows is { } h ? Path.Combine(h, "Downloads") : null;

    public bool IsNativeWindows => !IsWine && HostOs == HostOsKind.Windows;

    /// <summary>
    /// True when the transparent, permanently click-through DirectComposition WebView2 overlay is supported.
    /// Wine/Proton/CrossOver and Gamescope do not implement DirectComposition windowless WebView2 overlays.
    /// </summary>
    public bool SupportsWebView2Overlay => IsNativeWindows && IsDirectCompositionAvailable;

    /// <summary>
    /// True when Windows 10 2004+ per-process WASAPI loopback (<c>VAD\Process_Loopback</c>) is expected to work.
    /// Other environments automatically prefer direct clean FFXIV .scd voice/OST extraction or system loopback fallback.
    /// </summary>
    public bool SupportsProcessAudioLoopback => IsNativeWindows && OsVersion >= new Version(10, 0, 19041);

    /// <summary>True when running under any non-standard or compatibility environment (Wine, Linux, Steam Deck, macOS, or Win10 &lt; 2004).</summary>
    public bool HasCompatibilityFallbacks => !SupportsWebView2Overlay || !SupportsProcessAudioLoopback;

    /// <summary>
    /// Translates a pasted POSIX path (e.g. <c>/home/deck/Downloads/dict.zip</c> or <c>~/Downloads/dict.zip</c>)
    /// into its Wine <c>Z:\</c> Windows path when running under Wine/Proton. Leaves native Windows paths untouched.
    /// </summary>
    public string NormalizeHostPath(string? rawPath) =>
        NormalizeHostPath(rawPath, IsWine, HostHomePosix);

    public static string NormalizeHostPath(string? rawPath, bool isWine, string? hostHomePosix = null)
    {
        var trimmed = (rawPath ?? string.Empty).Trim().Trim('"');
        if (!isWine || trimmed.Length == 0)
            return trimmed;

        if ((trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal)) && !string.IsNullOrWhiteSpace(hostHomePosix))
        {
            var rest = trimmed.Length > 1 ? trimmed[1..] : string.Empty;
            trimmed = hostHomePosix.TrimEnd('/') + rest;
        }

        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
            return PosixToWinePath(trimmed) ?? trimmed;

        return trimmed;
    }

    public static string? PosixToWinePath(string? posixPath)
    {
        if (string.IsNullOrWhiteSpace(posixPath))
            return null;
        var clean = posixPath.Trim();
        if (!clean.StartsWith('/'))
            return null;
        return @"Z:\" + clean.TrimStart('/').Replace('/', '\\');
    }

    /// <summary>Returns the first existing path for an external app config/database across Windows AppData and Wine Unix host config roots.</summary>
    public string? FindAppDataFile(params string[] relativeSegments)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var winPath = Path.Combine([appData, .. relativeSegments]);
            if (File.Exists(winPath))
                return winPath;
        }

        if (!IsWine)
            return null;

        if (HostConfigWindows is { } hostCfg)
        {
            var p = Path.Combine([hostCfg, .. relativeSegments]);
            if (File.Exists(p))
                return p;
        }
        if (HostHomeWindows is { } hostHome)
        {
            var linuxCfg = Path.Combine([hostHome, ".config", .. relativeSegments]);
            if (File.Exists(linuxCfg))
                return linuxCfg;
            var macCfg = Path.Combine([hostHome, "Library", "Application Support", .. relativeSegments]);
            if (File.Exists(macCfg))
                return macCfg;
        }
        return null;
    }

    public string DisplayName
    {
        get
        {
            if (IsSteamDeck)
                return IsGamescope ? "Steam Deck (SteamOS · Gaming Mode)" : "Steam Deck (SteamOS / Proton)";
            if (IsWine)
            {
                var ver = string.IsNullOrWhiteSpace(WineVersion) ? string.Empty : $" {WineVersion}";
                return HostOs switch
                {
                    HostOsKind.MacOs => $"macOS (XIV on Mac / Wine{ver})",
                    HostOsKind.Linux => $"Linux (Wine / Proton{ver})",
                    _ => $"Wine{ver}",
                };
            }

            if (OsVersion.Major >= 10 && OsVersion.Build >= 22000)
                return "Windows 11";
            if (OsVersion.Major >= 10)
                return OsVersion.Build >= 19041 ? "Windows 10" : $"Windows 10 (build {OsVersion.Build})";
            return $"Windows ({OsVersion.Major}.{OsVersion.Minor})";
        }
    }

    /// <summary>Pure classification helper used by <see cref="DetectLive"/> and unit tests.</summary>
    public static PlatformInfo Classify(
        string? wineVersion,
        string? wineHostSysname,
        Func<string, string?> getEnv,
        bool hasMacSystemPlist,
        string? linuxOsRelease,
        bool hasDirectComposition,
        Version osVersion)
    {
        var envWine = !string.IsNullOrWhiteSpace(getEnv("XL_WINEONLINUX"))
            || !string.IsNullOrWhiteSpace(getEnv("WINEPREFIX"))
            || !string.IsNullOrWhiteSpace(getEnv("PROTON_VERSION"))
            || !string.IsNullOrWhiteSpace(getEnv("STEAM_COMPAT_DATA_PATH"));
        var isWine = !string.IsNullOrWhiteSpace(wineVersion) || envWine;

        var hostOs = HostOsKind.Windows;
        if (isWine)
        {
            if (string.Equals(wineHostSysname, "Darwin", StringComparison.OrdinalIgnoreCase) || hasMacSystemPlist)
                hostOs = HostOsKind.MacOs;
            else if (string.Equals(wineHostSysname, "Linux", StringComparison.OrdinalIgnoreCase)
                     || !string.IsNullOrWhiteSpace(linuxOsRelease)
                     || !string.IsNullOrWhiteSpace(getEnv("XL_WINEONLINUX"))
                     || !string.IsNullOrWhiteSpace(getEnv("PROTON_VERSION"))
                     || !string.IsNullOrWhiteSpace(getEnv("STEAM_COMPAT_DATA_PATH")))
                hostOs = HostOsKind.Linux;
            else
                hostOs = HostOsKind.Unknown;
        }

        var isGamescope = !string.IsNullOrWhiteSpace(getEnv("GAMESCOPE_WAYLAND_DISPLAY"))
            || string.Equals(getEnv("STEAM_GAMEPADUI"), "1", StringComparison.Ordinal)
            || (getEnv("XDG_CURRENT_DESKTOP")?.Contains("gamescope", StringComparison.OrdinalIgnoreCase) == true);

        var osReleaseIsSteamDeck = !string.IsNullOrWhiteSpace(linuxOsRelease)
            && (linuxOsRelease.Contains("ID=steamos", StringComparison.OrdinalIgnoreCase)
                || linuxOsRelease.Contains("ID=\"steamos\"", StringComparison.OrdinalIgnoreCase)
                || linuxOsRelease.Contains("VARIANT_ID=steamdeck", StringComparison.OrdinalIgnoreCase)
                || linuxOsRelease.Contains("VARIANT_ID=\"steamdeck\"", StringComparison.OrdinalIgnoreCase));

        var isSteamDeck = isWine && hostOs != HostOsKind.MacOs && (
            string.Equals(getEnv("SteamDeck"), "1", StringComparison.Ordinal)
            || string.Equals(getEnv("STEAM_DECK"), "1", StringComparison.Ordinal)
            || string.Equals(getEnv("SteamOS"), "1", StringComparison.Ordinal)
            || osReleaseIsSteamDeck
            || isGamescope);

        if (isSteamDeck)
            hostOs = HostOsKind.Linux;

        string? hostHomePosix = null;
        string? hostConfigPosix = null;
        if (isWine)
            (hostHomePosix, hostConfigPosix) = ResolveHostHome(hostOs, getEnv);

        return new PlatformInfo(
            isWine: isWine,
            wineVersion: string.IsNullOrWhiteSpace(wineVersion) ? null : wineVersion.Trim(),
            hostOs: hostOs,
            isSteamDeck: isSteamDeck,
            isGamescope: isGamescope,
            isDirectCompositionAvailable: !isWine && hasDirectComposition,
            osVersion: osVersion,
            hostHomePosix: hostHomePosix,
            hostConfigPosix: hostConfigPosix);
    }

    internal static (string? HomePosix, string? ConfigPosix) ResolveHostHome(HostOsKind hostOs, Func<string, string?> getEnv)
    {
        string? home = null;
        var rawHome = getEnv("HOME")?.Trim();
        if (!string.IsNullOrWhiteSpace(rawHome) && rawHome.StartsWith('/'))
        {
            home = rawHome.TrimEnd('/');
        }
        else
        {
            var user = getEnv("USER")?.Trim();
            if (string.IsNullOrWhiteSpace(user))
                user = getEnv("LOGNAME")?.Trim();
            if (!string.IsNullOrWhiteSpace(user))
                home = hostOs == HostOsKind.MacOs ? $"/Users/{user}" : $"/home/{user}";
        }

        string? config = null;
        if (hostOs == HostOsKind.MacOs)
        {
            if (home is not null)
                config = $"{home}/Library/Application Support";
        }
        else
        {
            var xdg = getEnv("XDG_CONFIG_HOME")?.Trim();
            if (!string.IsNullOrWhiteSpace(xdg) && xdg.StartsWith('/'))
                config = xdg.TrimEnd('/');
            else if (home is not null)
                config = $"{home}/.config";
        }

        return (home, config);
    }

    private static PlatformInfo DetectLive()
    {
        var (wineVersion, wineHostSysname) = QueryWineFromNtdll();
        var maybeWine = !string.IsNullOrWhiteSpace(wineVersion)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XL_WINEONLINUX"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WINEPREFIX"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PROTON_VERSION"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STEAM_COMPAT_DATA_PATH"));

        var hasMacPlist = false;
        string? osRelease = null;
        if (maybeWine)
        {
            try { hasMacPlist = File.Exists(@"Z:\System\Library\CoreServices\SystemVersion.plist"); }
            catch { /* best effort */ }

            if (!hasMacPlist)
            {
                try
                {
                    if (File.Exists(@"Z:\etc\os-release"))
                    {
                        var text = File.ReadAllText(@"Z:\etc\os-release");
                        osRelease = text.Length > 4096 ? text[..4096] : text;
                    }
                }
                catch { /* best effort */ }
            }
        }

        var hasDcomp = !maybeWine && ProbeDirectComposition();
        return Classify(
            wineVersion,
            wineHostSysname,
            Environment.GetEnvironmentVariable,
            hasMacPlist,
            osRelease,
            hasDcomp,
            Environment.OSVersion.Version);
    }

    private static unsafe (string? Version, string? HostSysname) QueryWineFromNtdll()
    {
        try
        {
            if (!NativeLibrary.TryLoad("ntdll.dll", out var ntdll))
                return (null, null);

            string? version = null;
            string? sysname = null;
            if (NativeLibrary.TryGetExport(ntdll, "wine_get_version", out var getVerPtr))
            {
                var getVer = (delegate* unmanaged[Cdecl]<nint>)getVerPtr;
                var ptr = getVer();
                if (ptr != 0)
                    version = Marshal.PtrToStringAnsi(ptr);
            }

            if (version is not null && NativeLibrary.TryGetExport(ntdll, "wine_get_host_version", out var getHostPtr))
            {
                var getHost = (delegate* unmanaged[Cdecl]<nint*, nint*, void>)getHostPtr;
                nint sysPtr = 0, relPtr = 0;
                getHost(&sysPtr, &relPtr);
                if (sysPtr != 0)
                    sysname = Marshal.PtrToStringAnsi(sysPtr);
            }

            return (version, sysname);
        }
        catch
        {
            return (null, null);
        }
    }

    private static bool ProbeDirectComposition()
    {
        try
        {
            if (!NativeLibrary.TryLoad("dcomp.dll", out var dcomp))
                return false;
            try
            {
                return NativeLibrary.TryGetExport(dcomp, "DCompositionCreateDevice", out _);
            }
            finally
            {
                NativeLibrary.Free(dcomp);
            }
        }
        catch
        {
            return false;
        }
    }
}
