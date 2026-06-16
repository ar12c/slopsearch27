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

            // ALL overlay geometry is expressed as a PERCENTAGE of the primary monitor's physical
            // pixels (Per-Monitor-V2 aware, so SM_CXSCREEN/SM_CYSCREEN are physical px), so the
            // overlay scales to the display instead of being pinned to one resolution. The fractions
            // below were calibrated on a 4K display (3840x2160): each is the original tuned pixel
            // value divided by that reference, so a 4K screen reproduces the old look and a 1080p
            // screen gets proportionally smaller geometry (≈half). The whole pill UI — fonts,
            // padding, icons — is derived from pillHeight downstream, so scaling height scales it all.
            const float WidthFrac      = 0.27f;     // bar width   ÷ screen width
            const float PillHeightFrac = 185f / 2160f;  // 8.56% of screen height (4K: 185px)
            const float MarginFrac     = 72f  / 2160f;  // 3.33% — drop-shadow margin (4K: 72px)
            const float CardGapFrac    = 26f  / 2160f;  // 1.20% — pill→card gap     (4K: 26px)
            const float CardHeightFrac = 540f / 2160f;  // 25.0% — answer-card region (4K: 540px)

            int screenW = Win32.GetSystemMetrics(Win32.SM_CXSCREEN);
            int screenH = Win32.GetSystemMetrics(Win32.SM_CYSCREEN);

            // Width clamped to a sane floor so a tiny/odd display can't produce a sliver; falls back
            // to a 4K-sized default if the metric is 0. Heights fall back to their 4K px likewise.
            int pillWidth  = screenW > 0 ? Math.Max(480, (int)MathF.Round(screenW * WidthFrac)) : 1040;
            int pillHeight = screenH > 0 ? (int)MathF.Round(screenH * PillHeightFrac) : 185;
            int margin     = screenH > 0 ? (int)MathF.Round(screenH * MarginFrac)     : 72;
            int cardGap    = screenH > 0 ? (int)MathF.Round(screenH * CardGapFrac)    : 26;
            int cardHeight = screenH > 0 ? (int)MathF.Round(screenH * CardHeightFrac) : 540;

            // The window reserves room BELOW the pill for the Ask-AI answer card (gap + cardHeight),
            // which the merged-body shader fuses to the pill when an answer is shown (Task 5). The
            // pill stays top-centre and unmoved whether or not the card is visible. Persists until
            // the user exits via the tray Quit item (no auto-close).
            host.Run(pillWidth: pillWidth, pillHeight: pillHeight, margin: margin,
                     cardGap: cardGap, cardHeight: cardHeight);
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
