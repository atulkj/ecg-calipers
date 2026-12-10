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

    public static Frame? Capture(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = IntPtr.Zero, bmp = IntPtr.Zero;
        try
        {
            mem = CreateCompatibleDC(screen);
            bmp = CreateCompatibleBitmap(screen, width, height);
            IntPtr old = SelectObject(mem, bmp);
            // CAPTUREBLT includes other layered windows (some viewers use them). Our own window is
            // kept out of the capture with SetWindowDisplayAffinity (see OverlayWindow.CaptureUnderneathAsync).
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
            var buffer = new byte[width * height * 4];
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
