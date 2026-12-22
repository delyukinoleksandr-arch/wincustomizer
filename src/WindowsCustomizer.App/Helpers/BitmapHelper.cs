using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WindowsCustomizer.Core.Rendering;
using WindowsColor = Windows.UI.Color;

namespace WindowsCustomizer.App.Helpers;

public static class BitmapHelper
{
    /// <summary>
    /// Converts a straight-alpha BGRA RawImage into a WinUI 3 WriteableBitmap (premultiplied BGRA)
    /// using ArrayPool to avoid Large Object Heap (LOH) allocations on every preview tick.
    /// Must be called on the UI thread.
    /// </summary>
    public static WriteableBitmap ToWriteableBitmap(RawImage image)
    {
        var wb = new WriteableBitmap(image.Width, image.Height);
        int len = image.Bgra.Length;
        byte[] premul = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var src = image.Bgra;
            for (int i = 0; i < len; i += 4)
            {
                byte a = src[i + 3];
                if (a == 255)
                {
                    premul[i] = src[i];
                    premul[i + 1] = src[i + 1];
                    premul[i + 2] = src[i + 2];
                    premul[i + 3] = 255;
                }
                else if (a > 0)
                {
                    premul[i] = (byte)((src[i] * a + 127) / 255);
                    premul[i + 1] = (byte)((src[i + 1] * a + 127) / 255);
                    premul[i + 2] = (byte)((src[i + 2] * a + 127) / 255);
                    premul[i + 3] = a;
                }
                else
                {
                    premul[i] = 0;
                    premul[i + 1] = 0;
                    premul[i + 2] = 0;
                    premul[i + 3] = 0;
                }
            }

            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(premul, 0, len);
            }
            wb.Invalidate();
            return wb;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(premul);
        }
    }

    public static WindowsColor ColorFromHex(string hex, WindowsColor fallback = default)
    {
        if (ColorMath.TryParseHex(hex, out byte r, out byte g, out byte b))
        {
            return WindowsColor.FromArgb(255, r, g, b);
        }
        return fallback.A == 0 ? WindowsColor.FromArgb(255, 0, 120, 212) : fallback;
    }

    public static SolidColorBrush BrushFromHex(string hex) => new(ColorFromHex(hex));

    public static string ToHex(WindowsColor c) => ColorMath.ToHex(c.R, c.G, c.B);
}
