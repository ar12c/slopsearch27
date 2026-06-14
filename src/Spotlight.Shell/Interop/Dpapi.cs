using System.Runtime.InteropServices;
using System.Text;

namespace Spotlight.Shell.Interop;

/// <summary>
/// Thin Windows DPAPI wrapper (CurrentUser scope) used to encrypt the API key at rest
/// (spec §7). Backed by <c>CryptProtectData</c>/<c>CryptUnprotectData</c> via P/Invoke.
///
/// CurrentUser scope ties the ciphertext to the logged-in Windows account: copying
/// <c>settings.json</c> to another machine or user makes <see cref="Unprotect"/> fail, which the
/// caller treats as "key missing" and re-prompts (spec §10). Both methods are no-throw — they
/// return <c>null</c> on any failure so a corrupt/foreign blob never crashes the overlay.
/// </summary>
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    // Never show a UI prompt from a background/native callback context.
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> with DPAPI (CurrentUser) and returns the ciphertext
    /// as base64, or <c>null</c> on failure.
    /// </summary>
    public static string? Protect(string plaintext)
    {
        if (plaintext is null)
            return null;

        byte[] data = Encoding.UTF8.GetBytes(plaintext);
        var inBlob = default(DATA_BLOB);
        var outBlob = default(DATA_BLOB);
        IntPtr pIn = IntPtr.Zero;
        try
        {
            pIn = Marshal.AllocHGlobal(Math.Max(1, data.Length));
            Marshal.Copy(data, 0, pIn, data.Length);
            inBlob.cbData = data.Length;
            inBlob.pbData = pIn;

            if (!CryptProtectData(ref inBlob, "LiquidSpotlight ApiKey", IntPtr.Zero,
                                  IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob))
                return null;

            var outBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, outBytes, 0, outBlob.cbData);
            return Convert.ToBase64String(outBytes);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pIn != IntPtr.Zero) Marshal.FreeHGlobal(pIn);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    /// <summary>
    /// Decrypts a base64 DPAPI blob produced by <see cref="Protect"/> back to plaintext, or
    /// returns <c>null</c> on any failure (not base64, corrupt blob, or a different user/machine).
    /// </summary>
    public static string? Unprotect(string base64)
    {
        if (string.IsNullOrEmpty(base64))
            return null;

        byte[] data;
        try { data = Convert.FromBase64String(base64); }
        catch { return null; }

        var inBlob = default(DATA_BLOB);
        var outBlob = default(DATA_BLOB);
        IntPtr pIn = IntPtr.Zero;
        try
        {
            pIn = Marshal.AllocHGlobal(Math.Max(1, data.Length));
            Marshal.Copy(data, 0, pIn, data.Length);
            inBlob.cbData = data.Length;
            inBlob.pbData = pIn;

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero,
                                    IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob))
                return null;

            var outBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, outBytes, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(outBytes);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pIn != IntPtr.Zero) Marshal.FreeHGlobal(pIn);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}
