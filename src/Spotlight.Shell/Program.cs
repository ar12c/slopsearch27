using Spotlight.Shell.Composition;
using Spotlight.Shell.Interop;

namespace Spotlight.Shell;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // MUST be the first call, before any window/compositor work: the refraction crop is
        // computed in physical pixels from the WGC capture, so the whole process runs
        // Per-Monitor-V2 DPI-aware to keep window geometry in physical pixels too.
        Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        Console.WriteLine("[Spotlight] Liquid-glass overlay starting.");
        try
        {
            using var host = new CompositorHost();
            // ~1200x104 rounded glass pill, auto-close after 8s.
            host.Run(width: 1200, height: 104, autoCloseMs: 8000);
            Console.WriteLine("[Spotlight] Completed without fatal error.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Spotlight] FATAL: {ex.GetType().FullName}: {ex.Message}");
            Console.WriteLine($"[Spotlight] HRESULT: 0x{System.Runtime.InteropServices.Marshal.GetHRForException(ex):X8}");
            Console.WriteLine(ex.StackTrace);
        }
    }
}
