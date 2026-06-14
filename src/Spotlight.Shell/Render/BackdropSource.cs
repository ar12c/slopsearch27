using System.Diagnostics;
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
/// Low-latency model (FREE-THREADED pool + <see cref="Direct3D11CaptureFramePool.FrameArrived"/>):
/// the capture engine raises FrameArrived on its own worker thread the instant a frame is
/// produced. We immediately drain to the newest frame and stash it, so the most recent
/// desktop content is ALWAYS ready before the render tick asks for it — the refraction is not
/// gated by, or phase-drifting against, the vsync render cadence (which a polled pool causes).
/// The render thread pulls the stashed frame via <see cref="TryGetLatestTexture"/>.
///
/// Because the shared device is written by the WGC capture engine on its worker thread while
/// the renderer reads it on the UI thread, the owner MUST enable D3D11 multithread protection
/// (ID3D11Multithread.SetMultithreadProtected) on the immediate context.
/// </summary>
internal sealed class BackdropSource : IDisposable
{
    // WinRT IID of Windows.Graphics.Capture.GraphicsCaptureItem.
    private static readonly Guid IID_GraphicsCaptureItem =
        new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    // Buffer count for the free-threaded pool. We may hold up to two frames at once — the
    // newest stashed (_latest) plus the previously-consumed one awaiting disposal (_inFlight,
    // kept one tick so the GPU copy out of it has certainly finished before its buffer is
    // recycled) — so the pool needs at least 3 to always have a free buffer to capture into.
    private const int BufferCount = 3;

    private readonly IntPtr _hwnd;
    private readonly IDXGIDevice _dxgiDevice;

    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;

    // FrameArrived (capture thread) and TryGetLatestTexture (render thread) both touch these.
    private readonly object _gate = new();
    private Direct3D11CaptureFrame? _latest;     // newest frame, not yet consumed
    private Direct3D11CaptureFrame? _inFlight;    // previously-consumed frame, freed next consume
    private bool _hasNew;
    private bool _disposed;

    private bool _supported;
    private bool _paused;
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

        // 3. FREE-THREADED frame pool: FrameArrived fires on a WGC worker thread the moment a
        //    frame is captured (no dependence on the UI thread's dispatcher/vsync cadence), so
        //    we always have the freshest desktop content stashed for the next render tick.
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            BufferCount,
            _poolSize);
        _framePool.FrameArrived += OnFrameArrived;

        _session = _framePool.CreateCaptureSession(_item);

        // Best-effort cosmetic option (throws on older builds → ignore).
        try { _session.IsCursorCaptureEnabled = false; } catch { /* older build */ }

        // Remove the yellow WGC capture indicator border (Win11+). Requires borderless
        // capture access; best-effort so older builds just keep the border.
        try
        {
            var status = GraphicsCaptureAccess
                .RequestAccessAsync(GraphicsCaptureAccessKind.Borderless)
                .GetAwaiter().GetResult();
            _session.IsBorderRequired = false;
            Log($"Borderless capture requested (access={status}); IsBorderRequired=false set.");
        }
        catch (Exception ex)
        {
            Log($"Could not disable capture border ({ex.Message}); yellow border may remain.");
        }

        _session.StartCapture();
        _supported = true;
        Log($"Capture session started (B8G8R8A8, {BufferCount} buffers, free-threaded + FrameArrived).");
    }

    /// <summary>
    /// Pauses live capture while the overlay is hidden (battery). Disposes the capture session
    /// so the engine stops producing frames; the frame pool, item, and WinRT device are kept so
    /// <see cref="Resume"/> can re-create the session cheaply. The cached frame in the renderer
    /// stays valid for the next summon. No-op if unsupported or already paused.
    /// </summary>
    public void Pause()
    {
        if (!_supported || _paused)
            return;
        // Unsubscribe before disposing the session (mirrors Dispose) so no FrameArrived fires
        // against a torn-down session while paused. Resume re-subscribes.
        if (_framePool is not null)
            _framePool.FrameArrived -= OnFrameArrived;
        try { _session?.Dispose(); } catch { /* ignore */ }
        _session = null;
        // Drop any stashed frame so we don't hand the renderer a stale buffer on resume.
        lock (_gate)
        {
            _latest?.Dispose();
            _latest = null;
            _inFlight?.Dispose();
            _inFlight = null;
            _hasNew = false;
        }
        _paused = true;
        Log("Capture paused (session released; overlay hidden).");
    }

    /// <summary>
    /// Resumes live capture on re-summon by re-creating the capture session against the kept
    /// frame pool/item and starting it. No-op if unsupported or not paused.
    /// </summary>
    public void Resume()
    {
        if (!_supported || !_paused)
            return;
        if (_framePool is null || _item is null)
        {
            Log("Resume skipped: frame pool/item unavailable.");
            return;
        }
        // Re-subscribe (Pause unsubscribed) before re-creating the session.
        _framePool.FrameArrived += OnFrameArrived;
        try
        {
            _session = _framePool.CreateCaptureSession(_item);
            try { _session.IsCursorCaptureEnabled = false; } catch { /* older build */ }
            try { _session.IsBorderRequired = false; } catch { /* older build / no access */ }
            _session.StartCapture();
            _paused = false;
            Log("Capture resumed (session re-created; overlay summoned).");
        }
        catch (Exception ex)
        {
            // A WGC failure here would otherwise propagate across the native WndProc callback
            // boundary (Alt+Space -> Summon -> ResumeCapture) and crash the process. Disable
            // further capture (static fallback) and keep state consistent.
            Log($"Resume failed ({ex.Message}); disabling live capture (static fallback).");
            _framePool.FrameArrived -= OnFrameArrived;
            try { _session?.Dispose(); } catch { /* ignore */ }
            _session = null;
            _supported = false;
            _paused = false;
        }
    }

    /// <summary>
    /// FrameArrived handler — runs on a WGC worker thread. Drains the pool to the NEWEST frame
    /// produced since the last event and stashes it so the render thread always picks up the
    /// freshest content. Recreates the pool on a resolution/DPI change.
    /// </summary>
    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        // Drain to the newest frame (the engine may have coalesced several since last event).
        Direct3D11CaptureFrame? newest = null;
        while (sender.TryGetNextFrame() is { } next)
        {
            newest?.Dispose();
            newest = next;
        }
        if (newest is null)
            return;

        SizeInt32 size = newest.ContentSize;
        bool recreate = false;

        lock (_gate)
        {
            if (_disposed)
            {
                newest.Dispose();
                return;
            }
            // Replace the stashed newest. The previous _latest, if never consumed, is dropped
            // here (its buffer returns to the pool); the render thread only ever holds an
            // independently AddRef'd texture, never the frame, so this is safe.
            _latest?.Dispose();
            _latest = newest;
            _hasNew = true;

            if (size.Width != _poolSize.Width || size.Height != _poolSize.Height)
            {
                _poolSize = size;
                recreate = true;
            }
        }

        if (recreate)
        {
            Log($"ContentSize changed -> {size.Width}x{size.Height}; recreating frame pool.");
            _framePool!.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, BufferCount, _poolSize);
        }
    }

    /// <summary>
    /// Pulls the most recent captured frame, if a new one has arrived since the last call.
    /// Returns the full-monitor texture as a Vortice <see cref="ID3D11Texture2D"/> (caller
    /// disposes it). Returns false when no new frame is available yet or capture is unsupported.
    /// </summary>
    public bool TryGetLatestTexture(out ID3D11Texture2D? texture, out int width, out int height)
    {
        texture = null;
        width = 0;
        height = 0;

        if (!_supported)
            return false;

        Direct3D11CaptureFrame frame;
        lock (_gate)
        {
            // Free the frame consumed on the PREVIOUS call now: a full tick has elapsed, so the
            // GPU copy out of its texture has certainly completed and its buffer can be recycled.
            _inFlight?.Dispose();
            _inFlight = null;

            if (!_hasNew || _latest is null)
                return false;

            frame = _latest;
            _latest = null;
            _hasNew = false;
            _inFlight = frame;   // keep it alive until the next consume (buffer reuse safety)

            // Unwrap the WinRT IDirect3DSurface to a native ID3D11Texture2D while still holding
            // the gate, so the frame can't be disposed mid-unwrap. This AddRef's a fresh COM
            // wrapper; the texture stays valid even after the frame is later disposed.
            var access = frame.Surface.As<Spotlight.Shell.Interop.IDirect3DDxgiInterfaceAccess>();
            Guid texIid = typeof(ID3D11Texture2D).GUID;
            access.GetInterface(in texIid, out IntPtr texPtr);
            texture = new ID3D11Texture2D(texPtr);

            SizeInt32 cs = frame.ContentSize;
            width = cs.Width;
            height = cs.Height;
        }

        if (_frameCount == 0)
            Log($"captured frame {width}x{height} (first).");
        else if (_frameCount % 60 == 0)
        {
            // Latency probe: SystemRelativeTime is QPC-based, comparable to Stopwatch's QPC.
            // "age" = how old the consumed frame is when we pick it up = upstream capture latency.
            double nowSec = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            double ageMs = (nowSec - frame.SystemRelativeTime.TotalSeconds) * 1000.0;
            Log($"frame #{_frameCount}: capture age {ageMs:F1}ms.");
        }
        _frameCount++;

        return true;
    }

    private static void Log(string m) => Console.WriteLine($"[BackdropSource] {m}");

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _latest?.Dispose();
            _latest = null;
            _inFlight?.Dispose();
            _inFlight = null;
        }
        if (_framePool is not null)
            _framePool.FrameArrived -= OnFrameArrived;
        try { _session?.Dispose(); } catch { /* ignore */ }
        try { _framePool?.Dispose(); } catch { /* ignore */ }
        _session = null;
        _framePool = null;
        _item = null;
        _winrtDevice?.Dispose();
        _winrtDevice = null;
    }
}
