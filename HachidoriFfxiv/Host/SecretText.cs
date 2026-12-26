using System.Security.Cryptography;

namespace HachidoriFfxiv;

/// <summary>
/// Keeps API keys unreadable in the files this plugin writes. Windows encrypts them for the current user, so a copied or
/// synced settings file, a backup or another account cannot read them.
/// </summary>
internal static class SecretText
{
    private const string Prefix = "dpapi:";
    private const int UiForbidden = 1;
    // Encrypting the same key twice gives different text; reusing it keeps unchanged settings files unchanged.
    private static readonly ConcurrentDictionary<string, string> Written = new(StringComparer.Ordinal);

    public static string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith(Prefix, StringComparison.Ordinal)) return value ?? string.Empty;
        if (Written.TryGetValue(value, out var known)) return known;
        try { return Written[value] = Prefix + Convert.ToBase64String(Crypt(Encoding.UTF8.GetBytes(value), protect: true)); }
        catch (Exception ex) when (ex is CryptographicException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Losing the key would be worse than storing it the way it always was.
            DiagnosticLog.Write("config", $"Could not encrypt an API key, so it is stored as plain text: {ex.Message}", DiagLevel.Warn);
            return value;
        }
    }

    /// <summary>Reads a stored key. Keys from before encryption are returned as they are; one from another user or PC is lost.</summary>
    public static string Reveal(string? stored)
    {
        if (stored is null || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored ?? string.Empty;
        try
        {
            var value = Encoding.UTF8.GetString(Crypt(Convert.FromBase64String(stored[Prefix.Length..]), protect: false));
            Written[value] = stored;
            return value;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or DllNotFoundException or EntryPointNotFoundException)
        {
            DiagnosticLog.Write("config", "An API key was encrypted by another Windows user or PC and cannot be read. Enter it again in the settings.", DiagLevel.Warn);
            return string.Empty;
        }
    }

    private static unsafe byte[] Crypt(byte[] input, bool protect)
    {
        fixed (byte* data = input)
        {
            var source = new Blob { Length = input.Length, Data = data };
            Blob result = default;
            if (!(protect ? CryptProtectData(&source, null, null, 0, 0, UiForbidden, &result) : CryptUnprotectData(&source, 0, null, 0, 0, UiForbidden, &result)))
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            try { return new ReadOnlySpan<byte>(result.Data, result.Length).ToArray(); }
            finally { new Span<byte>(result.Data, result.Length).Clear(); LocalFree((nint)result.Data); }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private unsafe struct Blob { public int Length; public byte* Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern unsafe bool CryptProtectData(Blob* input, string? description, Blob* entropy, nint reserved, nint prompt, int flags, Blob* output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern unsafe bool CryptUnprotectData(Blob* input, nint description, Blob* entropy, nint reserved, nint prompt, int flags, Blob* output);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
