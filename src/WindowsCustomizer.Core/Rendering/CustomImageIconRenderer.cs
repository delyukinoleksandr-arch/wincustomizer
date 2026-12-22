using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Converts any user-supplied image/photo (PNG, JPG, JPEG, BMP, WEBP, GIF, ICO — e.g. from Pinterest)
/// into a crisp rounded squircle OS icon with optional subtle Liquid Glass rim lighting.
/// </summary>
public static class CustomImageIconRenderer
{
    public static RawImage LoadImageFromFile(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            throw new FileNotFoundException("Custom image file not found.", imagePath);

        if (imagePath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
        {
            RawImage? ico = IconResourceExtractor.ExtractBestFromFile(imagePath, 0, 256, useResourceId: false);
            if (ico is not null) return ico;
        }

        byte[] bytes = File.ReadAllBytes(imagePath);
        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            writer.FlushAsync().AsTask().GetAwaiter().GetResult();
        }
        ras.Seek(0);

        var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
        var pixelData = decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();

        return new RawImage((int)decoder.PixelWidth, (int)decoder.PixelHeight, pixelData.DetachPixelData());
    }

    /// <summary>Center-crops image into a smooth superellipse squircle icon (optional Liquid Glass rim).</summary>
    public static RawImage RenderRoundedIcon(
        RawImage src,
        int size = 256,
        bool addGlassRim = true,
        bool preserveFullTransparency = false)
    {
        // Center-crop to square
        int crop = Math.Min(src.Width, src.Height);
        int sx0 = (src.Width - crop) / 2;
        int sy0 = (src.Height - crop) / 2;

        byte[] sq = new byte[crop * crop * 4];
        for (int y = 0; y < crop; y++)
        {
            Array.Copy(src.Bgra, ((sy0 + y) * src.Width + sx0) * 4, sq, y * crop * 4, crop * 4);
        }

        RawImage square = SystemFolderAssetProvider.ResizeBilinear(new RawImage(crop, crop, sq), size, size);

        // If user dropped a transparent PNG sticker, keep its silhouette intact
        if (preserveFullTransparency && HasSignificantTransparency(square))
        {
            return square;
        }

        byte[] outBytes = new byte[size * size * 4];
        float pad = size * 0.05f;
        float half = (size - 2f * pad) * 0.5f;
        float cx = size * 0.5f;
        float cy = size * 0.5f;

        Parallel.For(0, size, y =>
        {
            float ny = (y - pad) / (size - 2f * pad);
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                float qx = MathF.Abs((x - cx) / half);
                float qy = MathF.Abs((y - cy) / half);
                float sd = MathF.Pow(MathF.Pow(qx, 4.4f) + MathF.Pow(qy, 4.4f), 1f / 4.4f) - 1f;
                float distPx = -sd * half;
                float cov = ColorMath.Clamp01(distPx / 1.25f + 0.5f);
                if (cov <= 0.001f) continue;

                int pi = (row + x) * 4;
                float r = square.Bgra[pi + 2] / 255f;
                float g = square.Bgra[pi + 1] / 255f;
                float b = square.Bgra[pi] / 255f;
                float a = square.Bgra[pi + 3] / 255f;

                if (addGlassRim)
                {
                    float rim = ColorMath.SmoothStep(0f, 1.3f, distPx) * (1f - ColorMath.SmoothStep(2.2f, 6.2f, distPx));
                    float topLight = ColorMath.Clamp01(0.35f + (1f - ny) * 0.65f);
                    float boost = rim * topLight * 0.52f;
                    r = 1f - (1f - r) * (1f - boost);
                    g = 1f - (1f - g) * (1f - boost);
                    b = 1f - (1f - b) * (1f - boost);
                }

                outBytes[pi] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
                outBytes[pi + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
                outBytes[pi + 2] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
                outBytes[pi + 3] = (byte)Math.Clamp((int)MathF.Round(a * cov * 255f), 0, 255);
            }
        });

        return new RawImage(size, size, outBytes);
    }

    public static byte[] RenderIcoFromFile(string imagePath, bool addGlassRim = true)
    {
        RawImage raw = LoadImageFromFile(imagePath);
        RawImage icon256 = RenderRoundedIcon(raw, 256, addGlassRim, preserveFullTransparency: true);
        var frames = IcoEncoder.StandardSizes
            .Select(sz => sz == 256 ? icon256 : SystemFolderAssetProvider.ResizeBilinear(icon256, sz, sz))
            .ToList();
        return IcoEncoder.Encode(frames);
    }

    private static bool HasSignificantTransparency(RawImage img)
    {
        int transparent = 0;
        int total = img.Width * img.Height;
        for (int i = 3; i < img.Bgra.Length; i += 16)
        {
            if (img.Bgra[i] < 120) transparent++;
        }
        return transparent > (total / 4) * 0.08;
    }
}
