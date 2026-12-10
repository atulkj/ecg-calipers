using static EcgCalipers.App.NativeMethods;

namespace EcgCalipers.App;

/// <summary>
/// Grabs the pixels of a screen rectangle (physical pixels) into memory as BGRA.
/// Nothing is written to disk; the buffer is dropped once the grid has been measured.
/// </summary>
internal static class ScreenCapture
{
    public sealed record Frame(byte[] Bgra, int Width, int Height)
    {
        public int Stride => Width * 4;
    }

    /// <param name="reuse">A buffer from an earlier capture to reuse if it is the right size (avoids
    /// allocating tens of MB on every zoom check).</param>
    public static Frame? Capture(int x, int y, int width, int height, byte[]? reuse = null)
    {
        if (width <= 0 || height <= 0) return null;
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = IntPtr.Zero, bmp = IntPtr.Zero;
        try
        {
            mem = CreateCompatibleDC(screen);
            bmp = CreateCompatibleBitmap(screen, width, height);
            IntPtr old = SelectObject(mem, bmp);
            // CAPTUREBLT includes layered windows (some viewers use them). Our own window is kept out of
            // the capture with SetWindowDisplayAffinity (see OverlayWindow). Safe to call off the UI thread.
            bool ok = BitBlt(mem, 0, 0, width, height, screen, x, y, SRCCOPY | CAPTUREBLT);
            SelectObject(mem, old);
            if (!ok) return null;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = 40,
                    biWidth = width,
                    biHeight = -height, // top-down rows
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,  // BI_RGB
                },
            };
            var buffer = reuse is not null && reuse.Length == width * height * 4 ? reuse : new byte[width * height * 4];
            int lines = GetDIBits(mem, bmp, 0, (uint)height, buffer, ref bmi, DIB_RGB_COLORS);
            return lines == height ? new Frame(buffer, width, height) : null;
        }
        finally
        {
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
