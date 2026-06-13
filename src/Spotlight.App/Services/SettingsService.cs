using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Spotlight.App.Abstractions;
using Spotlight.Core.Settings;

namespace Spotlight.App.Services;

/// <summary>
/// Persists <see cref="SettingsModel"/> to
/// <c>%AppData%\LiquidSpotlight\settings.json</c>. The API key is encrypted at
/// rest with DPAPI (CurrentUser scope) via direct crypt32.dll P/Invoke, so no
/// external NuGet package is required. The key is never logged.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SettingsService : ISettingsStore
{
    // Optional entropy mixed into DPAPI to scope the blob to this app's data.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LiquidSpotlight.v1");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LiquidSpotlight",
        "settings.json");

    /// <summary>On-disk shape: plaintext fields plus a base64 DPAPI blob for the key.</summary>
    private sealed class PersistedSettings
    {
        public string? ApiKeyProtected { get; set; }
        public string BaseUrl { get; set; } = SettingsModel.DefaultBaseUrl;
        public string Model { get; set; } = SettingsModel.DefaultModel;
        public string Hotkey { get; set; } = SettingsModel.DefaultHotkey;
    }

    public SettingsModel Load()
    {
        var model = new SettingsModel();

        try
        {
            string path = SettingsPath;
            if (!File.Exists(path))
                return model; // defaults

            string json = File.ReadAllText(path);
            PersistedSettings? persisted = JsonSerializer.Deserialize<PersistedSettings>(json, JsonOptions);
            if (persisted is null)
                return model;

            model.BaseUrl = string.IsNullOrWhiteSpace(persisted.BaseUrl) ? SettingsModel.DefaultBaseUrl : persisted.BaseUrl;
            model.Model = string.IsNullOrWhiteSpace(persisted.Model) ? SettingsModel.DefaultModel : persisted.Model;
            model.Hotkey = string.IsNullOrWhiteSpace(persisted.Hotkey) ? SettingsModel.DefaultHotkey : persisted.Hotkey;

            // Decrypt the API key; on any failure leave it empty (e.g. profile copied
            // to another machine where the DPAPI blob cannot be unprotected).
            if (!string.IsNullOrEmpty(persisted.ApiKeyProtected))
            {
                try
                {
                    byte[] protectedBytes = Convert.FromBase64String(persisted.ApiKeyProtected);
                    byte[]? plain = Unprotect(protectedBytes);
                    if (plain is not null)
                        model.ApiKey = Encoding.UTF8.GetString(plain);
                }
                catch
                {
                    model.ApiKey = string.Empty;
                }
            }
        }
        catch
        {
            // Missing/corrupt file -> defaults.
            return new SettingsModel();
        }

        return model;
    }

    public void Save(SettingsModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string path = SettingsPath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string? protectedKey = null;
        if (!string.IsNullOrEmpty(settings.ApiKey))
        {
            byte[] keyBytes = Encoding.UTF8.GetBytes(settings.ApiKey);
            byte[]? blob = Protect(keyBytes);
            if (blob is not null)
                protectedKey = Convert.ToBase64String(blob);
        }

        var persisted = new PersistedSettings
        {
            ApiKeyProtected = protectedKey,
            BaseUrl = settings.BaseUrl,
            Model = settings.Model,
            Hotkey = settings.Hotkey,
        };

        string json = JsonSerializer.Serialize(persisted, JsonOptions);
        File.WriteAllText(path, json);
    }

    // ----- DPAPI via crypt32.dll P/Invoke -----

    /// <summary>DPAPI flag: never show a UI prompt during (un)protect.</summary>
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    /// <summary>Encrypt with DPAPI (CurrentUser). Returns null on failure.</summary>
    private static byte[]? Protect(byte[] data)
    {
        GCHandle dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        GCHandle entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = new DATA_BLOB();
        try
        {
            var inBlob = new DATA_BLOB { cbData = data.Length, pbData = dataHandle.AddrOfPinnedObject() };
            var entropyBlob = new DATA_BLOB { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };

            if (!CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob))
                return null;

            return CopyAndFree(ref outBlob);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dataHandle.IsAllocated) dataHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
        }
    }

    /// <summary>Decrypt a DPAPI blob (CurrentUser). Returns null on failure.</summary>
    private static byte[]? Unprotect(byte[] data)
    {
        GCHandle dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        GCHandle entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = new DATA_BLOB();
        try
        {
            var inBlob = new DATA_BLOB { cbData = data.Length, pbData = dataHandle.AddrOfPinnedObject() };
            var entropyBlob = new DATA_BLOB { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob))
                return null;

            return CopyAndFree(ref outBlob);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dataHandle.IsAllocated) dataHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
        }
    }

    /// <summary>Copy a DPAPI-allocated output blob to a managed array and LocalFree it.</summary>
    private static byte[]? CopyAndFree(ref DATA_BLOB blob)
    {
        if (blob.pbData == IntPtr.Zero || blob.cbData <= 0)
            return null;

        byte[] result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, blob.cbData);
        LocalFree(blob.pbData);
        blob.pbData = IntPtr.Zero;
        return result;
    }

    /// <summary>Mirrors the Win32 DATA_BLOB struct (DWORD length + buffer pointer).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
