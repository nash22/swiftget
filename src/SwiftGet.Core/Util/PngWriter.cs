using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SwiftGet.Core.Util;

/// <summary>Writes a picture as a PNG file (the window test's screenshots), without a graphics library.</summary>
public static class PngWriter
{
    private static readonly uint[] Table = MakeTable();

    /// <param name="bgra">4 bytes per pixel: blue, green, red, unused; top row first.</param>
    public static byte[] Encode(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4) throw new ArgumentException("The picture's size does not match its data");
        using var data = new MemoryStream();
        using (var z = new ZLibStream(data, CompressionLevel.Optimal, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            row[0] = 1; // each byte is stored as the difference from the pixel to its left: smaller for windows
            for (int y = 0; y < height; y++)
            {
                byte pr = 0, pg = 0, pb = 0;
                for (int x = 0, i = y * width * 4, o = 1; x < width; x++, i += 4)
                {
                    byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                    row[o++] = (byte)(r - pr);
                    row[o++] = (byte)(g - pg);
                    row[o++] = (byte)(b - pb);
                    (pr, pg, pb) = (r, g, b);
                }
                z.Write(row);
            }
        }
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bits per channel
        header[9] = 2; // red, green, blue
        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", data.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>
    /// Everything inside the frame has one colour: the window was not drawn, or could not be copied.
    /// </summary>
    /// <param name="top">Height of the title bar, which may be there even when the window is empty.</param>
    public static bool IsBlank(byte[] bgra, int width, int height, int top)
    {
        const int edge = 4;
        int first = -1;
        for (int y = Math.Max(edge, top); y < height - edge; y++)
            for (int x = edge; x < width - edge; x++)
            {
                int i = (y * width + x) * 4, c = bgra[i] | bgra[i + 1] << 8 | bgra[i + 2] << 16;
                if (first < 0) first = c;
                else if (c != first) return false;
            }
        return true;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        s.Write(n);
        var name = Encoding.ASCII.GetBytes(type);
        s.Write(name);
        s.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(n, ~Crc(Crc(0xFFFFFFFF, name), data));
        s.Write(n);
    }

    private static uint Crc(uint c, byte[] data)
    {
        foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c;
    }

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
