using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI.Composition;
using WinRT;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D = Vortice.Direct2D1;
using D2DEffects = Vortice.Direct2D1.Effects;

using Spotlight.Shell.Interop;

namespace Spotlight.Shell.Render;

/// <summary>
/// Renders a LIVE liquid-glass pill: captures the desktop behind the overlay via
/// <see cref="BackdropSource"/> (WGC), crops the region under the pill, runs a
/// blur + saturation (+ optional edge displacement) effect graph in Direct2D, then
/// overlays the dark glass tint and specular rim. The result is presented through a
/// composition swapchain bridged into the system <see cref="Compositor"/>.
///
/// <see cref="Initialize"/> sets up the GPU pipeline; <see cref="RenderFrame"/> is
/// called each compositor tick to refresh the refraction from the live desktop.
/// </summary>
internal sealed class GlassRenderer : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly IntPtr _hwnd;

    private ID3D11Device? _d3dDevice;
    private IDXGIDevice? _dxgiDevice;
    private IDXGIFactory2? _dxgiFactory;
    private IDXGISwapChain1? _swapChain;

    private D2D.ID2D1Device? _d2dDevice;
    private D2D.ID2D1DeviceContext? _d2dContext;
    private D2D.ID2D1Bitmap1? _targetBitmap;

    // Live-capture pipeline (cached across frames for performance).
    private BackdropSource? _backdrop;
    private D2D.ID2D1Bitmap1? _cropBitmap;       // pill-sized desktop crop (effect source)
    private D2DEffects.GaussianBlur? _blur;
    private D2DEffects.Saturation? _saturation;
    private D2DEffects.DisplacementMap? _displacement; // optional edge lensing
    private D2D.ID2D1Bitmap? _displacementMap;   // static normal-ish ramp near the rim
    private D2D.ID2D1RoundedRectangleGeometry? _clipGeometry;
    private D2D.ID2D1Layer? _clipLayer;

    private bool _drawnOnce;
    private long _presentCount;

    private const bool EnableDisplacement = true;

    public ICompositionSurface Surface { get; private set; } = null!;

    public GlassRenderer(int width, int height, IntPtr hwnd)
    {
        _width = width;
        _height = height;
        _hwnd = hwnd;
    }

    /// <summary>
    /// Builds the D3D11 device, composition swapchain, Direct2D target, the cached effect
    /// graph, and starts desktop capture. Does NOT draw — call <see cref="RenderFrame"/>.
    /// </summary>
    public void Initialize(Compositor compositor)
    {
        CreateDeviceAndSwapChain();
        CreateD2DTarget();
        CreateEffectGraph();

        _backdrop = new BackdropSource(_dxgiDevice!, _hwnd);
        try
        {
            _backdrop.Start();
        }
        catch (Exception ex)
        {
            Log($"BackdropSource.Start() failed ({ex.Message}); falling back to static gradient.");
        }

        Surface = CreateCompositionSurface(compositor);
        Log("GlassRenderer initialized: live-capture pipeline ready, bridged to ICompositionSurface.");
    }

    private void CreateDeviceAndSwapChain()
    {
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

    private void CreateEffectGraph()
    {
        var ctx = _d2dContext!;

        // Pill-sized intermediate that the desktop crop is drawn into; this is the source
        // bitmap of the effect chain (must be a render target we can DrawBitmap into).
        var cropProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target,
        };
        _cropBitmap = ctx.CreateBitmap(new Vortice.Mathematics.SizeI(_width, _height), IntPtr.Zero, 0, cropProps);

        _blur = new D2DEffects.GaussianBlur(ctx) { StandardDeviation = 14f };
        _saturation = new D2DEffects.Saturation(ctx) { Value = 1.4f };

        // chain: cropBitmap -> blur -> saturation -> (displacement) -> draw
        _blur.SetInput(0, _cropBitmap, true);
        _saturation.SetInput(0, _blur.Output, true);

        if (EnableDisplacement)
        {
            _displacementMap = CreateEdgeDisplacementMap(ctx, _width, _height);
            _displacement = new D2DEffects.DisplacementMap(ctx)
            {
                Scale = 14f,
                XChannelSelect = D2D.ChannelSelector.R,
                YChannelSelect = D2D.ChannelSelector.G,
            };
            _displacement.SetInput(0, _saturation.Output, true); // image to displace
            _displacement.SetInput(1, _displacementMap, true);   // displacement field
        }

        // Rounded-rect clip geometry + layer, reused each frame.
        float radius = MathF.Min(28f, _height / 2f);
        var rrect = new D2D.RoundedRectangle(new Vortice.RawRectF(0f, 0f, _width, _height), radius, radius);
        _clipGeometry = ctx.Factory.CreateRoundedRectangleGeometry(rrect);
        _clipLayer = ctx.CreateLayer(null);

        Log($"Effect graph built (blur σ=14, saturation 1.4{(EnableDisplacement ? ", displacement scale 14" : "")}).");
    }

    /// <summary>
    /// Generates a small displacement field: neutral (no shift) in the interior, ramping
    /// near the rounded rim to push samples inward (R encodes X shift, G encodes Y shift,
    /// 128 == zero). Produces the lens-like bending of the desktop at the glass edge.
    /// </summary>
    private static D2D.ID2D1Bitmap CreateEdgeDisplacementMap(D2D.ID2D1DeviceContext ctx, int w, int h)
    {
        const int rim = 14;
        var pixels = new byte[w * h * 4]; // BGRA premultiplied; here treated as raw channels
        float radius = MathF.Min(28f, h / 2f);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                // Distance to the nearest edge of the rounded rect (approx via axis distances).
                float dx = MathF.Min(x, w - 1 - x);
                float dy = MathF.Min(y, h - 1 - y);
                float edge = MathF.Min(dx, dy);

                float shiftX = 0f, shiftY = 0f;
                if (edge < rim)
                {
                    float t = (rim - edge) / rim; // 0 interior -> 1 at the rim
                    // Push inward: if near left edge shift +x, near right shift -x, etc.
                    if (dx < dy)
                        shiftX = (x < w / 2 ? 1f : -1f) * t;
                    else
                        shiftY = (y < h / 2 ? 1f : -1f) * t;
                }

                int i = (y * w + x) * 4;
                // DisplacementMap reads selected channels as signed around 0.5 (128).
                pixels[i + 0] = (byte)Math.Clamp(128 + (int)(shiftX * 127f), 0, 255); // B (unused select)
                pixels[i + 1] = (byte)Math.Clamp(128 + (int)(shiftY * 127f), 0, 255); // G -> Y
                pixels[i + 2] = (byte)Math.Clamp(128 + (int)(shiftX * 127f), 0, 255); // R -> X
                pixels[i + 3] = 255;                                                  // A
            }
        }

        var props = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.None,
        };
        var size = new Vortice.Mathematics.SizeI(w, h);
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return ctx.CreateBitmap(size, handle.AddrOfPinnedObject(), (uint)(w * 4), props);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Refreshes the glass from the live desktop. Called every compositor tick. Falls back
    /// to the static gradient until the first captured frame arrives.
    /// </summary>
    public void RenderFrame()
    {
        ID3D11Texture2D? captured = null;
        bool gotFrame = _backdrop is not null
            && _backdrop.TryGetLatestTexture(out captured, out _, out _);

        if (!gotFrame)
        {
            if (!_drawnOnce)
            {
                DrawStaticFallback();
                Present();
            }
            return;
        }

        try
        {
            DrawLiveGlass(captured!);
            Present();
        }
        finally
        {
            captured!.Dispose();
        }
    }

    private void DrawLiveGlass(ID3D11Texture2D capturedTexture)
    {
        var ctx = _d2dContext!;

        // Wrap the captured monitor texture as a read-only D2D bitmap.
        using var dxgiSurface = capturedTexture.QueryInterface<IDXGISurface>();
        var srcProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.None,
        };
        using var desktopBitmap = ctx.CreateBitmapFromDxgiSurface(dxgiSurface, srcProps);

        // Compute the monitor-local rect of the pill (physical pixels).
        var src = ComputeSourceRect();

        // Draw the cropped desktop region into the pill-sized intermediate.
        var prevTarget = ctx.Target;
        ctx.Target = _cropBitmap;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));
        var destRect = new Vortice.RawRectF(0f, 0f, _width, _height);
        ctx.DrawBitmap(desktopBitmap, destRect, 1.0f, D2D.InterpolationMode.Linear, src, Matrix4x4.Identity);
        ctx.EndDraw();
        ctx.Target = prevTarget;

        // Composite the final pill into the swapchain backbuffer.
        ctx.Target = _targetBitmap;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));

        var layerParams = new D2D.LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(0f, 0f, _width, _height),
            GeometricMask = _clipGeometry,
            MaskAntialiasMode = D2D.AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            OpacityBrush = null,
            LayerOptions = D2D.LayerOptions1.None,
        };
        ctx.PushLayer(layerParams, _clipLayer);

        // Refracted desktop fills the pill.
        D2D.ID2D1Image refracted = EnableDisplacement && _displacement is not null
            ? _displacement.Output
            : _saturation!.Output;
        ctx.DrawImage(refracted, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceOver);

        // Dark glass tint OVER the live desktop.
        DrawTintAndRim(ctx);

        ctx.PopLayer();
        ctx.EndDraw();

        _drawnOnce = true;
    }

    /// <summary>
    /// The pill's rectangle in the monitor's physical pixel space, used to crop the
    /// captured full-monitor texture so the refraction lines up with what's behind it.
    /// </summary>
    private Vortice.RawRectF ComputeSourceRect()
    {
        if (!Win32.GetWindowRect(_hwnd, out Win32.RECT wr))
            return new Vortice.RawRectF(0f, 0f, _width, _height);

        IntPtr hmon = Win32.MonitorFromWindow(_hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
        int originX = 0, originY = 0;
        if (Win32.GetMonitorInfo(hmon, ref mi))
        {
            originX = mi.rcMonitor.Left;
            originY = mi.rcMonitor.Top;
        }

        float left = wr.Left - originX;
        float top = wr.Top - originY;
        return new Vortice.RawRectF(left, top, left + _width, top + _height);
    }

    private void DrawStaticFallback()
    {
        var ctx = _d2dContext!;
        ctx.Target = _targetBitmap;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));

        ctx.PushLayer(new D2D.LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(0f, 0f, _width, _height),
            GeometricMask = _clipGeometry,
            MaskAntialiasMode = D2D.AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = D2D.LayerOptions1.None,
        }, _clipLayer);

        DrawTintAndRim(ctx);

        ctx.PopLayer();
        ctx.EndDraw();
    }

    /// <summary>Dark-top → translucent-bottom glass tint plus the top specular rim line.</summary>
    private void DrawTintAndRim(D2D.ID2D1DeviceContext ctx)
    {
        float w = _width;
        float h = _height;
        float radius = MathF.Min(28f, h / 2f);
        var rounded = new D2D.RoundedRectangle(new Vortice.RawRectF(0f, 0f, w, h), radius, radius);

        var stops = new[]
        {
            new D2D.GradientStop { Position = 0.0f, Color = new Color4(0.04f, 0.04f, 0.05f, 0.92f) },
            new D2D.GradientStop { Position = 1.0f, Color = new Color4(0.20f, 0.20f, 0.22f, 0.28f) },
        };

        using var stopCollection = ctx.CreateGradientStopCollection(stops);
        using var fillBrush = ctx.CreateLinearGradientBrush(
            new D2D.LinearGradientBrushProperties
            {
                StartPoint = new Vector2(0f, 0f),
                EndPoint = new Vector2(0f, h),
            },
            stopCollection);
        ctx.FillRoundedRectangle(rounded, fillBrush);

        using var highlight = ctx.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.5f));
        ctx.DrawLine(new Vector2(radius, 0.75f), new Vector2(w - radius, 0.75f), highlight, 1.0f);
    }

    private void Present()
    {
        _swapChain!.Present(1, PresentFlags.None);
        _presentCount++;
        if (_presentCount == 1 || _presentCount % 120 == 0)
            Log($"frames presented: {_presentCount}.");
    }

    private ICompositionSurface CreateCompositionSurface(Compositor compositor)
    {
        var interop = compositor.As<ICompositorInterop>();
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
        _backdrop?.Dispose();
        _displacement?.Dispose();
        _displacementMap?.Dispose();
        _saturation?.Dispose();
        _blur?.Dispose();
        _cropBitmap?.Dispose();
        _clipLayer?.Dispose();
        _clipGeometry?.Dispose();
        _targetBitmap?.Dispose();
        _d2dContext?.Dispose();
        _d2dDevice?.Dispose();
        _swapChain?.Dispose();
        _dxgiFactory?.Dispose();
        _dxgiDevice?.Dispose();
        _d3dDevice?.Dispose();
    }
}
