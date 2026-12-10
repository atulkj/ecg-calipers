using System.IO.Compression;

namespace EcgCalipers.Core;

/// <summary>
/// Minimal PNG decoder (8-bit grey, grey+alpha, RGB, RGBA, palette; non-interlaced) to BGRA.
/// Used by the test bench so screenshots can be checked without any image library.
/// </summary>
public static class PngReader
{
    public sealed record Image(byte[] Bgra, int Width, int Height)
    {
        public int Stride => Width * 4;
    }

    public static Image Load(string path) => Decode(File.ReadAllBytes(path));

    public static Image Decode(byte[] data)
    {
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(sig))
            throw new InvalidDataException("Not a PNG file.");

        int width = 0, height = 0, bitDepth = 0, colourType = 0, interlace = 0;
        byte[]? palette = null, trns = null;
        using var idat = new MemoryStream();
        int pos = 8;
        while (pos + 8 <= data.Length)
        {
            int len = ReadInt(data, pos);
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            int body = pos + 8;
            switch (type)
            {
                case "IHDR":
                    width = ReadInt(data, body);
                    height = ReadInt(data, body + 4);
                    bitDepth = data[body + 8];
                    colourType = data[body + 9];
                    interlace = data[body + 12];
                    break;
                case "PLTE": palette = data.AsSpan(body, len).ToArray(); break;
                case "tRNS": trns = data.AsSpan(body, len).ToArray(); break;
                case "IDAT": idat.Write(data, body, len); break;
            }
            if (type == "IEND") break;
            pos = body + len + 4; // skip CRC
        }

        if (bitDepth != 8) throw new NotSupportedException($"PNG bit depth {bitDepth} not supported (use 8-bit).");
        if (interlace != 0) throw new NotSupportedException("Interlaced PNG not supported.");
        int channels = colourType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new NotSupportedException($"PNG colour type {colourType}.") };

        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var src = raw.GetBuffer();

        int rowBytes = width * channels;
        var cur = new byte[rowBytes];
        var prev = new byte[rowBytes];
        var bgra = new byte[width * height * 4];
        int sp = 0;
        for (int y = 0; y < height; y++)
        {
            int filter = src[sp++];
            for (int i = 0; i < rowBytes; i++)
            {
                int x = src[sp++];
                int a = i >= channels ? cur[i - channels] : 0;
                int b = prev[i];
                int c = i >= channels ? prev[i - channels] : 0;
                int v = filter switch
                {
                    0 => x,
                    1 => x + a,
                    2 => x + b,
                    3 => x + ((a + b) >> 1),
                    4 => x + Paeth(a, b, c),
                    _ => throw new InvalidDataException($"Bad PNG filter {filter}."),
                };
                cur[i] = (byte)v;
            }
            int o = y * width * 4;
            for (int x = 0; x < width; x++, o += 4)
            {
                byte r, g, bl, al = 255;
                switch (colourType)
                {
                    case 0: r = g = bl = cur[x]; break;
                    case 4: r = g = bl = cur[x * 2]; al = cur[x * 2 + 1]; break;
                    case 2: r = cur[x * 3]; g = cur[x * 3 + 1]; bl = cur[x * 3 + 2]; break;
                    case 6: r = cur[x * 4]; g = cur[x * 4 + 1]; bl = cur[x * 4 + 2]; al = cur[x * 4 + 3]; break;
                    default:
                        int idx = cur[x];
                        r = palette![idx * 3]; g = palette[idx * 3 + 1]; bl = palette[idx * 3 + 2];
                        if (trns != null && idx < trns.Length) al = trns[idx];
                        break;
                }
                // Composite onto white so transparent areas look like paper.
                if (al != 255)
                {
                    r = (byte)((r * al + 255 * (255 - al)) / 255);
                    g = (byte)((g * al + 255 * (255 - al)) / 255);
                    bl = (byte)((bl * al + 255 * (255 - al)) / 255);
                }
                bgra[o] = bl; bgra[o + 1] = g; bgra[o + 2] = r; bgra[o + 3] = 255;
            }
            (cur, prev) = (prev, cur);
        }
        return new Image(bgra, width, height);
    }

    private static int ReadInt(byte[] d, int p) => (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
