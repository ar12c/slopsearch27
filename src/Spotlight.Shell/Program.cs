using Spotlight.Shell.Composition;

namespace Spotlight.Shell;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Console.WriteLine("[Spike] Compositor + Win2D interop viability probe starting.");
        try
        {
            using var host = new CompositorHost();
            // ~560x56 rounded glass pill, auto-close after 8s.
            host.Run(width: 560, height: 56, autoCloseMs: 8000);
            Console.WriteLine("[Spike] Completed without fatal error.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Spike] FATAL: {ex.GetType().FullName}: {ex.Message}");
            Console.WriteLine($"[Spike] HRESULT: 0x{System.Runtime.InteropServices.Marshal.GetHRForException(ex):X8}");
            Console.WriteLine(ex.StackTrace);
        }
    }
}
