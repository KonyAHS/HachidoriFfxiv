using Dalamud.Game.ClientState.Keys;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace HachidoriFfxiv.Ui;

/// <summary>Shared Win32 / Wine physical key polling, foreground detection, and FFXIV key suppression.</summary>
internal static class NativeInput
{
    public const int VkMButton = 0x04;
    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12;
    public const int VkPause = 0x13;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkF = 0x46;
    public const int VkF9 = 0x78;

    private static readonly long ForegroundCacheTtlTicks = Stopwatch.Frequency / 125;
    private static long lastForegroundCheckTicks;
    private static bool lastForegroundResult;

    public static bool IsGameForeground()
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Volatile.Read(ref lastForegroundCheckTicks);
        if (prev != 0 && now - prev < ForegroundCacheTtlTicks) return lastForegroundResult;
        var fg = GetForegroundWindow();
        bool result;
        if (fg == 0) result = PlatformInfo.Current.IsWine;
        else
        {
            _ = GetWindowThreadProcessId(fg, out var pid);
            result = pid == (uint)Environment.ProcessId;
        }
        lastForegroundResult = result;
        Volatile.Write(ref lastForegroundCheckTicks, now);
        return result;
    }

    public static bool IsOsKeyDown(int vk)
    {
        if (vk <= 0) return false;
        if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        if (!PlatformInfo.Current.IsWine) return false;
        return vk switch
        {
            VkControl => IsGameKeyDown(VirtualKey.CONTROL) || IsGameKeyDown(VirtualKey.LCONTROL) || IsGameKeyDown(VirtualKey.RCONTROL),
            VkShift => IsGameKeyDown(VirtualKey.SHIFT) || IsGameKeyDown(VirtualKey.LSHIFT) || IsGameKeyDown(VirtualKey.RSHIFT),
            VkMenu => IsGameKeyDown(VirtualKey.MENU) || IsGameKeyDown(VirtualKey.LMENU) || IsGameKeyDown(VirtualKey.RMENU),
            _ => IsGameKeyDown((VirtualKey)vk),
        };
    }

    public static bool IsGameKeyDown(VirtualKey vk)
    {
        try { return DalamudServices.KeyState.IsVirtualKeyValid(vk) && DalamudServices.KeyState[vk]; }
        catch { return false; }
    }

    public static unsafe bool IsGameTextInputActive()
    {
        try
        {
            var rapture = RaptureAtkModule.Instance();
            return rapture != null && rapture->IsTextInputActive();
        }
        catch { return false; }
    }

    public static void ConsumeGameKey(VirtualKey vk)
    {
        if (vk == VirtualKey.NO_KEY) return;
        try
        {
            if (DalamudServices.KeyState.IsVirtualKeyValid(vk))
            {
                DalamudServices.KeyState[vk] = false;
                DalamudServices.KeyState.SetRawValue(vk, 0);
            }
        }
        catch { /* Ignore keys outside FFXIV's SeVirtualKey map (e.g. F13-F24, Pause, mouse buttons). */ }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
}
