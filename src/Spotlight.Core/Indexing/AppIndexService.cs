using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Spotlight.Core.Abstractions;
using Spotlight.Core.Models;

namespace Spotlight.Core.Indexing;

/// <summary>
/// Builds and caches an index of installed Windows applications by enumerating
/// Start Menu <c>.lnk</c> shortcuts and UWP/Store apps (via the
/// <c>shell:AppsFolder</c> known folder), then answers fuzzy queries through
/// <see cref="FuzzyMatcher"/>.
///
/// Per the design spec, scanning must degrade gracefully: every source is guarded
/// and any failure is swallowed so a partial (or empty) index is still usable and
/// "Ask AI" continues to work.
/// </summary>
public sealed class AppIndexService : IAppIndexService
{
    // Snapshot of the current index. Replaced atomically at the end of BuildAsync.
    private volatile IReadOnlyList<AppEntry> _entries = Array.Empty<AppEntry>();

    /// <summary>Production constructor: scans the real machine on <see cref="BuildAsync"/>.</summary>
    public AppIndexService()
    {
    }

    /// <summary>
    /// Testing seam: pre-populate the index with a fixed seed and perform no scan.
    /// </summary>
    internal AppIndexService(IReadOnlyList<AppEntry> seed)
    {
        _entries = seed ?? Array.Empty<AppEntry>();
    }

    /// <inheritdoc />
    public int Count => _entries.Count;

    /// <inheritdoc />
    public async Task BuildAsync(CancellationToken cancellationToken = default)
    {
        // Run the (potentially slow, IO/COM-heavy) scan off the calling thread.
        var entries = await Task.Run(() => Scan(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        _entries = entries;
    }

    /// <inheritdoc />
    public IReadOnlyList<AppEntry> Search(string query)
        => FuzzyMatcher.Rank(_entries, query);

    /// <summary>
    /// Enumerate every source, deduplicate by display name (preferring .lnk
    /// shortcuts), and return the combined list. Never throws.
    /// </summary>
    private static IReadOnlyList<AppEntry> Scan(CancellationToken cancellationToken)
    {
        // Keyed by lower-cased display name. .lnk entries are added first and win
        // over later AppsFolder entries with the same name.
        var byName = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);

        if (!OperatingSystem.IsWindows())
            return Array.Empty<AppEntry>();

        // (a) Start Menu shortcuts (preferred on duplicate names).
        foreach (var entry in EnumerateStartMenuShortcuts(cancellationToken))
            byName.TryAdd(entry.DisplayName, entry);

        // (b) UWP / Store apps from shell:AppsFolder.
        foreach (var entry in EnumerateAppsFolder(cancellationToken))
            byName.TryAdd(entry.DisplayName, entry);

        return byName.Values.ToList();
    }

    // -----------------------------------------------------------------------
    // (a) Start Menu .lnk shortcuts
    // -----------------------------------------------------------------------

    [SupportedOSPlatform("windows")]
    private static IEnumerable<AppEntry> EnumerateStartMenuShortcuts(CancellationToken cancellationToken)
    {
        var roots = new[]
        {
            CombinePrograms(Environment.SpecialFolder.CommonStartMenu),
            CombinePrograms(Environment.SpecialFolder.StartMenu),
        };

        var results = new List<AppEntry>();
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
            }
            catch
            {
                // Permission/IO error on a whole root: skip it.
                continue;
            }

            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    // DisplayName = filename without ".lnk"; LaunchTarget = full path;
                    // no AUMID; icon resolved from the .lnk itself.
                    results.Add(new AppEntry(name, path, AppUserModelId: null, IconRef: path));
                }
                catch
                {
                    // Skip a single problematic shortcut, keep scanning.
                }
            }
        }

        return results;
    }

    private static string CombinePrograms(Environment.SpecialFolder folder)
    {
        var baseDir = Environment.GetFolderPath(folder);
        return string.IsNullOrEmpty(baseDir) ? string.Empty : Path.Combine(baseDir, "Programs");
    }

    // -----------------------------------------------------------------------
    // (b) UWP / Store apps via shell:AppsFolder
    // -----------------------------------------------------------------------

    [SupportedOSPlatform("windows")]
    private static IEnumerable<AppEntry> EnumerateAppsFolder(CancellationToken cancellationToken)
    {
        var results = new List<AppEntry>();

        IShellItem? folder = null;
        IEnumShellItems? enumItems = null;
        try
        {
            // Bind the shell:AppsFolder known folder as an IShellItem and enumerate
            // its children. Each child's parsing name is the app's AUMID.
            int hr = SHCreateItemFromParsingName(AppsFolderParsingName, IntPtr.Zero, IID_IShellItem, out folder);
            if (hr != 0 || folder is null)
                return results;

            object enumObj;
            hr = folder.BindToHandler(IntPtr.Zero, BHID_EnumItems, IID_IEnumShellItems, out enumObj);
            if (hr != 0 || enumObj is null)
                return results;

            enumItems = (IEnumShellItems)enumObj;

            var fetched = new IShellItem[1];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                hr = enumItems.Next(1, fetched, out int got);
                if (hr != 0 || got == 0 || fetched[0] is null)
                    break;

                var item = fetched[0];
                try
                {
                    string? displayName = TryGetDisplayName(item, SIGDN.NORMALDISPLAY);
                    string? aumid = TryGetDisplayName(item, SIGDN.DESKTOPABSOLUTEPARSING);

                    if (!string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(aumid))
                    {
                        // LaunchTarget = shell:AppsFolder\<AUMID>; icon ref = AUMID.
                        results.Add(new AppEntry(
                            displayName!,
                            "shell:AppsFolder\\" + aumid,
                            AppUserModelId: aumid,
                            IconRef: aumid));
                    }
                }
                catch
                {
                    // Skip a single bad item, keep enumerating.
                }
                finally
                {
                    ReleaseComObject(item);
                    fetched[0] = null!;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Any COM/shell failure: yield whatever we gathered so far (often none).
        }
        finally
        {
            ReleaseComObject(enumItems);
            ReleaseComObject(folder);
        }

        return results;
    }

    [SupportedOSPlatform("windows")]
    private static string? TryGetDisplayName(IShellItem item, SIGDN form)
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            int hr = item.GetDisplayName(form, out ptr);
            if (hr != 0 || ptr == IntPtr.Zero)
                return null;
            return Marshal.PtrToStringUni(ptr);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static void ReleaseComObject(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); }
            catch { /* best-effort */ }
        }
    }

    // -----------------------------------------------------------------------
    // COM interop declarations
    // -----------------------------------------------------------------------

    // "shell:AppsFolder" is the parse name of the virtual Applications folder
    // (FOLDERID_AppsFolder, {1e87508d-89c2-42f0-8a7e-645a0f50ca58}).
    private const string AppsFolderParsingName = "shell:AppsFolder";

    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IID_IEnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");
    private static readonly Guid BHID_EnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");

    private enum SIGDN : uint
    {
        NORMALDISPLAY = 0x00000000,
        DESKTOPABSOLUTEPARSING = 0x80028000, // yields the AUMID for AppsFolder items
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        // Only the methods we use are declared with real signatures; the rest are
        // placeholders to preserve vtable layout.
        [PreserveSig] int BindToHandler(IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);

        [PreserveSig] int GetParent(out IShellItem ppsi);

        [PreserveSig] int GetDisplayName(SIGDN sigdnName, out IntPtr ppszName);

        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("70629033-e363-4a28-a567-0db78006e6d7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig] int Next(uint celt,
            [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Interface, SizeParamIndex = 0)] IShellItem[] rgelt,
            out int pceltFetched);

        [PreserveSig] int Skip(uint celt);

        [PreserveSig] int Reset();

        [PreserveSig] int Clone(out IEnumShellItems ppenum);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);
}
