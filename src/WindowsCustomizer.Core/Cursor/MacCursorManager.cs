using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace WindowsCustomizer.Core.Cursor;

/// <summary>
/// Generates crisp vector-antialiased macOS-style black/white-bordered .cur cursor assets
/// locally (zero external downloads, zero admin required), backs up original registry values,
/// applies instantly via SystemParametersInfo(SPI_SETCURSORS), and restores cleanly.
/// </summary>
public sealed class MacCursorManager
{
    private const string CursorsRegPath = @"Control Panel\Cursors";
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    private readonly string _cursorDir;
    private readonly string _backupPath;

    private static readonly string[] CursorKeys =
    [
        "Arrow", "Help", "AppStarting", "Wait", "Crosshair", "IBeam",
        "No", "SizeNS", "SizeWE", "SizeNWSE", "SizeNESW", "SizeAll", "Hand"
    ];

    public MacCursorManager(string dataDirectory)
    {
        _cursorDir = Path.Combine(dataDirectory, "MacCursors");
        _backupPath = Path.Combine(dataDirectory, "cursor-backup.json");
    }

    public bool IsBackupPresent => File.Exists(_backupPath);

    public (bool Success, string Message) ApplyMacCursor(int baseSize = 32)
    {
        try
        {
            Directory.CreateDirectory(_cursorDir);
            SaveBackupIfNeeded();

            var files = GenerateAllCursors(Math.Clamp(baseSize, 32, 48));

            using var key = Registry.CurrentUser.CreateSubKey(CursorsRegPath);
            if (key is null) return (false, "Could not open user Cursors registry key.");

            foreach (var (name, path) in files)
            {
                key.SetValue(name, path, RegistryValueKind.String);
            }
            key.SetValue("", "macOS Black (Windows Customizer)", RegistryValueKind.String);
            key.SetValue("Scheme Source", 1, RegistryValueKind.DWord);

            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            return (true, "Applied macOS-style cursor theme.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to apply macOS cursor: {ex.Message}");
        }
    }

    public (bool Success, string Message) RestoreDefaultCursor()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(CursorsRegPath);
            if (key is null) return (false, "Could not open user Cursors registry key.");

            if (File.Exists(_backupPath))
            {
                var backup = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllText(_backupPath));
                if (backup is not null)
                {
                    foreach (var (name, val) in backup)
                    {
                        if (val is null) key.DeleteValue(name, false);
                        else key.SetValue(name, val, RegistryValueKind.String);
                    }
                }
                File.Delete(_backupPath);
            }
            else
            {
                foreach (string name in CursorKeys) key.SetValue(name, "", RegistryValueKind.String);
                key.SetValue("", "Windows Default", RegistryValueKind.String);
            }

            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            return (true, "Restored original Windows cursor.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to restore cursor: {ex.Message}");
        }
    }

    private void SaveBackupIfNeeded()
    {
        if (File.Exists(_backupPath)) return;
        var map = new Dictionary<string, string?>();
        using var key = Registry.CurrentUser.OpenSubKey(CursorsRegPath);
        if (key is not null)
        {
            map[""] = key.GetValue("") as string;
            foreach (string name in CursorKeys)
                map[name] = key.GetValue(name) as string;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_backupPath)!);
        File.WriteAllText(_backupPath, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }));
    }

    private Dictionary<string, string> GenerateAllCursors(int size)
    {
        var result = new Dictionary<string, string>();
        void Save(string name, byte[] bgra, int hx, int hy)
        {
            string path = Path.Combine(_cursorDir, $"{name}.cur");
            File.WriteAllBytes(path, EncodeCur(bgra, size, size, hx, hy));
            result[name] = path;
        }

        // Authentic macOS sleek black arrow with crisp 1.5px white outline & soft shadow
        Save("Arrow", RenderPolygonCursor(size, ArrowPoints(), out int ahx, out int ahy, 0f, 0f), ahx, ahy);
        Save("Help", RenderPolygonCursor(size, ArrowPoints(), out _, out _, 0f, 0f, badge: "?"), (int)(size * 0.19f), (int)(size * 0.08f));
        Save("AppStarting", RenderPolygonCursor(size, ArrowPoints(), out _, out _, 0f, 0f, spinnerDot: true), (int)(size * 0.19f), (int)(size * 0.08f));
        Save("Wait", RenderRingCursor(size, 0xFF0A84FFu), size / 2, size / 2);
        Save("Crosshair", RenderCrosshair(size), size / 2, size / 2);
        Save("IBeam", RenderIBeam(size), size / 2, size / 2);
        Save("No", RenderNoCursor(size), size / 2, size / 2);
        Save("SizeNS", RenderDoubleArrow(size, 90f), size / 2, size / 2);
        Save("SizeWE", RenderDoubleArrow(size, 0f), size / 2, size / 2);
        Save("SizeNWSE", RenderDoubleArrow(size, 45f), size / 2, size / 2);
        Save("SizeNESW", RenderDoubleArrow(size, 135f), size / 2, size / 2);
        Save("SizeAll", RenderFourWayArrow(size), size / 2, size / 2);
        Save("Hand", RenderHandCursor(size), (int)(size * 0.36f), (int)(size * 0.10f));
        return result;
    }

    private static (float X, float Y)[] ArrowPoints() =>
    [
        (0.18f, 0.08f),
        (0.18f, 0.78f),
        (0.35f, 0.62f),
        (0.47f, 0.89f),
        (0.57f, 0.84f),
        (0.45f, 0.58f),
        (0.68f, 0.58f)
    ];

    private static byte[] RenderPolygonCursor(int sz, (float X, float Y)[] pts, out int hx, out int hy, float ox, float oy, string? badge = null, bool spinnerDot = false)
    {
        hx = (int)(pts[0].X * sz);
        hy = (int)(pts[0].Y * sz);
        var buf = new byte[sz * sz * 4];
        var p = pts.Select(pt => (X: (pt.X + ox) * sz, Y: (pt.Y + oy) * sz)).ToArray();

        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float d = SignedDistanceToPolygon(x + 0.5f, y + 0.5f, p);
                float dShadow = SignedDistanceToPolygon(x + 0.5f - 1.1f, y + 0.5f - 1.5f, p);

                // macOS signature: solid pure black fill + crisp white 1.35px stroke + faint drop shadow
                float r = 0, g = 0, b = 0, a = 0;
                if (dShadow < 2.2f)
                {
                    float sh = Math.Clamp((1f - dShadow / 2.2f) * 0.28f, 0f, 0.28f);
                    a = sh;
                }
                if (d < 1.9f)
                {
                    float whiteCov = Math.Clamp(0.5f - (d - 1.35f) / 0.9f, 0f, 1f);
                    float blackCov = Math.Clamp(0.5f - d / 0.9f, 0f, 1f);
                    float baseR = 1f * whiteCov;
                    float baseG = 1f * whiteCov;
                    float baseB = 1f * whiteCov;
                    float outR = baseR * (1f - blackCov) + 0.04f * blackCov;
                    float outG = baseG * (1f - blackCov) + 0.04f * blackCov;
                    float outB = baseB * (1f - blackCov) + 0.05f * blackCov;
                    float fgA = Math.Max(whiteCov, blackCov);
                    a = fgA + a * (1f - fgA);
                    r = outR * fgA; g = outG * fgA; b = outB * fgA;
                }
                if (spinnerDot)
                {
                    float dx = x + 0.5f - sz * 0.72f, dy = y + 0.5f - sz * 0.74f;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist < sz * 0.16f)
                    {
                        float cov = Math.Clamp((sz * 0.16f - dist) / 0.9f, 0f, 1f);
                        float ring = dist > sz * 0.09f ? 1f : 0f;
                        r = r * (1 - cov) + (ring * 0.08f) * cov;
                        g = g * (1 - cov) + (ring * 0.52f) * cov;
                        b = b * (1 - cov) + (ring * 1.0f) * cov;
                        a = Math.Max(a, cov);
                    }
                }
                else if (badge == "?")
                {
                    float dx = x + 0.5f - sz * 0.73f, dy = y + 0.5f - sz * 0.73f;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist < sz * 0.15f)
                    {
                        float cov = Math.Clamp((sz * 0.15f - dist) / 0.9f, 0f, 1f);
                        r = r * (1 - cov) + 0.06f * cov;
                        g = g * (1 - cov) + 0.06f * cov;
                        b = b * (1 - cov) + 0.08f * cov;
                        a = Math.Max(a, cov);
                    }
                }

                WriteStraightBgra(buf, sz, x, y, r, g, b, a);
            }
        }
        return buf;
    }

    private static byte[] RenderHandCursor(int sz)
    {
        // Clean rounded pointer silhouette approximated cleanly with capsules
        var buf = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float px = (x + 0.5f) / sz, py = (y + 0.5f) / sz;
                float d = 1f;
                d = MathF.Min(d, DistCapsule(px, py, 0.36f, 0.13f, 0.36f, 0.52f, 0.068f)); // index
                d = MathF.Min(d, DistCapsule(px, py, 0.48f, 0.33f, 0.48f, 0.55f, 0.060f)); // middle
                d = MathF.Min(d, DistCapsule(px, py, 0.59f, 0.37f, 0.59f, 0.57f, 0.056f)); // ring
                d = MathF.Min(d, DistCapsule(px, py, 0.69f, 0.43f, 0.69f, 0.61f, 0.050f)); // pinky
                d = MathF.Min(d, DistCapsule(px, py, 0.25f, 0.48f, 0.37f, 0.64f, 0.065f)); // thumb
                d = MathF.Min(d, DistCapsule(px, py, 0.39f, 0.56f, 0.61f, 0.64f, 0.14f));  // palm

                float dPx = d * sz;
                float whiteCov = Math.Clamp(0.5f - (dPx - 1.3f) / 0.9f, 0f, 1f);
                float blackCov = Math.Clamp(0.5f - dPx / 0.9f, 0f, 1f);
                float lum = 1f * (1f - blackCov) + 0.05f * blackCov;
                float a = Math.Max(whiteCov, blackCov);
                WriteStraightBgra(buf, sz, x, y, lum, lum, lum, a);
            }
        }
        return buf;
    }

    private static byte[] RenderIBeam(int sz)
    {
        var buf = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float px = (x + 0.5f) / sz, py = (y + 0.5f) / sz;
                float d = MathF.Min(
                    DistCapsule(px, py, 0.5f, 0.18f, 0.5f, 0.82f, 0.025f),
                    MathF.Min(
                        DistCapsule(px, py, 0.38f, 0.18f, 0.62f, 0.18f, 0.022f),
                        DistCapsule(px, py, 0.38f, 0.82f, 0.62f, 0.82f, 0.022f)));
                float dPx = d * sz;
                float wc = Math.Clamp(0.5f - (dPx - 1.25f) / 0.9f, 0f, 1f);
                float bc = Math.Clamp(0.5f - dPx / 0.9f, 0f, 1f);
                float lum = 1f * (1f - bc) + 0.04f * bc;
                WriteStraightBgra(buf, sz, x, y, lum, lum, lum, Math.Max(wc, bc));
            }
        }
        return buf;
    }

    private static byte[] RenderCrosshair(int sz)
    {
        var buf = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float px = (x + 0.5f) / sz, py = (y + 0.5f) / sz;
                float d = MathF.Min(
                    DistCapsule(px, py, 0.5f, 0.16f, 0.5f, 0.84f, 0.022f),
                    DistCapsule(px, py, 0.16f, 0.5f, 0.84f, 0.5f, 0.022f));
                float dPx = d * sz;
                float wc = Math.Clamp(0.5f - (dPx - 1.2f) / 0.9f, 0f, 1f);
                float bc = Math.Clamp(0.5f - dPx / 0.9f, 0f, 1f);
                float lum = 1f * (1f - bc) + 0.04f * bc;
                WriteStraightBgra(buf, sz, x, y, lum, lum, lum, Math.Max(wc, bc));
            }
        }
        return buf;
    }

    private static byte[] RenderDoubleArrow(int sz, float angleDeg)
    {
        var buf = new byte[sz * sz * 4];
        float rad = angleDeg * MathF.PI / 180f;
        float ca = MathF.Cos(-rad), sa = MathF.Sin(-rad);
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float rx = (x + 0.5f) / sz - 0.5f;
                float ry = (y + 0.5f) / sz - 0.5f;
                float px = rx * ca - ry * sa + 0.5f;
                float py = rx * sa + ry * ca + 0.5f;
                float d = DistCapsule(px, py, 0.24f, 0.5f, 0.76f, 0.5f, 0.032f);
                d = MathF.Min(d, DistCapsule(px, py, 0.18f, 0.5f, 0.34f, 0.35f, 0.032f));
                d = MathF.Min(d, DistCapsule(px, py, 0.18f, 0.5f, 0.34f, 0.65f, 0.032f));
                d = MathF.Min(d, DistCapsule(px, py, 0.82f, 0.5f, 0.66f, 0.35f, 0.032f));
                d = MathF.Min(d, DistCapsule(px, py, 0.82f, 0.5f, 0.66f, 0.65f, 0.032f));
                float dPx = d * sz;
                float wc = Math.Clamp(0.5f - (dPx - 1.2f) / 0.9f, 0f, 1f);
                float bc = Math.Clamp(0.5f - dPx / 0.9f, 0f, 1f);
                float lum = 1f * (1f - bc) + 0.04f * bc;
                WriteStraightBgra(buf, sz, x, y, lum, lum, lum, Math.Max(wc, bc));
            }
        }
        return buf;
    }

    private static byte[] RenderFourWayArrow(int sz)
    {
        var buf = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float px = (x + 0.5f) / sz, py = (y + 0.5f) / sz;
                float d = MathF.Min(
                    DistCapsule(px, py, 0.20f, 0.5f, 0.80f, 0.5f, 0.03f),
                    DistCapsule(px, py, 0.5f, 0.20f, 0.5f, 0.80f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.16f, 0.5f, 0.28f, 0.38f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.16f, 0.5f, 0.28f, 0.62f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.84f, 0.5f, 0.72f, 0.38f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.84f, 0.5f, 0.72f, 0.62f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.16f, 0.38f, 0.28f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.16f, 0.62f, 0.28f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.84f, 0.38f, 0.72f, 0.03f));
                d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.84f, 0.62f, 0.72f, 0.03f));
                float dPx = d * sz;
                float wc = Math.Clamp(0.5f - (dPx - 1.1f) / 0.9f, 0f, 1f);
                float bc = Math.Clamp(0.5f - dPx / 0.9f, 0f, 1f);
                float lum = 1f * (1f - bc) + 0.04f * bc;
                WriteStraightBgra(buf, sz, x, y, lum, lum, lum, Math.Max(wc, bc));
            }
        }
        return buf;
    }

    private static byte[] RenderNoCursor(int sz)
    {
        var buf = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float px = (x + 0.5f) / sz - 0.5f, py = (y + 0.5f) / sz - 0.5f;
                float ring = MathF.Abs(MathF.Sqrt(px * px + py * py) - 0.30f) - 0.042f;
                float slash = DistCapsule(px + 0.5f, py + 0.5f, 0.29f, 0.29f, 0.71f, 0.71f, 0.038f);
                float dPx = MathF.Min(ring, slash) * sz;
                float wc = Math.Clamp(0.5f - (dPx - 1.1f) / 0.9f, 0f, 1f);
                float rc = Math.Clamp(0.5f - dPx / 0.9f, 0f, 1f);
                float r = 1f * (1f - rc) + 0.92f * rc;
                float g = 1f * (1f - rc) + 0.24f * rc;
                float b = 1f * (1f - rc) + 0.22f * rc;
                WriteStraightBgra(buf, sz, x, y, r, g, b, Math.Max(wc, rc));
            }
        }
        return buf;
    }

    private static byte[] RenderRingCursor(int sz, uint argb)
    {
        var buf = new byte[sz * sz * 4];
        float rr = ((argb >> 16) & 0xFF) / 255f;
        float gg = ((argb >> 8) & 0xFF) / 255f;
        float bb = (argb & 0xFF) / 255f;
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float px = (x + 0.5f) / sz - 0.5f, py = (y + 0.5f) / sz - 0.5f;
                float dist = MathF.Sqrt(px * px + py * py);
                float ring = (MathF.Abs(dist - 0.29f) - 0.055f) * sz;
                if (ring > 1.5f) continue;
                float cov = Math.Clamp(0.5f - ring / 0.9f, 0f, 1f);
                float ang = MathF.Atan2(py, px) / (2f * MathF.PI) + 0.5f;
                float r = rr * (1f - ang * 0.45f) + 0.65f * ang * 0.45f;
                float g = gg * (1f - ang * 0.45f) + 0.35f * ang * 0.45f;
                float b = bb;
                WriteStraightBgra(buf, sz, x, y, r, g, b, cov);
            }
        }
        return buf;
    }

    private static float DistCapsule(float px, float py, float ax, float ay, float bx, float by, float r)
    {
        float pax = px - ax, pay = py - ay;
        float bax = bx - ax, bay = by - ay;
        float h = Math.Clamp((pax * bax + pay * bay) / Math.Max(1e-6f, bax * bax + bay * bay), 0f, 1f);
        float dx = pax - bax * h, dy = pay - bay * h;
        return MathF.Sqrt(dx * dx + dy * dy) - r;
    }

    private static float SignedDistanceToPolygon(float px, float py, (float X, float Y)[] v)
    {
        float d = float.MaxValue;
        bool inside = false;
        int n = v.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float ex = v[j].X - v[i].X, ey = v[j].Y - v[i].Y;
            float wx = px - v[i].X, wy = py - v[i].Y;
            float proj = Math.Clamp((wx * ex + wy * ey) / Math.Max(1e-6f, ex * ex + ey * ey), 0f, 1f);
            float bx = wx - ex * proj, by = wy - ey * proj;
            d = MathF.Min(d, bx * bx + by * by);

            if ((v[i].Y > py) != (v[j].Y > py) && px < (v[j].X - v[i].X) * (py - v[i].Y) / (v[j].Y - v[i].Y) + v[i].X)
                inside = !inside;
        }
        return (inside ? -1f : 1f) * MathF.Sqrt(d);
    }

    private static void WriteStraightBgra(byte[] buf, int w, int x, int y, float r, float g, float b, float a)
    {
        int i = (y * w + x) * 4;
        float aa = Math.Clamp(a, 0f, 1f);
        buf[i] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
        buf[i + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
        buf[i + 2] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
        buf[i + 3] = (byte)Math.Clamp((int)MathF.Round(aa * 255f), 0, 255);
    }

    /// <summary>Encodes a 32-bit BGRA bitmap into a valid Windows .cur file with hotspot coordinates.</summary>
    private static byte[] EncodeCur(byte[] bgra, int w, int h, int hotX, int hotY)
    {
        int xorSize = w * h * 4;
        int andRowBytes = ((w + 31) / 32) * 4;
        int andSize = andRowBytes * h;
        int imageSize = 40 + xorSize + andSize;

        using var ms = new MemoryStream(22 + imageSize);
        using var bw = new BinaryWriter(ms);

        // ICONDIR (type 2 = CUR)
        bw.Write((ushort)0);
        bw.Write((ushort)2);
        bw.Write((ushort)1);

        // ICONDIRENTRY
        bw.Write((byte)(w >= 256 ? 0 : w));
        bw.Write((byte)(h >= 256 ? 0 : h));
        bw.Write((byte)0);
        bw.Write((byte)0);
        bw.Write((ushort)hotX);
        bw.Write((ushort)hotY);
        bw.Write((uint)imageSize);
        bw.Write((uint)22);

        // BITMAPINFOHEADER (bottom-up, height * 2 for XOR + AND masks)
        bw.Write((uint)40);
        bw.Write(w);
        bw.Write(h * 2);
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write((uint)0);
        bw.Write((uint)(xorSize + andSize));
        bw.Write(0); bw.Write(0); bw.Write((uint)0); bw.Write((uint)0);

        for (int y = h - 1; y >= 0; y--)
            bw.Write(bgra, y * w * 4, w * 4);

        byte[] andMask = new byte[andSize];
        for (int y = 0; y < h; y++)
        {
            int dstRow = (h - 1 - y) * andRowBytes;
            for (int x = 0; x < w; x++)
            {
                if (bgra[(y * w + x) * 4 + 3] < 16)
                    andMask[dstRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            }
        }
        bw.Write(andMask);
        return ms.ToArray();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
