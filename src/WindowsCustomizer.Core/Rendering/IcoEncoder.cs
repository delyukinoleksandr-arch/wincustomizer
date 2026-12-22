using System.Buffers.Binary;
using System.IO.Compression;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Spec-compliant multi-resolution Windows ICO encoder.
/// Writes 256x256 entries as lossless PNG (Vista+ standard) and smaller sizes
/// as 32-bit BGRA bottom-up DIBs with valid 1-bit AND masks for universal Explorer compatibility.
/// </summary>
public static class IcoEncoder
{
    public static readonly int[] StandardSizes = [256, 64, 48, 40, 32, 24, 20, 16];

    public static byte[] Encode(IReadOnlyList<RawImage> images)
    {
        if (images.Count == 0) throw new ArgumentException("At least one image is required.", nameof(images));

        var blobs = new List<byte[]>(images.Count);
        foreach (var img in images)
        {
            if (img.Width >= 256 || img.Height >= 256)
            {
                blobs.Add(EncodePng(img));
            }
            else
            {
                blobs.Add(EncodeDib32(img));
            }
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // ICONDIR
        bw.Write((ushort)0); // reserved
        bw.Write((ushort)1); // type = 1 (icon)
        bw.Write((ushort)images.Count);

        uint offset = (uint)(6 + images.Count * 16);
        for (int i = 0; i < images.Count; i++)
        {
            var img = images[i];
            byte w = img.Width >= 256 ? (byte)0 : (byte)img.Width;
            byte h = img.Height >= 256 ? (byte)0 : (byte)img.Height;
            bw.Write(w);
            bw.Write(h);
            bw.Write((byte)0);     // palette colors
            bw.Write((byte)0);     // reserved
            bw.Write((ushort)1);   // color planes
            bw.Write((ushort)32);  // bits per pixel
            bw.Write((uint)blobs[i].Length);
            bw.Write(offset);
            offset += (uint)blobs[i].Length;
        }

        foreach (var blob in blobs)
        {
            bw.Write(blob);
        }

        return ms.ToArray();
    }

    public static byte[] EncodePng(RawImage img)
    {
        using var ms = new MemoryStream();
        // PNG signature
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)img.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)img.Height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // RGBA
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WriteChunk(ms, "IHDR"u8, ihdr);

        // Build filtered scanlines (filter type 0 = None, convert BGRA -> RGBA)
        int stride = img.Width * 4;
        byte[] raw = new byte[img.Height * (1 + stride)];
        for (int y = 0; y < img.Height; y++)
        {
            int dstRow = y * (1 + stride);
            raw[dstRow] = 0; // filter byte
            int srcRow = y * stride;
            for (int x = 0; x < img.Width; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + 1 + x * 4;
                raw[di] = img.Bgra[si + 2];     // R
                raw[di + 1] = img.Bgra[si + 1]; // G
                raw[di + 2] = img.Bgra[si];     // B
                raw[di + 3] = img.Bgra[si + 3]; // A
            }
        }

        using var zStream = new MemoryStream();
        using (var zlib = new ZLibStream(zStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }
        WriteChunk(ms, "IDAT"u8, zStream.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static byte[] EncodeDib32(RawImage img)
    {
        int w = img.Width;
        int h = img.Height;
        int andRowStride = ((w + 31) / 32) * 4;
        int xorSize = w * h * 4;
        int andSize = andRowStride * h;

        using var ms = new MemoryStream(40 + xorSize + andSize);
        using var bw = new BinaryWriter(ms);

        // BITMAPINFOHEADER
        bw.Write((uint)40);         // biSize
        bw.Write(w);                // biWidth
        bw.Write(h * 2);            // biHeight (XOR + AND)
        bw.Write((ushort)1);        // biPlanes
        bw.Write((ushort)32);       // biBitCount
        bw.Write((uint)0);          // biCompression = BI_RGB
        bw.Write((uint)xorSize);    // biSizeImage
        bw.Write(0);                // biXPelsPerMeter
        bw.Write(0);                // biYPelsPerMeter
        bw.Write((uint)0);          // biClrUsed
        bw.Write((uint)0);          // biClrImportant

        // Bottom-up BGRA pixels
        int rowBytes = w * 4;
        for (int y = h - 1; y >= 0; y--)
        {
            bw.Write(img.Bgra, y * rowBytes, rowBytes);
        }

        // Bottom-up 1-bit AND mask (1 = transparent where alpha == 0)
        byte[] andRow = new byte[andRowStride];
        for (int y = h - 1; y >= 0; y--)
        {
            Array.Clear(andRow);
            int srcRow = y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                if (img.Bgra[srcRow + x * 4 + 3] == 0)
                {
                    andRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }
            }
            bw.Write(andRow);
        }

        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);

        uint crc = Crc32Update(0xFFFFFFFFu, type);
        crc = Crc32Update(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        stream.Write(crcBuf);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }
}

/// <summary>
/// Simple immutable non-premultiplied BGRA pixel buffer (matches WinUI WriteableBitmap / SoftwareBitmap).
/// </summary>
public sealed class RawImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Bgra { get; }

    public RawImage(int width, int height, byte[] bgra)
    {
        if (bgra.Length != width * height * 4)
            throw new ArgumentException($"Expected {width * height * 4} bytes, got {bgra.Length}.");
        Width = width;
        Height = height;
        Bgra = bgra;
    }
}
