namespace WindowsCustomizer.Core.Rendering;

/// <summary>
/// Exact 2D Euclidean Signed Distance Field computed via the Felzenszwalb-Huttenlocher
/// linear-time parabolic envelope algorithm, plus smoothed outward surface normals
/// and separable Gaussian blur helpers.
/// </summary>
public sealed class SignedDistanceField
{
    private const float Inf = 1e20f;

    public int Width { get; }
    public int Height { get; }

    /// <summary>Signed distance in pixels (positive INSIDE the shape, negative OUTSIDE).</summary>
    public float[] Distance { get; }

    /// <summary>Unit outward normal X component (points from inside toward outside edge).</summary>
    public float[] NormalX { get; }

    /// <summary>Unit outward normal Y component (image space, Y down).</summary>
    public float[] NormalY { get; }

    private SignedDistanceField(int width, int height, float[] distance, float[] normalX, float[] normalY)
    {
        Width = width;
        Height = height;
        Distance = distance;
        NormalX = normalX;
        NormalY = normalY;
    }

    /// <summary>
    /// Builds an exact Euclidean SDF from a float coverage mask (0..1).
    /// Sub-pixel edge offset uses a smoothed copy of the mask so curved folder corners
    /// yield artifact-free normals for optical refraction and specular rim highlights.
    /// </summary>
    public static SignedDistanceField Compute(float[] alphaMask, int width, int height, float normalSmoothSigma = 1.6f)
    {
        int n = width * height;
        float[] smoothAlpha = normalSmoothSigma > 0.1f
            ? GaussianBlurGray(alphaMask, width, height, normalSmoothSigma)
            : alphaMask;

        // Distance to nearest OUTSIDE pixel (positive inside)
        float[] distInsideSq = new float[n];
        // Distance to nearest INSIDE pixel (positive outside)
        float[] distOutsideSq = new float[n];

        for (int i = 0; i < n; i++)
        {
            bool inside = smoothAlpha[i] >= 0.5f;
            distInsideSq[i] = inside ? Inf : 0f;
            distOutsideSq[i] = inside ? 0f : Inf;
        }

        Transform2D(distInsideSq, width, height);
        Transform2D(distOutsideSq, width, height);

        float[] sdf = new float[n];
        for (int i = 0; i < n; i++)
        {
            float dIn = MathF.Sqrt(distInsideSq[i]);
            float dOut = MathF.Sqrt(distOutsideSq[i]);
            // Signed distance positive inside, shifted by -0.5 for exact boundary between pixels
            float d = dIn > 0f ? (dIn - 0.5f) : -(dOut - 0.5f);
            sdf[i] = d;
        }

        // Smooth the SDF lightly only for normal extraction to eliminate staircase quantization
        float[] sdfForNormals = GaussianBlurGray(sdf, width, height, MathF.Max(1.0f, normalSmoothSigma * 0.85f));
        float[] nx = new float[n];
        float[] ny = new float[n];

        Parallel.For(0, height, y =>
        {
            int ym = Math.Max(0, y - 2);
            int yp = Math.Min(height - 1, y + 2);
            int row = y * width;
            int rowM = ym * width;
            int rowP = yp * width;

            for (int x = 0; x < width; x++)
            {
                int xm = Math.Max(0, x - 2);
                int xp = Math.Min(width - 1, x + 2);

                // Since SDF is positive inside, gradient points INWARD; negate for OUTWARD normal.
                float gx = -(sdfForNormals[row + xp] - sdfForNormals[row + xm]);
                float gy = -(sdfForNormals[rowP + x] - sdfForNormals[rowM + x]);

                float len = MathF.Sqrt(gx * gx + gy * gy);
                int idx = row + x;
                if (len > 1e-4f)
                {
                    nx[idx] = gx / len;
                    ny[idx] = gy / len;
                }
                else
                {
                    // Fallback to smoothed alpha gradient right at boundaries
                    float agx = -(smoothAlpha[row + xp] - smoothAlpha[row + xm]);
                    float agy = -(smoothAlpha[rowP + x] - smoothAlpha[rowM + x]);
                    float alen = MathF.Sqrt(agx * agx + agy * agy);
                    if (alen > 1e-4f)
                    {
                        nx[idx] = agx / alen;
                        ny[idx] = agy / alen;
                    }
                    else
                    {
                        nx[idx] = 0f;
                        ny[idx] = -1f;
                    }
                }
            }
        });

        return new SignedDistanceField(width, height, sdf, nx, ny);
    }

    /// <summary>Separable Gaussian blur on a single-channel float buffer.</summary>
    public static float[] GaussianBlurGray(float[] src, int width, int height, float sigma)
    {
        if (sigma <= 0.05f) return (float[])src.Clone();

        float[] kernel = BuildGaussianKernel(sigma, out int radius);
        float[] temp = new float[width * height];
        float[] dst = new float[width * height];

        Parallel.For(0, height, y =>
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                float sum = 0f;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = Math.Clamp(x + k, 0, width - 1);
                    sum += src[row + sx] * kernel[k + radius];
                }
                temp[row + x] = sum;
            }
        });

        Parallel.For(0, height, y =>
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                float sum = 0f;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = Math.Clamp(y + k, 0, height - 1);
                    sum += temp[sy * width + x] * kernel[k + radius];
                }
                dst[row + x] = sum;
            }
        });

        return dst;
    }

    /// <summary>Separable Gaussian blur on a premultiplied RGBA float buffer (interleaved length = w*h*4).</summary>
    public static float[] GaussianBlurRgbaPremul(float[] src, int width, int height, float sigma)
    {
        if (sigma <= 0.05f) return (float[])src.Clone();

        float[] kernel = BuildGaussianKernel(sigma, out int radius);
        float[] temp = new float[src.Length];
        float[] dst = new float[src.Length];

        Parallel.For(0, height, y =>
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                float r = 0f, g = 0f, b = 0f, a = 0f;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = Math.Clamp(x + k, 0, width - 1);
                    int i = (row + sx) * 4;
                    float w = kernel[k + radius];
                    r += src[i] * w;
                    g += src[i + 1] * w;
                    b += src[i + 2] * w;
                    a += src[i + 3] * w;
                }
                int o = (row + x) * 4;
                temp[o] = r;
                temp[o + 1] = g;
                temp[o + 2] = b;
                temp[o + 3] = a;
            }
        });

        Parallel.For(0, height, y =>
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                float r = 0f, g = 0f, b = 0f, a = 0f;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = Math.Clamp(y + k, 0, height - 1);
                    int i = (sy * width + x) * 4;
                    float w = kernel[k + radius];
                    r += temp[i] * w;
                    g += temp[i + 1] * w;
                    b += temp[i + 2] * w;
                    a += temp[i + 3] * w;
                }
                int o = (row + x) * 4;
                dst[o] = r;
                dst[o + 1] = g;
                dst[o + 2] = b;
                dst[o + 3] = a;
            }
        });

        return dst;
    }

    private static float[] BuildGaussianKernel(float sigma, out int radius)
    {
        radius = Math.Clamp((int)MathF.Ceiling(sigma * 3f), 1, 64);
        float[] kernel = new float[radius * 2 + 1];
        float invTwoSigmaSq = 1f / (2f * sigma * sigma);
        float sum = 0f;
        for (int i = -radius; i <= radius; i++)
        {
            float v = MathF.Exp(-(i * i) * invTwoSigmaSq);
            kernel[i + radius] = v;
            sum += v;
        }
        float inv = 1f / sum;
        for (int i = 0; i < kernel.Length; i++) kernel[i] *= inv;
        return kernel;
    }

    private static void Transform2D(float[] grid, int width, int height)
    {
        int maxDim = Math.Max(width, height);

        // Pass 1: columns
        Parallel.For(0, width, () => (new float[maxDim], new float[maxDim], new int[maxDim], new float[maxDim + 1]),
            (x, _, buf) =>
            {
                var (f, d, v, z) = buf;
                for (int y = 0; y < height; y++) f[y] = grid[y * width + x];
                Transform1D(f, height, d, v, z);
                for (int y = 0; y < height; y++) grid[y * width + x] = d[y];
                return buf;
            },
            _ => { });

        // Pass 2: rows
        Parallel.For(0, height, () => (new float[maxDim], new float[maxDim], new int[maxDim], new float[maxDim + 1]),
            (y, _, buf) =>
            {
                var (f, d, v, z) = buf;
                int row = y * width;
                for (int x = 0; x < width; x++) f[x] = grid[row + x];
                Transform1D(f, width, d, v, z);
                for (int x = 0; x < width; x++) grid[row + x] = d[x];
                return buf;
            },
            _ => { });
    }

    private static void Transform1D(float[] f, int n, float[] d, int[] v, float[] z)
    {
        int k = 0;
        v[0] = 0;
        z[0] = -Inf;
        z[1] = Inf;

        for (int q = 1; q < n; q++)
        {
            float fq = f[q];
            float s;
            while (true)
            {
                int vk = v[k];
                s = ((fq + q * q) - (f[vk] + vk * vk)) / (2f * q - 2f * vk);
                if (s > z[k]) break;
                k--;
            }
            k++;
            v[k] = q;
            z[k] = s;
            z[k + 1] = Inf;
        }

        k = 0;
        for (int q = 0; q < n; q++)
        {
            while (z[k + 1] < q) k++;
            int dx = q - v[k];
            d[q] = dx * dx + f[v[k]];
        }
    }
}
