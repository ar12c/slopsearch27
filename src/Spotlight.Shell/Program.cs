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
            // Bar width scales to the display: ~33% of the primary monitor's physical width
            // (Per-Monitor-V2 aware, so SM_CXSCREEN is physical px). Clamped to a sane floor so a
            // tiny/odd display can't produce a sliver. Falls back to 1040 if the metric is 0.
            int screenW = Win32.GetSystemMetrics(Win32.SM_CXSCREEN);
            int pillWidth = screenW > 0 ? Math.Max(720, (int)MathF.Round(screenW * 0.33f)) : 1040;

            // Taller, narrower rounded glass pill with a 72px margin for its drop shadow.
            // The window also reserves room BELOW the pill for the Ask-AI answer card (gap +
            // cardHeight), which the merged-body shader fuses to the pill when an answer is
            // shown (Task 5). The pill stays top-centre and unmoved whether or not the card is
            // visible. Persists until the user exits via the tray Quit item (no auto-close).
            host.Run(pillWidth: pillWidth, pillHeight: 185, margin: 72,
                     cardGap: 26, cardHeight: 540);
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
