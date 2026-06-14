using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI.Composition;
using WinRT;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.D3DCompiler;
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

    // ---- Custom HLSL refraction pass (D3D11) ----------------------------------
    // The blurred backdrop is produced in D2D into _blurTex, then a fullscreen-triangle
    // pixel shader samples it (chromatic dispersion + edge lensing + specular) and writes
    // the swapchain backbuffer RTV directly. D2D no longer touches the backbuffer.
    private ID3D11DeviceContext? _d3dContext;
    private ID3D11Texture2D? _cropTex;           // pill-sized desktop crop (RT|SRV)
    private ID3D11Texture2D? _blurTex;           // blurred+saturated backdrop (RT|SRV)
    private D2D.ID2D1Bitmap1? _cropTarget;       // D2D target wrapping _cropTex (effect source)
    private D2D.ID2D1Bitmap1? _blurTarget;       // D2D target wrapping _blurTex (effect dest)
    private ID3D11ShaderResourceView? _blurSrv;  // SRV over _blurTex (t0), cached
    private ID3D11RenderTargetView? _backbufferRtv;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11Buffer? _paramsBuffer;
    private ID3D11SamplerState? _sampler;
    private bool _shaderReady;

    // Live-capture pipeline (cached across frames for performance).
    private BackdropSource? _backdrop;
    private D2DEffects.GaussianBlur? _blur;
    private D2DEffects.Saturation? _saturation;

    private bool _drawnOnce;
    private long _presentCount;

    // ---- Tunables (cbuffer Params; defaults per the Liquid Glass brief) -------
    public float RimWidth = 36f;
    public float DispStrength = 28f;
    public float ChromaSpread = 0.40f;
    public float SpecStrength = 0.45f;
    public float Sheen = 0.06f;
    public Vector2 LightDir = new(-0.6f, -0.8f);
    public Vector3 TintTop = new(0.04f, 0.04f, 0.05f);
    public float TintTopA = 0.30f;
    public Vector3 TintBottom = new(0.20f, 0.20f, 0.22f);
    public float TintBottomA = 0.05f;

    /// <summary>
    /// Mirrors the HLSL <c>cbuffer Params</c> exactly (16-byte register packing). Each
    /// comment marks a float4 (16-byte) boundary so the layout stays verifiable by eye.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RefractionParams
    {
        public Vector2 PillSize;   // row 0: .xy
        public float CornerRadius; // row 0: .z
        public float RimWidth;     // row 0: .w
        public float DispStrength; // row 1: .x
        public float ChromaSpread; // row 1: .y
        public float SpecStrength; // row 1: .z
        public float Sheen;        // row 1: .w
        public Vector2 LightDir;   // row 2: .xy
        public float _pad0;        // row 2: .z (LightDir is float2; pad to keep TintTop on its own float3 within row)
        public float _pad1;        // row 2: .w
        public Vector3 TintTop;    // row 3: .xyz
        public float TintTopA;     // row 3: .w
        public Vector3 TintBottom; // row 4: .xyz
        public float TintBottomA;  // row 4: .w
    }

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
        CreateD2DDevice();
        CreateBackbufferRtv();
        CreatePrivateTextures();
        CreateEffectGraph();
        TryCreateShaderPass();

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

        _d3dContext = _d3dDevice!.ImmediateContext;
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

    private void CreateD2DDevice()
    {
        _d2dDevice = D2D.D2D1.D2D1CreateDevice(_dxgiDevice!, null);
        _d2dContext = _d2dDevice.CreateDeviceContext(D2D.DeviceContextOptions.None);
        Log("Direct2D device + context created (no swapchain target; D2D renders into _blurTex only).");
    }

    /// <summary>
    /// The final composite is written by the custom pixel shader straight into the
    /// swapchain backbuffer's RTV — D2D no longer draws here.
    /// </summary>
    private void CreateBackbufferRtv()
    {
        using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _backbufferRtv = _d3dDevice!.CreateRenderTargetView(backBuffer);
        Log("Backbuffer ID3D11RenderTargetView created for the shader pass.");
    }

    /// <summary>
    /// Two private pill-sized textures, both RenderTarget|ShaderResource so D2D can draw
    /// into them and the shader can sample them: _cropTex (raw desktop crop) and _blurTex
    /// (the blurred/saturated backdrop the refraction shader samples at t0).
    /// </summary>
    private void CreatePrivateTextures()
    {
        var texDesc = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        _cropTex = _d3dDevice!.CreateTexture2D(texDesc);
        _blurTex = _d3dDevice!.CreateTexture2D(texDesc);

        // Cache the SRV over _blurTex (stable for the renderer's lifetime).
        _blurSrv = _d3dDevice!.CreateShaderResourceView(_blurTex);

        // Wrap both textures as D2D target bitmaps so the effect chain can read _cropTex
        // and write its output into _blurTex.
        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target,
        };
        using (var cropSurf = _cropTex.QueryInterface<IDXGISurface>())
            _cropTarget = _d2dContext!.CreateBitmapFromDxgiSurface(cropSurf, bmpProps);
        using (var blurSurf = _blurTex.QueryInterface<IDXGISurface>())
            _blurTarget = _d2dContext!.CreateBitmapFromDxgiSurface(blurSurf, bmpProps);

        Log($"_cropTex/_blurTex created {_width}x{_height} (RT|SRV, B8G8R8A8); blur SRV cached.");
    }

    private void CreateEffectGraph()
    {
        var ctx = _d2dContext!;

        _blur = new D2DEffects.GaussianBlur(ctx) { StandardDeviation = 2f };
        _saturation = new D2DEffects.Saturation(ctx) { Value = 1.5f };

        // chain: _cropTarget -> blur -> saturation -> (drawn into _blurTex)
        _blur.SetInput(0, _cropTarget, true);
        _saturation.SetInput(0, _blur.Output, true);

        Log("Effect graph built (blur σ=12, saturation 1.4; output -> _blurTex).");
    }

    /// <summary>
    /// Compiles the embedded HLSL (vs_5_0 + ps_5_0) at runtime and builds the shader,
    /// constant buffer, and linear-clamp sampler. On compile failure, logs the error blob
    /// and leaves <see cref="_shaderReady"/> false so <see cref="RenderFrame"/> stays on
    /// the legacy D2D composite path instead of crashing.
    /// </summary>
    private void TryCreateShaderPass()
    {
        try
        {
            Compiler.Compile(RefractionShader.Hlsl, "VS", "RefractionShader.hlsl", "vs_5_0",
                out Blob vsBlob, out Blob vsErr);
            if (vsBlob is null)
            {
                Log($"VS compile FAILED: {vsErr?.AsString()}");
                vsErr?.Dispose();
                return;
            }
            vsErr?.Dispose();

            Compiler.Compile(RefractionShader.Hlsl, "PS", "RefractionShader.hlsl", "ps_5_0",
                out Blob psBlob, out Blob psErr);
            if (psBlob is null)
            {
                Log($"PS compile FAILED: {psErr?.AsString()}");
                psErr?.Dispose();
                vsBlob.Dispose();
                return;
            }
            psErr?.Dispose();

            _vertexShader = _d3dDevice!.CreateVertexShader(vsBlob.AsBytes());
            _pixelShader = _d3dDevice!.CreatePixelShader(psBlob.AsBytes());
            vsBlob.Dispose();
            psBlob.Dispose();

            // Dynamic constant buffer, updated each frame (80 bytes -> multiple of 16).
            int cbSize = Marshal.SizeOf<RefractionParams>();
            _paramsBuffer = _d3dDevice!.CreateBuffer(new BufferDescription
            {
                ByteWidth = (uint)cbSize,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ConstantBuffer,
                CPUAccessFlags = CpuAccessFlags.Write,
            });

            _sampler = _d3dDevice!.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MinLOD = 0f,
                MaxLOD = float.MaxValue,
            });

            _shaderReady = true;
            Log($"HLSL refraction shaders compiled OK (vs_5_0/ps_5_0); cbuffer {cbSize}B, linear-clamp sampler ready.");
        }
        catch (Exception ex)
        {
            _shaderReady = false;
            Log($"Shader pass setup threw ({ex.Message}); falling back to legacy D2D composite.");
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
        // 1. Crop the pill region out of the full-monitor capture into _cropTex via a GPU
        //    copy. This guarantees _cropTex is SRV/RT-able regardless of the WGC frame's
        //    bind flags, and avoids wrapping the capture as a D2D bitmap.
        Box srcBox = ComputeSourceBox(capturedTexture);
        _d3dContext!.CopySubresourceRegion(_cropTex!, 0, 0, 0, 0, capturedTexture, 0, srcBox);

        // 2. Blur + saturation (D2D) from _cropTex -> _blurTex.
        var ctx = _d2dContext!;
        ctx.Target = _blurTarget;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));
        ctx.DrawImage(_saturation!.Output, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceCopy);
        ctx.EndDraw();
        ctx.Target = null;

        // 3. Custom refraction pass writes the swapchain backbuffer directly.
        if (_shaderReady)
            RunShaderPass();
        else
            DrawLegacyComposite(); // shader compile failed -> safe D2D fallback

        _drawnOnce = true;
    }

    /// <summary>
    /// Binds _blurTex (t0) + linear-clamp sampler (s0), updates the cbuffer, and draws a
    /// fullscreen triangle into the backbuffer RTV. The PS does displacement, chromatic
    /// dispersion, specular, and tint, writing premultiplied output for the composition
    /// surface.
    /// </summary>
    private void RunShaderPass()
    {
        var ctx = _d3dContext!;
        var rtv = _backbufferRtv!;
        var srv = _blurSrv!;

        UpdateParamsBuffer();

        ctx.OMSetRenderTargets(rtv);
        ctx.RSSetViewport(0f, 0f, _width, _height);

        ctx.VSSetShader(_vertexShader);
        ctx.PSSetShader(_pixelShader);
        ctx.PSSetShaderResource(0, srv);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetConstantBuffer(0, _paramsBuffer);

        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.Draw(3, 0);

        // Unbind the SRV so it is not still bound as input when D2D reuses _blurTex next
        // frame as a render target (avoids a read/write hazard warning).
        ID3D11ShaderResourceView? nullSrv = null;
        ctx.PSSetShaderResource(0, nullSrv!);
        ctx.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), null);
    }

    private void UpdateParamsBuffer()
    {
        var p = new RefractionParams
        {
            PillSize = new Vector2(_width, _height),
            CornerRadius = MathF.Min(40f, _height / 2f),
            RimWidth = RimWidth,
            DispStrength = DispStrength,
            ChromaSpread = ChromaSpread,
            SpecStrength = SpecStrength,
            Sheen = Sheen,
            LightDir = Vector2.Normalize(LightDir),
            TintTop = TintTop,
            TintTopA = TintTopA,
            TintBottom = TintBottom,
            TintBottomA = TintBottomA,
        };

        var mapped = _d3dContext!.Map(_paramsBuffer!, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        unsafe
        {
            *(RefractionParams*)mapped.DataPointer = p;
        }
        _d3dContext!.Unmap(_paramsBuffer!, 0);
    }

    /// <summary>
    /// The pill's source region inside the captured full-monitor texture, clamped to the
    /// texture so the GPU copy never reads out of bounds.
    /// </summary>
    private Box ComputeSourceBox(ID3D11Texture2D captured)
    {
        var desc = captured.Description;
        int monW = (int)desc.Width;
        int monH = (int)desc.Height;

        int left = 0, top = 0;
        if (Win32.GetWindowRect(_hwnd, out Win32.RECT wr))
        {
            IntPtr hmon = Win32.MonitorFromWindow(_hwnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
            int originX = 0, originY = 0;
            if (Win32.GetMonitorInfo(hmon, ref mi))
            {
                originX = mi.rcMonitor.Left;
                originY = mi.rcMonitor.Top;
            }
            left = wr.Left - originX;
            top = wr.Top - originY;
        }

        // Clamp so [left, left+_width) x [top, top+_height) stays inside the monitor texture.
        left = Math.Clamp(left, 0, Math.Max(0, monW - _width));
        top = Math.Clamp(top, 0, Math.Max(0, monH - _height));
        int right = Math.Min(monW, left + _width);
        int bottom = Math.Min(monH, top + _height);
        return new Box(left, top, 0, right, bottom, 1);
    }

    private void DrawStaticFallback()
    {
        // No live frame yet: clear _blurTex to the dark glass color so the shader (or the
        // legacy path) still produces a non-empty pill.
        var ctx = _d2dContext!;
        ctx.Target = _blurTarget;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0.06f, 0.06f, 0.07f, 1f));
        ctx.EndDraw();
        ctx.Target = null;

        if (_shaderReady)
            RunShaderPass();
        else
            DrawLegacyComposite();
    }

    /// <summary>
    /// Fallback composite used only when the HLSL shaders fail to compile: draws the
    /// blurred backdrop + a dark-top tint into the backbuffer via D2D (no chromatic
    /// dispersion / specular bead). Keeps the overlay functional rather than crashing.
    /// </summary>
    private void DrawLegacyComposite()
    {
        using var backBuffer = _swapChain!.GetBuffer<IDXGISurface>(0);
        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target | D2D.BitmapOptions.CannotDraw,
        };
        using var target = _d2dContext!.CreateBitmapFromDxgiSurface(backBuffer, bmpProps);

        var ctx = _d2dContext!;
        float w = _width, h = _height;
        float radius = MathF.Min(40f, h / 2f);
        var rounded = new D2D.RoundedRectangle(new Vortice.RawRectF(0f, 0f, w, h), radius, radius);
        using var clipGeo = ctx.Factory.CreateRoundedRectangleGeometry(rounded);
        using var clipLayer = ctx.CreateLayer(null);

        ctx.Target = target;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));
        ctx.PushLayer(new D2D.LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(0f, 0f, w, h),
            GeometricMask = clipGeo,
            MaskAntialiasMode = D2D.AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = D2D.LayerOptions1.None,
        }, clipLayer);

        ctx.DrawImage(_saturation!.Output, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceOver);

        var stops = new[]
        {
            new D2D.GradientStop { Position = 0.0f, Color = new Color4(TintTop.X, TintTop.Y, TintTop.Z, 0.92f) },
            new D2D.GradientStop { Position = 1.0f, Color = new Color4(TintBottom.X, TintBottom.Y, TintBottom.Z, 0.28f) },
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

        ctx.PopLayer();
        ctx.EndDraw();
        ctx.Target = null;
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
        _saturation?.Dispose();
        _blur?.Dispose();
        _sampler?.Dispose();
        _paramsBuffer?.Dispose();
        _pixelShader?.Dispose();
        _vertexShader?.Dispose();
        _backbufferRtv?.Dispose();
        _blurSrv?.Dispose();
        _cropTarget?.Dispose();
        _blurTarget?.Dispose();
        _cropTex?.Dispose();
        _blurTex?.Dispose();
        _d3dContext?.Dispose();
        _d2dContext?.Dispose();
        _d2dDevice?.Dispose();
        _swapChain?.Dispose();
        _dxgiFactory?.Dispose();
        _dxgiDevice?.Dispose();
        _d3dDevice?.Dispose();
    }
}
