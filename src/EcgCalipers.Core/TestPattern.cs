namespace EcgCalipers.Core;

/// <summary>How a synthetic ECG grid looks. Colours are (r, g, b).</summary>
public sealed record GridSpec(
    (byte r, byte g, byte b) Paper,
    (byte r, byte g, byte b) Heavy,
    (byte r, byte g, byte b) Fine,
    double HeavyWidth = 1.2,
    double FineWidth = 0.8,
    bool FineVisible = true,
    bool FineDotted = false,   // MUSE-style: fine grid drawn as dots at the 1 mm intersections
    int Blur = 0,
    int Noise = 0)
{
    public static GridSpec Pink => new((255, 255, 255), (255, 173, 173), (245, 222, 214));
    public static GridSpec Green => new((255, 255, 255), (60, 170, 80), (190, 230, 195));
    public static GridSpec Grey => new((255, 255, 255), (150, 150, 150), (210, 210, 210));
    public static GridSpec DarkGreen => new((10, 10, 10), (0, 150, 60), (0, 70, 30));
    /// <summary>Like MUSE on screen: light grey solid heavy lines, darker grey dots for the fine grid.</summary>
    public static GridSpec MuseDotted => new((255, 255, 255), (185, 185, 185), (110, 110, 110), HeavyWidth: 1.0, FineWidth: 1.0, FineDotted: true);
}

/// <summary>
/// Renders an anti-aliased synthetic ECG grid with fractional spacing plus a black ECG-like trace, as BGRA.
/// Used by the unit tests and by the app's --selftest mode.
/// </summary>
public static class TestPattern
{
    public static byte[] Render(int w, int h, double box, double phx, double phy, GridSpec s, Random rng, bool trace = true)
    {
        var (heavyX, fineX) = Coverage(w, box, phx, s);
        var (heavyY, fineY) = Coverage(h, box, phy, s);
        var img = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double fine = !s.FineVisible ? 0
                    : s.FineDotted ? fineX[x] * fineY[y]
                    : Math.Max(fineX[x], fineY[y]);
                double heavy = Math.Max(heavyX[x], heavyY[y]);
                double r = Mix(Mix(s.Paper.r, s.Fine.r, fine), s.Heavy.r, heavy);
                double g = Mix(Mix(s.Paper.g, s.Fine.g, fine), s.Heavy.g, heavy);
                double b = Mix(Mix(s.Paper.b, s.Fine.b, fine), s.Heavy.b, heavy);
                int i = (y * w + x) * 4;
                img[i] = (byte)Math.Round(b);
                img[i + 1] = (byte)Math.Round(g);
                img[i + 2] = (byte)Math.Round(r);
                img[i + 3] = 255;
            }

        if (trace) DrawTrace(img, w, h, box);
        if (s.Blur > 0) img = BoxBlur(img, w, h, s.Blur);
        if (s.Noise > 0)
            for (int i = 0; i < img.Length; i++)
                if (i % 4 != 3) img[i] = (byte)Math.Clamp(img[i] + rng.Next(-s.Noise, s.Noise + 1), 0, 255);
        return img;
    }

    /// <summary>Per-pixel coverage (0..1) of heavy and fine lines along one axis, by area.</summary>
    private static (double[] heavy, double[] fine) Coverage(int len, double box, double phase, GridSpec s)
    {
        var heavy = new double[len];
        var fine = new double[len];
        double small = box / 5;
        for (int k = (int)Math.Floor(-phase / small) - 1; k * small + phase < len + 2; k++)
        {
            double c = phase + k * small;
            bool isHeavy = ((k % 5) + 5) % 5 == 0;
            double half = (isHeavy ? s.HeavyWidth : s.FineWidth) / 2;
            var target = isHeavy ? heavy : fine;
            for (int x = (int)Math.Floor(c - half); x <= (int)Math.Ceiling(c + half); x++)
            {
                if (x < 0 || x >= len) continue;
                double cov = Math.Max(0, Math.Min(x + 1, c + half) - Math.Max(x, c - half));
                target[x] = Math.Min(1, target[x] + cov);
            }
        }
        return (heavy, fine);
    }

    /// <summary>Three rows of baseline with a QRS spike and T wave every 800 ms (25 mm/s).</summary>
    private static void DrawTrace(byte[] img, int w, int h, double box)
    {
        double pxPerMs = box / 200;
        for (int row = 1; row <= 3; row++)
        {
            double baseY = h * row / 4.0;
            int prevY = (int)baseY;
            for (int x = 0; x < w; x++)
            {
                double tms = x / pxPerMs % 800;
                double v = tms < 40 ? Math.Sin(tms / 40 * Math.PI) * 2.2 * box
                         : tms > 250 && tms < 400 ? Math.Sin((tms - 250) / 150 * Math.PI) * 0.4 * box : 0;
                int yy = (int)(baseY - v);
                for (int y = Math.Min(prevY, yy); y <= Math.Max(prevY, yy); y++)
                    if (y >= 0 && y < h) { int i = (y * w + x) * 4; img[i] = img[i + 1] = img[i + 2] = 0; }
                prevY = yy;
            }
        }
    }

    private static double Mix(double a, double b, double t) => a + (b - a) * Math.Clamp(t, 0, 1);

    private static byte[] BoxBlur(byte[] src, int w, int h, int r)
    {
        var dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0, cnt = 0;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                            sum += src[(yy * w + xx) * 4 + c]; cnt++;
                        }
                    dst[(y * w + x) * 4 + c] = (byte)(sum / cnt);
                }
        return dst;
    }
}
