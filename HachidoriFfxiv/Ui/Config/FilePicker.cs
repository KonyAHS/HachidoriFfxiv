namespace HachidoriFfxiv.Ui;

/// <summary>Lightweight Win32 file picker for Yomitan .zip archives and JSON settings exports.</summary>
internal static class FilePicker
{
    private const int OfnAllowMultiSelect = 0x00000200, OfnExplorer = 0x00080000, OfnFileMustExist = 0x00001000, OfnPathMustExist = 0x00000800, OfnNoChangeDir = 0x00000008;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int lStructSize;
        public nint hwndOwner, hInstance;
        public string lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter, nFilterIndex;
        public nint lpstrFile;
        public int nMaxFile;
        public nint lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir, lpstrTitle;
        public int Flags;
        public short nFileOffset, nFileExtension;
        public string? lpstrDefExt;
        public nint lCustData, lpfnHook;
        public string? lpTemplateName;
        public nint pvReserved;
        public int dwReserved, FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileNameW(ref OpenFileName lpofn);

    public static IReadOnlyList<string> PickZipFiles(string title = "Select Yomitan Dictionary (.zip)") =>
        PickFiles(title, "Yomitan Dictionary (*.zip)\0*.zip\0All Files (*.*)\0*.*\0\0", multiSelect: true);

    public static string? PickJsonFile(string title = "Select Yomitan Settings (.json)", string filterLabel = "JSON Files (*.json)") =>
        PickFiles(title, $"{filterLabel}\0*.json\0All Files (*.*)\0*.*\0\0", multiSelect: false) is [var first, ..] ? first : null;

    private static IReadOnlyList<string> PickFiles(string title, string filter, bool multiSelect)
    {
        if (!OperatingSystem.IsWindows()) return [];
        const int maxChars = 16384;
        var buffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(buffer, 0);
            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(), lpstrFilter = filter, nFilterIndex = 1,
                lpstrFile = buffer, nMaxFile = maxChars, lpstrTitle = title,
                Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir | (multiSelect ? OfnAllowMultiSelect : 0),
            };
            if (!GetOpenFileNameW(ref ofn)) return [];
            var parts = new List<string>();
            for (var off = 0; off < maxChars;)
            {
                var str = Marshal.PtrToStringUni(buffer + off * sizeof(char));
                if (string.IsNullOrEmpty(str)) break;
                parts.Add(str);
                off += str.Length + 1;
            }
            if (parts.Count <= 1) return parts;
            var files = new List<string>(parts.Count - 1);
            for (var i = 1; i < parts.Count; i++) files.Add(Path.Combine(parts[0], parts[i]));
            return files;
        }
        catch { return []; }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
