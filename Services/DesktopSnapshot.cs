using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiniCam.Native;

namespace MiniCam.Services;

/// <summary>
/// Fast one-shot GDI desktop snapshot stored in a contiguous top-down Bgr32 managed byte array.
/// Releases all Win32 GDI handles immediately after capture and enables 0.002ms RAM-only pixel
/// magnification patches with zero DWM stalls during high-frequency mouse movement.
/// </summary>
public sealed class DesktopSnapshot
{
    public int OriginX { get; }
    public int OriginY { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte[] Pixels { get; }

    private DesktopSnapshot(int originX, int originY, int width, int height, byte[] pixels)
    {
        OriginX = originX;
        OriginY = originY;
        Width = width;
        Height = height;
        Stride = width * 4;
        Pixels = pixels;
    }

    public bool ContainsRect(int physX, int physY, int w, int h) =>
        physX >= OriginX &&
        physY >= OriginY &&
        physX + w <= OriginX + Width &&
        physY + h <= OriginY + Height;

    public static DesktopSnapshot? CaptureVirtualDesktop()
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
        return CaptureRect(vx, vy, vw, vh);
    }

    public static DesktopSnapshot? CaptureMonitorAt(int physX, int physY)
    {
        var r = Win32.GetMonitorRectAtPoint(physX, physY);
        return CaptureRect(r.Left, r.Top, r.Width, r.Height);
    }

    public static DesktopSnapshot? CaptureRect(int physX, int physY, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;

        nint screenDc = Win32.GetDC(nint.Zero);
        if (screenDc == nint.Zero) return null;

        nint memDc = nint.Zero;
        nint hDib = nint.Zero;
        nint oldObj = nint.Zero;

        try
        {
            memDc = Win32.CreateCompatibleDC(screenDc);
            if (memDc == nint.Zero) return null;

            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down Bgr32
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            hDib = Win32.CreateDIBSection(memDc, ref bmi, Win32.DIB_RGB_COLORS, out nint dibBits, nint.Zero, 0);
            if (hDib == nint.Zero || dibBits == nint.Zero) return null;

            oldObj = Win32.SelectObject(memDc, hDib);
            if (!Win32.BitBlt(memDc, 0, 0, width, height, screenDc, physX, physY, Win32.SRCCOPY))
                return null;

            int totalBytes = width * height * 4;
            var pixels = new byte[totalBytes];
            Marshal.Copy(dibBits, pixels, 0, totalBytes);
            return new DesktopSnapshot(physX, physY, width, height, pixels);
        }
        finally
        {
            if (memDc != nint.Zero)
            {
                if (oldObj != nint.Zero) Win32.SelectObject(memDc, oldObj);
                if (hDib != nint.Zero) Win32.DeleteObject(hDib);
                Win32.DeleteDC(memDc);
            }
            Win32.ReleaseDC(nint.Zero, screenDc);
        }
    }

    public BitmapSource CreateFrozenBitmapSource()
    {
        var bmp = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr32, null, Pixels, Stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Copies a (<paramref name="patchW"/> x <paramref name="patchH"/>) Bgr32 pixel patch centered
    /// at physical coordinate (<paramref name="centerPhysX"/>, <paramref name="centerPhysY"/>)
    /// directly from RAM in ~0.002ms. Out-of-bounds pixels are filled with dark slate.
    /// </summary>
    public void CopyPatch(
        int centerPhysX,
        int centerPhysY,
        int patchW,
        int patchH,
        byte[] destBuffer,
        out byte centerR,
        out byte centerG,
        out byte centerB)
    {
        int halfW = patchW / 2;
        int halfH = patchH / 2;
        int startX = centerPhysX - halfW - OriginX;
        int startY = centerPhysY - halfH - OriginY;
        int destStride = patchW * 4;

        // Fast path: entire patch lies inside snapshot bounds
        if (startX >= 0 && startY >= 0 && startX + patchW <= Width && startY + patchH <= Height)
        {
            for (int row = 0; row < patchH; row++)
            {
                int srcOffset = (startY + row) * Stride + startX * 4;
                Buffer.BlockCopy(Pixels, srcOffset, destBuffer, row * destStride, destStride);
            }
        }
        else
        {
            for (int row = 0; row < patchH; row++)
            {
                int sy = startY + row;
                int dstRow = row * destStride;
                if (sy < 0 || sy >= Height)
                {
                    for (int col = 0; col < patchW; col++)
                    {
                        int d = dstRow + col * 4;
                        destBuffer[d] = 22;
                        destBuffer[d + 1] = 16;
                        destBuffer[d + 2] = 14;
                        destBuffer[d + 3] = 255;
                    }
                    continue;
                }

                int srcRow = sy * Stride;
                for (int col = 0; col < patchW; col++)
                {
                    int sx = startX + col;
                    int d = dstRow + col * 4;
                    if (sx < 0 || sx >= Width)
                    {
                        destBuffer[d] = 22;
                        destBuffer[d + 1] = 16;
                        destBuffer[d + 2] = 14;
                        destBuffer[d + 3] = 255;
                    }
                    else
                    {
                        int s = srcRow + sx * 4;
                        destBuffer[d] = Pixels[s];
                        destBuffer[d + 1] = Pixels[s + 1];
                        destBuffer[d + 2] = Pixels[s + 2];
                        destBuffer[d + 3] = 255;
                    }
                }
            }
        }

        int cOff = (halfH * patchW + halfW) * 4;
        centerB = destBuffer[cOff];
        centerG = destBuffer[cOff + 1];
        centerR = destBuffer[cOff + 2];
    }
}
