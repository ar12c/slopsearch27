using System.Runtime.InteropServices;

namespace Spotlight.Shell.Interop;

/// <summary>
/// Shows the native Windows file-open dialog (Common Item Dialog / <c>IFileOpenDialog</c>)
/// and returns the chosen file-system paths. Used by the paperclip "attach files" affordance.
/// </summary>
/// <remarks>
/// <para><b>Threading contract.</b> A COM modal dialog requires a single-threaded apartment
/// (STA), and we must not assume the caller's thread is STA — nor block the caller's
/// render/message loop on a modal window. So <see cref="PickFilesAsync"/> spins up a
/// dedicated STA thread, runs the entire dialog interaction there (CoInitializeEx →
/// CoCreateInstance → Show → read results → release → CoUninitialize), and completes the
/// returned <see cref="Task"/> with the result.</para>
/// <para><b>Result-marshaling contract.</b> The path list arrives on the returned Task's
/// continuation, NOT on the caller's message thread. The CALLER is responsible for
/// marshaling the result back onto whatever thread owns its UI/state (e.g. posting to the
/// message loop). This helper does no focus, auto-hide, or VM/UI wiring.</para>
/// <para>The task NEVER faults: cancel and every failure mode resolve to an empty list.</para>
/// </remarks>
internal static class FilePicker
{
    // COINIT_APARTMENTTHREADED — initialize the STA worker thread for COM.
    private const uint COINIT_APARTMENTTHREADED = 0x2;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    // Combined supported set offered as the default filter, plus narrower Images/Text rows.
    private const string ImagesSpec    = "*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp";
    private const string TextSpec      = "*.txt;*.md;*.markdown;*.csv;*.json;*.log;*.xml;*.yaml;*.yml";
    private const string SupportedSpec = ImagesSpec + ";" + TextSpec;

    /// <summary>
    /// Shows the multi-select file-open dialog owned by <paramref name="ownerHwnd"/> and
    /// returns the chosen full file-system paths (empty if cancelled). NON-BLOCKING for the
    /// caller: the modal dialog runs on a dedicated STA thread so it never blocks the
    /// render/message loop. The result is delivered on the Task continuation — see the
    /// type-level remarks for the threading/marshaling contract. The task never throws.
    /// </summary>
    public static Task<IReadOnlyList<string>> PickFilesAsync(IntPtr ownerHwnd)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            // Worst case, hand back an empty list — the task must never fault.
            tcs.TrySetResult(RunDialog(ownerHwnd));
        })
        {
            IsBackground = true,
            Name = "FilePickerSTA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return tcs.Task;
    }

    /// <summary>
    /// Runs the full dialog interaction on the (already-STA) calling thread and returns the
    /// selected paths. Swallows every failure into an empty list; logs via Console.WriteLine.
    /// </summary>
    private static IReadOnlyList<string> RunDialog(IntPtr ownerHwnd)
    {
        bool comInitialized = false;
        try
        {
            // S_OK (0) / S_FALSE (1) both mean COM is usable on this thread; anything else
            // (e.g. RPC_E_CHANGED_MODE) means we must not call CoUninitialize.
            int hrInit = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
            comInitialized = hrInit >= 0;

            object? dialogObj = null;
            try
            {
                int hrCreate = Win32.CoCreateInstance(
                    Win32.CLSID_FileOpenDialog,
                    IntPtr.Zero,
                    Win32.CLSCTX_INPROC_SERVER,
                    Win32.IID_IFileOpenDialog,
                    out dialogObj);

                if (hrCreate < 0 || dialogObj is not IFileOpenDialog dialog)
                {
                    Console.WriteLine($"[FilePicker] CoCreateInstance failed: 0x{hrCreate:X8}");
                    return Array.Empty<string>();
                }

                // Options: real file-system files only, must exist, allow multi-select.
                dialog.GetOptions(out uint options);
                options |= Win32.FOS_FORCEFILESYSTEM
                         | Win32.FOS_FILEMUSTEXIST
                         | Win32.FOS_PATHMUSTEXIST
                         | Win32.FOS_ALLOWMULTISELECT;
                dialog.SetOptions(options);

                var filters = new[]
                {
                    new Win32.COMDLG_FILTERSPEC { pszName = "Supported files", pszSpec = SupportedSpec },
                    new Win32.COMDLG_FILTERSPEC { pszName = "Images",          pszSpec = ImagesSpec },
                    new Win32.COMDLG_FILTERSPEC { pszName = "Text",            pszSpec = TextSpec },
                    new Win32.COMDLG_FILTERSPEC { pszName = "All files",       pszSpec = "*.*" },
                };
                dialog.SetFileTypes((uint)filters.Length, filters);
                dialog.SetFileTypeIndex(1); // 1-based — default to "Supported files"
                dialog.SetTitle("Attach files");

                int hrShow = dialog.Show(ownerHwnd);
                if (hrShow == Win32.ERROR_CANCELLED_HRESULT)
                {
                    return Array.Empty<string>();   // user cancelled — not an error
                }
                if (hrShow < 0)
                {
                    Console.WriteLine($"[FilePicker] Show failed: 0x{hrShow:X8}");
                    return Array.Empty<string>();
                }

                return ReadResults(dialog);
            }
            finally
            {
                if (dialogObj is not null)
                {
                    Marshal.FinalReleaseComObject(dialogObj);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FilePicker] {ex.GetType().Name}: {ex.Message}");
            return Array.Empty<string>();
        }
        finally
        {
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    /// <summary>
    /// Reads the multi-select results from the shown dialog into a list of file-system paths.
    /// Releases the IShellItemArray and each IShellItem it hands out.
    /// </summary>
    private static IReadOnlyList<string> ReadResults(IFileOpenDialog dialog)
    {
        IShellItemArray? items = null;
        try
        {
            dialog.GetResults(out items);
            if (items is null)
            {
                return Array.Empty<string>();
            }

            items.GetCount(out uint count);
            var paths = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                IShellItem? item = null;
                try
                {
                    items.GetItemAt(i, out item);
                    if (item is null)
                    {
                        continue;
                    }

                    item.GetDisplayName(Win32.SIGDN.SIGDN_FILESYSPATH, out string path);
                    if (!string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                }
                finally
                {
                    if (item is not null)
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }
            }

            return paths;
        }
        finally
        {
            if (items is not null)
            {
                Marshal.ReleaseComObject(items);
            }
        }
    }
}
