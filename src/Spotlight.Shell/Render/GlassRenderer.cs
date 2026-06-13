using System.Runtime.InteropServices;
using Windows.UI.Composition;
using WinRT;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D = Vortice.Direct2D1;

using Spotlight.Shell.Interop;

namespace Spotlight.Shell.Render;

/// <summary>
/// Renders a STATIC liquid-glass pill with Direct2D into a DXGI composition swapchain,
/// then bridges that swapchain into the system <see cref="Compositor"/> as an
/// <see cref="ICompositionSurface"/> via <c>ICompositorInterop.CreateCompositionSurfaceForSwapChain</c>.
///
/// This proves the GPU -> Windows.UI.Composition surface interop (the critical path) and
/// produces the first real glass-looking surface. No desktop capture / refraction shader yet.
/// </summary>
internal sealed class GlassRenderer : IDisposable
{
    private readonly int _width;
    private readonly int _height;

    private ID3D11Device? _d3dDevice;
    private IDXGIDevice? _dxgiDevice;
    private IDXGIFactory2? _dxgiFactory;
    private IDXGISwapChain1? _swapChain;

    private D2D.ID2D1Device? _d2dDevice;
    private D2D.ID2D1DeviceContext? _d2dContext;
    private D2D.ID2D1Bitmap1? _targetBitmap;

    public ICompositionSurface Surface { get; private set; } = null!;

    public GlassRenderer(int width, int height)
    {
        _width = width;
        _height = height;
    }

    /// <summary>
    /// Builds the D3D11 device, the composition swapchain, the Direct2D target, draws the
    /// pill once, presents, and produces an <see cref="ICompositionSurface"/> bound to
    /// <paramref name="compositor"/>.
    /// </summary>
    public void Initialize(Compositor compositor)
    {
        CreateDeviceAndSwapChain();
        CreateD2DTarget();
        DrawPill();
        Present();
        Surface = CreateCompositionSurface(compositor);
        Log("GlassRenderer initialized: D2D pill rendered and bridged to ICompositionSurface.");
    }

    private void CreateDeviceAndSwapChain()
    {
        // 1. D3D11 device. BgraSupport is REQUIRED for Direct2D interop.
        var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        var result = D3D11.D3D11CreateDevice(
            adapter: null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out _d3dDevice);
        result.CheckError();
        Log("D3D11 hardware device created (BgraSupport).");

        _dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();

        // 2. Composition swapchain via IDXGIFactory2.CreateSwapChainForComposition.
        using var adapter = _dxgiDevice.GetAdapter();
        _dxgiFactory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
            Flags = SwapChainFlags.None,
        };

        _swapChain = _dxgiFactory.CreateSwapChainForComposition(_d3dDevice!, desc);
        Log($"Composition swapchain created {_width}x{_height} (B8G8R8A8 premultiplied, flip-sequential).");
    }

    private void CreateD2DTarget()
    {
        // 3. Direct2D device + context from the DXGI device.
        _d2dDevice = D2D.D2D1.D2D1CreateDevice(_dxgiDevice!, null);
        _d2dContext = _d2dDevice.CreateDeviceContext(D2D.DeviceContextOptions.None);

        using var backBuffer = _swapChain!.GetBuffer<IDXGISurface>(0);

        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target | D2D.BitmapOptions.CannotDraw,
        };

        _targetBitmap = _d2dContext.CreateBitmapFromDxgiSurface(backBuffer, bmpProps);
        _d2dContext.Target = _targetBitmap;
        Log("Direct2D device context bound to swapchain backbuffer bitmap (Target|CannotDraw).");
    }

    private void DrawPill()
    {
        var ctx = _d2dContext!;
        float w = _width;
        float h = _height;
        float radius = Math.Min(28f, h / 2f);

        ctx.BeginDraw();
        // Fully transparent clear (premultiplied) so corners are see-through.
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));

        var rect = new Vortice.RawRectF(0f, 0f, w, h);
        var rounded = new D2D.RoundedRectangle(rect, radius, radius);

        // Vertical glass gradient: near-black top -> translucent grey bottom.
        // D2D brushes take STRAIGHT (non-premultiplied) colors; the premultiplied target
        // conversion is handled by D2D automatically.
        var stops = new[]
        {
            new D2D.GradientStop { Position = 0.0f, Color = new Color4(0.04f, 0.04f, 0.05f, 0.92f) },
            new D2D.GradientStop { Position = 1.0f, Color = new Color4(0.20f, 0.20f, 0.22f, 0.28f) },
        };

        using var stopCollection = ctx.CreateGradientStopCollection(stops);
        using var fillBrush = ctx.CreateLinearGradientBrush(
            new D2D.LinearGradientBrushProperties
            {
                StartPoint = new System.Numerics.Vector2(0f, 0f),
                EndPoint = new System.Numerics.Vector2(0f, h),
            },
            stopCollection);

        ctx.FillRoundedRectangle(rounded, fillBrush);

        // 1px specular highlight along the top rim.
        using var highlight = ctx.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.5f));
        // A horizontal line just inside the top edge, inset by the corner radius.
        ctx.DrawLine(
            new System.Numerics.Vector2(radius, 0.75f),
            new System.Numerics.Vector2(w - radius, 0.75f),
            highlight,
            1.0f);

        ctx.EndDraw();
        Log("Pill drawn: gradient fill + top specular highlight.");
    }

    private void Present()
    {
        _swapChain!.Present(1, PresentFlags.None);
        Log("Swapchain presented.");
    }

    /// <summary>
    /// Bridges the native swapchain into the supplied managed <see cref="Compositor"/> via
    /// <c>ICompositorInterop.CreateCompositionSurfaceForSwapChain</c> and marshals the result
    /// back to a projected <see cref="ICompositionSurface"/>.
    /// </summary>
    private ICompositionSurface CreateCompositionSurface(Compositor compositor)
    {
        // Get ICompositorInterop off the managed Compositor (same CCW marshalling approach
        // as ICompositorDesktopInterop in CompositorHost).
        var interop = compositor.As<ICompositorInterop>();

        // Native IUnknown* for the swapchain (Vortice exposes it as NativePointer).
        IntPtr nativeSwapChain = _swapChain!.NativePointer;

        interop.CreateCompositionSurfaceForSwapChain(nativeSwapChain, out IntPtr surfacePtr);

        var surface = MarshalInterface<ICompositionSurface>.FromAbi(surfacePtr);
        Marshal.Release(surfacePtr);
        Log("ICompositorInterop.CreateCompositionSurfaceForSwapChain OK; ICompositionSurface produced.");
        return surface;
    }

    private static void Log(string m) => Console.WriteLine($"[GlassRenderer] {m}");

    public void Dispose()
    {
        _targetBitmap?.Dispose();
        _d2dContext?.Dispose();
        _d2dDevice?.Dispose();
        _swapChain?.Dispose();
        _dxgiFactory?.Dispose();
        _dxgiDevice?.Dispose();
        _d3dDevice?.Dispose();
    }
}
