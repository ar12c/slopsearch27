using System.Runtime.InteropServices;

using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

using Vortice.Direct3D11;
using Vortice.DXGI;

using Spotlight.Shell.Interop;

namespace Spotlight.Shell.Render;

/// <summary>
/// Live desktop capture via Windows.Graphics.Capture (WGC). Captures the monitor the
/// overlay window sits on, using the SAME shared D3D11 device that the Direct2D glass
/// context draws with, so captured textures are directly usable as D2D bitmap inputs
/// (no cross-device copy).
///
/// Polling model (single-threaded, no FrameArrived event): the owner calls
/// <see cref="TryGetLatestTexture"/> from the compositor UI thread's WM_TIMER tick.
/// </summary>
internal sealed class BackdropSource : IDisposable
{
    // WinRT IID of Windows.Graphics.Capture.GraphicsCaptureItem.
    private static readonly Guid IID_GraphicsCaptureItem =
        new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private readonly IntPtr _hwnd;
    private readonly IDXGIDevice _dxgiDevice;

    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;

    private bool _supported;
    private long _frameCount;

    public bool Supported => _supported;

    public BackdropSource(IDXGIDevice dxgiDevice, IntPtr hwnd)
    {
        _dxgiDevice = dxgiDevice;
        _hwnd = hwnd;
    }

    /// <summary>
    /// Starts capturing the monitor the window is on. Safe to call once. If WGC is not
    /// supported on this OS build, logs and leaves <see cref="Supported"/> false so the
    /// renderer falls back to the static gradient.
    /// </summary>
    public void Start()
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            Log("GraphicsCaptureSession.IsSupported() == false; live capture disabled (static fallback).");
            _supported = false;
            return;
        }

        // 1. Wrap the shared DXGI device as a WinRT IDirect3DDevice.
        int hr = Win32.CreateDirect3D11DeviceFromDXGIDevice(_dxgiDevice.NativePointer, out IntPtr inspectable);
        if (hr < 0)
            throw new COMException("CreateDirect3D11DeviceFromDXGIDevice failed", hr);
        _winrtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(inspectable);
        Marshal.Release(inspectable);
        Log("Wrapped shared DXGI device as WinRT IDirect3DDevice.");

        // 2. Build a GraphicsCaptureItem for the monitor under the window.
        IntPtr hmon = Win32.MonitorFromWindow(_hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        Guid iid = IID_GraphicsCaptureItem;
        factory.CreateForMonitor(hmon, in iid, out IntPtr itemPtr);
        _item = MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);
        _poolSize = _item.Size;
        Log($"GraphicsCaptureItem for monitor 0x{hmon:X} created, size {_poolSize.Width}x{_poolSize.Height}.");

        // 3. Frame pool (NON free-threaded — we poll on the UI thread) + session.
        _framePool = Direct3D11CaptureFramePool.Create(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _poolSize);

        _session = _framePool.CreateCaptureSession(_item);

        // Best-effort cosmetic option (throws on older builds → ignore).
        try { _session.IsCursorCaptureEnabled = false; } catch { /* older build */ }

        _session.StartCapture();
        _supported = true;
        Log("Capture session started (B8G8R8A8, 2 buffers, polled).");
    }

    /// <summary>
    /// Pulls the most recent captured frame, if one is queued. Returns the full-monitor
    /// texture as a Vortice <see cref="ID3D11Texture2D"/> (caller disposes it). Returns
    /// false when no new frame is available yet or capture is unsupported.
    /// </summary>
    public bool TryGetLatestTexture(out ID3D11Texture2D? texture, out int width, out int height)
    {
        texture = null;
        width = 0;
        height = 0;

        if (!_supported || _framePool is null)
            return false;

        using Direct3D11CaptureFrame? frame = _framePool.TryGetNextFrame();
        if (frame is null)
            return false;

        SizeInt32 contentSize = frame.ContentSize;

        // Handle resolution / DPI changes: recreate the pool to match.
        if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
        {
            Log($"ContentSize changed {_poolSize.Width}x{_poolSize.Height} -> {contentSize.Width}x{contentSize.Height}; recreating frame pool.");
            _poolSize = contentSize;
            _framePool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        }

        // Unwrap the WinRT IDirect3DSurface to a native ID3D11Texture2D.
        var access = frame.Surface.As<Spotlight.Shell.Interop.IDirect3DDxgiInterfaceAccess>();
        Guid texIid = typeof(ID3D11Texture2D).GUID;
        access.GetInterface(in texIid, out IntPtr texPtr);
        texture = new ID3D11Texture2D(texPtr);

        width = contentSize.Width;
        height = contentSize.Height;

        if (_frameCount == 0)
            Log($"captured frame {width}x{height} (first).");
        else if (_frameCount % 120 == 0)
            Log($"captured frames: {_frameCount}.");
        _frameCount++;

        return true;
    }

    private static void Log(string m) => Console.WriteLine($"[BackdropSource] {m}");

    public void Dispose()
    {
        try { _session?.Dispose(); } catch { /* ignore */ }
        try { _framePool?.Dispose(); } catch { /* ignore */ }
        _session = null;
        _framePool = null;
        _item = null;
        _winrtDevice?.Dispose();
        _winrtDevice = null;
    }
}
