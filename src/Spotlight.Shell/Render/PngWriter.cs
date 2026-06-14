using System.IO;
using System.IO.Compression;
using System.Text;

namespace Spotlight.Shell.Render;

/// <summary>
/// Minimal, dependency-free PNG encoder for a top-down RGBA8 buffer. We can't pull in
/// System.Drawing/WIC here, so this writes the three chunks a valid PNG needs (IHDR, a
/// single zlib-compressed IDAT, IEND) with CRC32s. Used to dump the glass composite as a
/// normal, shareable image (the overlay window is WDA_EXCLUDEFROMCAPTURE so the OS snipping
/// tools can't see it).
/// </summary>
internal static class PngWriter
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    /// <summary>Writes <paramref name="rgba"/> (length = width*height*4, row-major top-down) as a PNG.</summary>
    public static void WriteRgba(string path, byte[] rgba, int width, int height)
    {
        using var fs = File.Create(path);
        fs.Write(Signature, 0, Signature.Length);

        // IHDR: 8-bit, colour type 6 (RGBA), no interlace.
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, width);
        WriteBE(ihdr, 4, height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 6;   // colour type: truecolour + alpha
        ihdr[10] = 0;  // compression: deflate
        ihdr[11] = 0;  // filter: adaptive (we use filter 0 per row)
        ihdr[12] = 0;  // interlace: none
        WriteChunk(fs, "IHDR", ihdr);

        // Raw image data: each scanline prefixed with a filter byte (0 = none).
        int stride = width * 4;
        var raw = new byte[height * (1 + stride)];
        int o = 0;
        for (int y = 0; y < height; y++)
        {
            raw[o++] = 0; // filter: none
            System.Array.Copy(rgba, y * stride, raw, o, stride);
            o += stride;
        }

        // IDAT: a single zlib stream (ZLibStream emits the 0x78 header + deflate + Adler32).
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }
        WriteChunk(fs, "IDAT", compressed);

        WriteChunk(fs, "IEND", System.Array.Empty<byte>());
    }

    private static void WriteBE(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBE(len, 0, data.Length);
        s.Write(len, 0, 4);

        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes, 0, 4);
        if (data.Length > 0) s.Write(data, 0, data.Length);

        uint crc = Crc32(typeBytes, data);
        var crcb = new byte[4];
        WriteBE(crcb, 0, unchecked((int)crc));
        s.Write(crcb, 0, 4);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = ((c & 1) != 0) ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            t[n] = c;
        }
        return t;
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in type) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
