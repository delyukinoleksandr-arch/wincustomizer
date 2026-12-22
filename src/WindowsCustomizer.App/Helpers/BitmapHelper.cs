using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WindowsCustomizer.Core.Rendering;
using WindowsColor = Windows.UI.Color;

namespace WindowsCustomizer.App.Helpers;

public static class BitmapHelper
{
    /// <summary>
    /// Converts a straight-alpha BGRA RawImage into a WinUI 3 WriteableBitmap (premultiplied BGRA).
    /// Must be called on the UI thread.
    /// </summary>
    public static WriteableBitmap ToWriteableBitmap(RawImage image)
    {
        var wb = new WriteableBitmap(image.Width, image.Height);
        byte[] premul = new byte[image.Bgra.Length];

        for (int i = 0; i < image.Bgra.Length; i += 4)
        {
            byte a = image.Bgra[i + 3];
            if (a == 255)
            {
                premul[i] = image.Bgra[i];
                premul[i + 1] = image.Bgra[i + 1];
                premul[i + 2] = image.Bgra[i + 2];
                premul[i + 3] = 255;
            }
            else if (a > 0)
            {
                premul[i] = (byte)((image.Bgra[i] * a + 127) / 255);
                premul[i + 1] = (byte)((image.Bgra[i + 1] * a + 127) / 255);
                premul[i + 2] = (byte)((image.Bgra[i + 2] * a + 127) / 255);
                premul[i + 3] = a;
            }
        }

        using (var stream = wb.PixelBuffer.AsStream())
        {
            stream.Write(premul, 0, premul.Length);
        }
        wb.Invalidate();
        return wb;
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
