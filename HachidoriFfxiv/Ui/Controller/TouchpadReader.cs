using Microsoft.Win32.SafeHandles;

namespace HachidoriFfxiv.Ui;

/// <summary>Reads DualSense / DualShock 4 touchpad coordinates directly from Windows HID (shared, read-only).</summary>
internal sealed class TouchpadReader : IDisposable
{
    private const ushort SonyVid = 0x054C, DualSensePid = 0x0CE6, DualSenseEdgePid = 0x0DF2, DualShock4V1Pid = 0x05C4, DualShock4V2Pid = 0x09CC;
    private const uint DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10, GENERIC_READ = 0x80000000, FILE_SHARE_READ = 0x01, FILE_SHARE_WRITE = 0x02, OPEN_EXISTING = 3;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    private readonly object gate = new();
    private SafeFileHandle? handle;
    private Thread? thread;
    private volatile bool stopping, hidUnavailable;
    private float accumX, accumY;
    private long nextProbeTicks;
    private int probing;

    public bool Active => handle is { IsInvalid: false, IsClosed: false };

    public void Start()
    {
        if (PlatformInfo.Current.IsSteamDeck || hidUnavailable || thread is not null || Volatile.Read(ref probing) != 0) return;
        if (Stopwatch.GetTimestamp() < Interlocked.Read(ref nextProbeTicks)) return;
        if (Interlocked.CompareExchange(ref probing, 1, 0) != 0) return;

        stopping = false;
        _ = Task.Run(() =>
        {
            try
            {
                if (stopping) return;
                var found = OpenSonyController(out var unsupported);
                if (unsupported) { hidUnavailable = true; return; }
                if (found is null) { DelayNextProbe(); return; }
                var (h, pid, reportLen) = found.Value;
                if (stopping) { h.Dispose(); return; }
                handle = h;
                thread = new Thread(() => ReadLoop(h, pid, reportLen)) { IsBackground = true, Name = "Hachidori Touchpad" };
                thread.Start();
            }
            catch { DelayNextProbe(); }
            finally { Interlocked.Exchange(ref probing, 0); }
        });
    }

    public Vector2 ConsumeDelta()
    {
        lock (gate) { var d = new Vector2(accumX, accumY); accumX = accumY = 0; return d; }
    }

    public void Stop()
    {
        stopping = true;
        var h = handle; handle = null;
        if (h is { IsInvalid: false, IsClosed: false }) { CancelIoEx(h, nint.Zero); h.Dispose(); }
        var t = thread; thread = null;
        if (t is not null && t != Thread.CurrentThread) t.Join(10);
        lock (gate) accumX = accumY = 0;
    }

    public void Dispose() => Stop();

    private void DelayNextProbe() => Interlocked.Exchange(ref nextProbeTicks, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3);

    private void ReadLoop(SafeFileHandle h, ushort pid, int reportLen)
    {
        try
        {
            var buffer = new byte[Math.Max(64, reportLen)];
            bool prevTouching = false, isDualSense = pid is DualSensePid or DualSenseEdgePid;
            int prevId = -1, prevX = 0, prevY = 0;

            while (!stopping && !h.IsInvalid && !h.IsClosed && ReadFile(h, buffer, (uint)buffer.Length, out var read, nint.Zero) && read > 0)
            {
                var offset = (isDualSense, buffer[0]) switch { (true, 0x01) => 33, (true, 0x31) => 34, (false, 0x01) => 35, (false, 0x11) => 37, _ => -1 };
                if (offset < 0 || offset + 3 >= (int)read) continue;
                var header = buffer[offset];
                var down = (header & 0x80) == 0;
                int id = header & 0x7F, x = buffer[offset + 1] | ((buffer[offset + 2] & 0x0F) << 8), y = (buffer[offset + 2] >> 4) | (buffer[offset + 3] << 4);
                lock (gate)
                {
                    if (down && prevTouching && id == prevId && Math.Abs(x - prevX) < 400 && Math.Abs(y - prevY) < 400)
                        { accumX += x - prevX; accumY += y - prevY; }
                }
                (prevTouching, prevId, prevX, prevY) = (down, id, x, y);
            }
        }
        catch (Exception ex) { DiagnosticLog.Write("controller", $"Touchpad HID read stopped: {ex.Message}"); }
        finally
        {
            Interlocked.CompareExchange(ref handle, null, h);
            Interlocked.CompareExchange(ref thread, null, Thread.CurrentThread);
            try { if (!h.IsClosed) h.Dispose(); } catch { }
            DelayNextProbe();
        }
    }

    private static (SafeFileHandle Handle, ushort Pid, int ReportLen)? OpenSonyController(out bool unsupported)
    {
        unsupported = false;
        try
        {
            HidD_GetHidGuid(out var hidGuid);
            var set = SetupDiGetClassDevs(ref hidGuid, nint.Zero, nint.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == nint.Zero || set == new nint(-1)) return null;
            try
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                for (uint index = 0; SetupDiEnumDeviceInterfaces(set, nint.Zero, ref hidGuid, index, ref data); index++)
                {
                    SetupDiGetDeviceInterfaceDetail(set, ref data, nint.Zero, 0, out var needed, nint.Zero);
                    if (needed == 0 || needed > 4096) continue;
                    var detail = Marshal.AllocHGlobal((int)needed);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, needed, out _, nint.Zero)) continue;
                        var path = Marshal.PtrToStringUni(detail + 4);
                        if (string.IsNullOrEmpty(path)) continue;
                        var h = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nint.Zero, OPEN_EXISTING, 0, nint.Zero);
                        if (h.IsInvalid) { h.Dispose(); continue; }
                        var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (HidD_GetAttributes(h, ref attrs) && attrs.VendorID == SonyVid && attrs.ProductID is DualSensePid or DualSenseEdgePid or DualShock4V1Pid or DualShock4V2Pid)
                        {
                            var reportLen = 64;
                            if (HidD_GetPreparsedData(h, out var preparsed))
                            {
                                try { if (HidP_GetCaps(preparsed, out var caps) == HIDP_STATUS_SUCCESS && caps.InputReportByteLength > 0) reportLen = caps.InputReportByteLength; }
                                finally { HidD_FreePreparsedData(preparsed); }
                            }
                            return (h, attrs.ProductID, reportLen);
                        }
                        h.Dispose();
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch (Exception ex)
        {
            unsupported = PlatformInfo.Current.IsWine || ex is DllNotFoundException or EntryPointNotFoundException;
            DiagnosticLog.Write("controller", $"Windows HID touchpad probe unavailable: {ex.Message}");
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid InterfaceClassGuid; public uint Flags; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, VersionNumber; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
        public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("hid.dll", SetLastError = true)] private static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out nint p);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_FreePreparsedData(nint p);
    [DllImport("hid.dll", SetLastError = true)] private static extern int HidP_GetCaps(nint p, out HIDP_CAPS c);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint SetupDiGetClassDevs(ref Guid g, nint e, nint hwnd, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(nint set, nint info, ref Guid g, uint idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetail(nint set, ref SP_DEVICE_INTERFACE_DATA d, nint detail, uint size, out uint needed, nint info);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint sec, uint disp, uint flags, nint tmpl);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte[] buf, uint len, out uint read, nint ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIoEx(SafeFileHandle h, nint ov);
}
