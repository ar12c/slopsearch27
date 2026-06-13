using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI;
using Windows.UI.Composition;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;

namespace Spotlight.Shell.Composition;

/// <summary>
/// Question 2 probe: does <c>Microsoft.Graphics.Win2D</c> 1.3.2 interop with the SYSTEM
/// <see cref="Windows.UI.Composition.Compositor"/>?
///
/// FINDING (compile-time, definitive): NO.
/// <c>CanvasComposition.CreateCompositionGraphicsDevice</c> in Win2D 1.3.2 has the signature
/// <c>(Microsoft.UI.Composition.Compositor, CanvasDevice)</c>. Passing the system
/// <c>Windows.UI.Composition.Compositor</c> produces:
///   error CS1503: Argument 1: cannot convert from 'Windows.UI.Composition.Compositor'
///                 to 'Microsoft.UI.Composition.Compositor'
/// and likewise <c>CreateDrawingSession</c> wants <c>Microsoft.UI.Composition.CompositionDrawingSurface</c>.
/// Win2D 1.3.x is WinUI3-only; it does NOT bridge the system (Windows.UI) compositor.
///
/// The original probe body that triggers the compile error is preserved below in an
/// <c>#if WIN2D_PROBE</c> block (off by default) so the rest of the spike compiles and the
/// transparent-window / system-compositor hosting result (Q1) can be observed at runtime.
/// Define <c>WIN2D_PROBE</c> to reproduce the exact CS1503 errors.
/// </summary>
internal static class Win2DProbe
{
    public static void Run(Compositor systemCompositor)
    {
        Log("=== Win2D interop probe ===");
        Log("COMPILE-TIME FINDING: Win2D 1.3.2 CanvasComposition.CreateCompositionGraphicsDevice");
        Log("requires Microsoft.UI.Composition.Compositor, NOT system Windows.UI.Composition.Compositor.");
        Log("Passing the system compositor => CS1503 (cannot convert Windows.UI.Composition.Compositor");
        Log("to Microsoft.UI.Composition.Compositor). Win2D 1.3.x is WinUI3-only.");
        Log("Reproduce by building with -p:DefineConstants=WIN2D_PROBE.");

#if WIN2D_PROBE
        // This block does not compile against the system compositor — it is the live
        // reproduction of the Q2 finding. Build with WIN2D_PROBE defined to see CS1503.
        try
        {
            using var canvasDevice = CanvasDevice.GetSharedDevice();
            CompositionGraphicsDevice graphicsDevice =
                CanvasComposition.CreateCompositionGraphicsDevice(systemCompositor, canvasDevice);
            var surface = graphicsDevice.CreateDrawingSurface(
                new Windows.Foundation.Size(560, 56),
                Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                Windows.Graphics.DirectX.DirectXAlphaMode.Premultiplied);
            using (var ds = CanvasComposition.CreateDrawingSession(surface))
            {
                ds.Clear(Color.FromArgb(0, 0, 0, 0));
                ds.FillRoundedRectangle(new Windows.Foundation.Rect(0, 0, 560, 56), 24, 24,
                    Color.FromArgb(180, 18, 18, 22));
            }
            var surfaceBrush = systemCompositor.CreateSurfaceBrush(surface);
            var sprite = systemCompositor.CreateSpriteVisual();
            sprite.Size = new Vector2(560, 56);
            sprite.Brush = surfaceBrush;
            Log("UNEXPECTED: Win2D interop SUCCEEDED at runtime.");
        }
        catch (Exception ex)
        {
            int hr = Marshal.GetHRForException(ex);
            Log($"RUNTIME FAILURE {ex.GetType().FullName}: {ex.Message} HRESULT=0x{hr:X8}");
        }
#endif
        Log("=== Win2D interop probe END ===");
    }

    private static void Log(string m) => Console.WriteLine($"[Win2DProbe] {m}");
}

