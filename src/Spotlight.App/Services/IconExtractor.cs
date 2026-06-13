using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Spotlight.App.Abstractions;
using Spotlight.Core.Models;

namespace Spotlight.App.Services;

/// <summary>
/// Extracts an icon for an <see cref="AppEntry"/> and returns it as a 32bpp BGRA
/// BMP byte[] (the UI decodes via BitmapImage/SoftwareBitmap). Uses the Win32
/// <c>IShellItemImageFactory::GetImage</c> path which works for file paths
/// (.lnk/.exe) and shell parsing names (e.g. shell:AppsFolder\{AUMID}).
/// Results are cached in-memory by IconRef+size. Never throws — returns null.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class IconExtractor : IIconExtractor
{
    private readonly ConcurrentDictionary<string, byte[]?> _cache = new();

    public Task<byte[]?> GetIconAsync(AppEntry app, int sizePx, CancellationToken cancellationToken = default)
    {
        // Prefer the explicit IconRef; fall back to the launch target.
        string? source = !string.IsNullOrWhiteSpace(app?.IconRef)
            ? app!.IconRef
            : app?.LaunchTarget;

        if (string.IsNullOrWhiteSpace(source) || sizePx <= 0)
            return Task.FromResult<byte[]?>(null);

        string cacheKey = source + "|" + sizePx;
        if (_cache.TryGetValue(cacheKey, out byte[]? cached))
            return Task.FromResult(cached);

        return Task.Run(() =>
        {
            byte[]? result;
            try
            {
                result = ExtractBmp(source, sizePx, cancellationToken);
            }
            catch
            {
                result = null;
            }

            _cache[cacheKey] = result;
            return result;
        }, cancellationToken);
    }

    private static byte[]? ExtractBmp(string parsingName, int sizePx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IntPtr hBitmap = IntPtr.Zero;
        object? factoryObj = null;
        try
        {
            // SHCreateItemFromParsingName resolves both file paths and shell:
            // parsing names into an IShellItem exposing IShellItemImageFactory.
            Guid iidImageFactory = typeof(IShellItemImageFactory).GUID;
            int hr = SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iidImageFactory, out factoryObj);
            if (hr != 0 || factoryObj is not IShellItemImageFactory factory)
                return null;

            var size = new SIZE { cx = sizePx, cy = sizePx };
            // BIGGERSIZEOK lets the shell return a larger source we can downscale;
            // RESIZETOFIT asks for the requested dimensions.
            const uint SIIGBF_RESIZETOFIT = 0x0;
            const uint SIIGBF_BIGGERSIZEOK = 0x1;
            hr = factory.GetImage(size, SIIGBF_RESIZETOFIT | SIIGBF_BIGGERSIZEOK, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
                return null;

            ct.ThrowIfCancellationRequested();
            return HBitmapToBmpBytes(hBitmap);
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (factoryObj is not null && Marshal.IsComObject(factoryObj))
                Marshal.ReleaseComObject(factoryObj);
        }
    }

    /// <summary>
    /// Read the HBITMAP's dimensions, pull its pixels as top-down 32bpp BGRA via
    /// GetDIBits, then hand-encode a BMP (file header + V3 info header + pixels).
    /// </summary>
    private static byte[]? HBitmapToBmpBytes(IntPtr hBitmap)
    {
        // Query bitmap dimensions.
        var bm = new BITMAP();
        int got = GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), ref bm);
        if (got == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
            return null;

        int width = bm.bmWidth;
        int height = bm.bmHeight;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return null;

        try
        {
            // Request a top-down (negative height), 32bpp, uncompressed DIB.
            var bi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // negative => top-down rows
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                },
            };

            int stride = width * 4;
            int pixelBytes = stride * height;
            byte[] pixels = new byte[pixelBytes];

            int scanLines = GetDIBits(screenDc, hBitmap, 0, (uint)height, pixels, ref bi, 0 /*DIB_RGB_COLORS*/);
            if (scanLines == 0)
                return null;

            return EncodeBmp(width, height, pixels);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// Encode a 32bpp BGRA top-down pixel buffer into a standard BMP. BMP pixel
    /// rows are stored bottom-up, so we flip while writing. We emit a 40-byte
    /// BITMAPINFOHEADER with BI_RGB; alpha bytes are preserved in the buffer
    /// (most decoders, including WIC/SoftwareBitmap, read the 4th byte as alpha).
    /// </summary>
    private static byte[] EncodeBmp(int width, int height, byte[] bgraTopDown)
    {
        const int fileHeaderSize = 14;
        const int infoHeaderSize = 40;
        int stride = width * 4;
        int pixelDataSize = stride * height;
        int offsetToPixels = fileHeaderSize + infoHeaderSize;
        int fileSize = offsetToPixels + pixelDataSize;

        byte[] bmp = new byte[fileSize];
        int p = 0;

        // --- BITMAPFILEHEADER (14 bytes) ---
        bmp[p++] = (byte)'B';
        bmp[p++] = (byte)'M';
        WriteInt32(bmp, ref p, fileSize);   // bfSize
        WriteInt16(bmp, ref p, 0);          // bfReserved1
        WriteInt16(bmp, ref p, 0);          // bfReserved2
        WriteInt32(bmp, ref p, offsetToPixels); // bfOffBits

        // --- BITMAPINFOHEADER (40 bytes) ---
        WriteInt32(bmp, ref p, infoHeaderSize); // biSize
        WriteInt32(bmp, ref p, width);          // biWidth
        WriteInt32(bmp, ref p, height);         // biHeight (positive => bottom-up)
        WriteInt16(bmp, ref p, 1);              // biPlanes
        WriteInt16(bmp, ref p, 32);             // biBitCount
        WriteInt32(bmp, ref p, 0);              // biCompression = BI_RGB
        WriteInt32(bmp, ref p, pixelDataSize);  // biSizeImage
        WriteInt32(bmp, ref p, 2835);           // biXPelsPerMeter (~72 DPI)
        WriteInt32(bmp, ref p, 2835);           // biYPelsPerMeter
        WriteInt32(bmp, ref p, 0);              // biClrUsed
        WriteInt32(bmp, ref p, 0);              // biClrImportant

        // --- Pixel data: flip top-down source into bottom-up BMP order. ---
        for (int row = 0; row < height; row++)
        {
            int srcRow = (height - 1 - row) * stride;
            Buffer.BlockCopy(bgraTopDown, srcRow, bmp, offsetToPixels + row * stride, stride);
        }

        return bmp;
    }

    private static void WriteInt32(byte[] buffer, ref int pos, int value)
    {
        buffer[pos++] = (byte)(value & 0xFF);
        buffer[pos++] = (byte)((value >> 8) & 0xFF);
        buffer[pos++] = (byte)((value >> 16) & 0xFF);
        buffer[pos++] = (byte)((value >> 24) & 0xFF);
    }

    private static void WriteInt16(byte[] buffer, ref int pos, int value)
    {
        buffer[pos++] = (byte)(value & 0xFF);
        buffer[pos++] = (byte)((value >> 8) & 0xFF);
    }

    // ----- COM interop: IShellItemImageFactory -----

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        // HRESULT GetImage(SIZE size, int flags, out HBITMAP phbm)
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    // ----- GDI structs -----

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    // bmiColors is unused for 32bpp BI_RGB; a single placeholder entry keeps the
    // struct blittable for the GetDIBits marshaler.
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public int bmiColors;
    }

    // ----- P/Invoke -----

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object ppv);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, ref BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        byte[] lpvBits,
        ref BITMAPINFO lpbi,
        uint uUsage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
