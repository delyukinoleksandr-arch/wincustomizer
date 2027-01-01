using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace WindowsCustomizer.Core.Cursor;

/// <summary>
/// Generates authentic, normal-sized macOS cursors locally as multi-resolution .cur files
/// (32×32, 48×48, and 64×64 frames for razor-sharp output at 100%–200% Windows DPI!).
/// Zero downloads, zero admin rights, full backup &amp; instant restore.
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

    // Multi-resolution frames so Windows 11 stays sharp and EXACT macOS size at 100/125/150/200% DPI!
    private static readonly int[] FrameSizes = [32, 48, 64];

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

            var files = GenerateAllCursors();

            using var key = Registry.CurrentUser.CreateSubKey(CursorsRegPath);
            if (key is null) return (false, "Could not open user Cursors registry key.");

            foreach (var (name, path) in files)
            {
                key.SetValue(name, path, RegistryValueKind.String);
            }
            key.SetValue("", "macOS Black (Windows Customizer)", RegistryValueKind.String);
            key.SetValue("Scheme Source", 1, RegistryValueKind.DWord);
            // Always keep normal base size so Windows never balloons the cursor!
            key.SetValue("CursorBaseSize", 32, RegistryValueKind.DWord);

            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            return (true, "Applied sleek macOS cursor theme (32/48/64 DPI-aware).");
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
            key.SetValue("CursorBaseSize", 32, RegistryValueKind.DWord);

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

    private Dictionary<string, string> GenerateAllCursors()
    {
        var result = new Dictionary<string, string>();

        void SaveMulti(string name, Func<int, (byte[] Bgra, int HotX, int HotY)> render)
        {
            var frames = new List<(int Size, byte[] Bgra, int HotX, int HotY)>(FrameSizes.Length);
            foreach (int sz in FrameSizes)
            {
                var (bgra, hx, hy) = render(sz);
                frames.Add((sz, bgra, hx, hy));
            }
            string path = Path.Combine(_cursorDir, $"{name}.cur");
            File.WriteAllBytes(path, EncodeMultiCur(frames));
            result[name] = path;
        }

        SaveMulti("Arrow", sz => (RenderMacArrow(sz, false, false), (int)MathF.Round(sz * 0.14f), (int)MathF.Round(sz * 0.08f)));
        SaveMulti("Help", sz => (RenderMacArrow(sz, true, false), (int)MathF.Round(sz * 0.14f), (int)MathF.Round(sz * 0.08f)));
        SaveMulti("AppStarting", sz => (RenderMacArrow(sz, false, true), (int)MathF.Round(sz * 0.14f), (int)MathF.Round(sz * 0.08f)));
        SaveMulti("Wait", sz => (RenderWaitRing(sz), sz / 2, sz / 2));
        SaveMulti("Crosshair", sz => (RenderCrosshair(sz), sz / 2, sz / 2));
        SaveMulti("IBeam", sz => (RenderIBeam(sz), sz / 2, sz / 2));
        SaveMulti("No", sz => (RenderNoCursor(sz), sz / 2, sz / 2));
        SaveMulti("SizeNS", sz => (RenderDoubleArrow(sz, 90f), sz / 2, sz / 2));
        SaveMulti("SizeWE", sz => (RenderDoubleArrow(sz, 0f), sz / 2, sz / 2));
        SaveMulti("SizeNWSE", sz => (RenderDoubleArrow(sz, 45f), sz / 2, sz / 2));
        SaveMulti("SizeNESW", sz => (RenderDoubleArrow(sz, 135f), sz / 2, sz / 2));
        SaveMulti("SizeAll", sz => (RenderFourWayArrow(sz), sz / 2, sz / 2));
        SaveMulti("Hand", sz => (RenderMacHand(sz), (int)MathF.Round(sz * 0.36f), (int)MathF.Round(sz * 0.11f)));
        return result;
    }

    // Authentic sleek macOS pointer geometry scaled cleanly to ~56% height of canvas
    // (~18px tall inside a 32×32 canvas — matching real macOS 1× & Windows aero_arrow.cur!)
    private static (float X, float Y)[] MacArrowPolygon() =>
    [
        (0.140f, 0.080f), // sharp tip
        (0.140f, 0.545f), // left edge bottom
        (0.242f, 0.448f), // inner notch
        (0.326f, 0.638f), // tail bottom-left
        (0.386f, 0.610f), // tail bottom-right
        (0.304f, 0.422f), // inner crotch
        (0.452f, 0.422f)  // right wing tip
    ];

    private static byte[] RenderMacArrow(int sz, bool helpDot, bool busyDot)
    {
        var poly = MacArrowPolygon().Select(p => (X: p.X * sz, Y: p.Y * sz)).ToArray();
        float outlinePx = MathF.Max(0.95f, sz / 32f * 1.05f);
        float shOffX = sz / 32f * 0.55f;
        float shOffY = sz / 32f * 1.15f;
        float shBlur = MathF.Max(1.2f, sz / 32f * 1.35f);

        return RenderSupersampled(sz, (sx, sy) =>
        {
            float d = SignedDistanceToPolygon(sx, sy, poly);
            float ds = SignedDistanceToPolygon(sx - shOffX, sy - shOffY, poly);

            float a = 0f, r = 0f, g = 0f, b = 0f;
            if (ds < shBlur)
            {
                float s = Math.Clamp((1f - ds / shBlur) * 0.24f, 0f, 0.24f);
                a = s;
            }
            if (d < outlinePx + 0.8f)
            {
                float whiteCov = Math.Clamp(0.5f - (d - outlinePx) / 0.85f, 0f, 1f);
                float blackCov = Math.Clamp(0.5f - d / 0.80f, 0f, 1f);
                float lum = 1f * (1f - blackCov) + 0.03f * blackCov;
                float fgA = Math.Max(whiteCov, blackCov);
                float na = fgA + a * (1f - fgA);
                if (na > 0.001f)
                {
                    r = (lum * fgA) / na;
                    g = (lum * fgA) / na;
                    b = (lum * fgA) / na;
                }
                a = na;
            }

            if (busyDot)
            {
                float cx = sz * 0.54f, cy = sz * 0.58f, rad = sz * 0.115f;
                float dist = MathF.Sqrt((sx - cx) * (sx - cx) + (sy - cy) * (sy - cy));
                if (dist < rad + 1f)
                {
                    float cov = Math.Clamp(rad - dist + 0.5f, 0f, 1f);
                    float ring = Math.Clamp(1f - MathF.Abs(dist - rad * 0.65f) / (rad * 0.28f), 0f, 1f);
                    float br = 0.96f * (1f - ring) + 0.04f * ring;
                    float bg = 0.96f * (1f - ring) + 0.52f * ring;
                    float bb = 0.98f * (1f - ring) + 1.00f * ring;
                    r = r * (1f - cov) + br * cov;
                    g = g * (1f - cov) + bg * cov;
                    b = b * (1f - cov) + bb * cov;
                    a = Math.Max(a, cov);
                }
            }
            else if (helpDot)
            {
                float cx = sz * 0.54f, cy = sz * 0.56f, rad = sz * 0.105f;
                float dist = MathF.Sqrt((sx - cx) * (sx - cx) + (sy - cy) * (sy - cy));
                if (dist < rad + 1f)
                {
                    float cov = Math.Clamp(rad - dist + 0.5f, 0f, 1f);
                    float lum = dist > rad * 0.80f ? 1f : 0.12f;
                    r = r * (1f - cov) + lum * cov;
                    g = g * (1f - cov) + lum * cov;
                    b = b * (1f - cov) + lum * cov;
                    a = Math.Max(a, cov);
                }
            }

            return (r, g, b, a);
        });
    }

    // Authentic sleek macOS white-filled pointing hand with crisp black outline
    private static byte[] RenderMacHand(int sz)
    {
        float strokePx = MathF.Max(0.9f, sz / 32f * 0.95f);
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float px = sx / sz, py = sy / sz;
            float d = 1f;
            d = MathF.Min(d, DistCapsule(px, py, 0.36f, 0.13f, 0.36f, 0.44f, 0.044f)); // index
            d = MathF.Min(d, DistCapsule(px, py, 0.45f, 0.30f, 0.45f, 0.46f, 0.040f)); // middle
            d = MathF.Min(d, DistCapsule(px, py, 0.535f, 0.32f, 0.535f, 0.47f, 0.038f)); // ring
            d = MathF.Min(d, DistCapsule(px, py, 0.61f, 0.36f, 0.61f, 0.50f, 0.034f)); // pinky
            d = MathF.Min(d, DistCapsule(px, py, 0.24f, 0.41f, 0.34f, 0.53f, 0.044f)); // thumb
            d = MathF.Min(d, DistCapsule(px, py, 0.37f, 0.47f, 0.54f, 0.53f, 0.105f)); // palm

            float dPx = d * sz;
            if (dPx > strokePx + 0.8f) return (0, 0, 0, 0);
            float blk = Math.Clamp(0.5f - (dPx - strokePx) / 0.85f, 0f, 1f);
            float wht = Math.Clamp(0.5f - dPx / 0.80f, 0f, 1f);
            float lum = 0.05f * (1f - wht) + 1.0f * wht;
            return (lum, lum, lum, Math.Max(blk, wht));
        });
    }

    private static byte[] RenderIBeam(int sz)
    {
        float outPx = MathF.Max(0.85f, sz / 32f * 0.85f);
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float px = sx / sz, py = sy / sz;
            float d = MathF.Min(
                DistCapsule(px, py, 0.5f, 0.24f, 0.5f, 0.76f, 0.016f),
                MathF.Min(
                    DistCapsule(px, py, 0.41f, 0.24f, 0.59f, 0.24f, 0.014f),
                    DistCapsule(px, py, 0.41f, 0.76f, 0.59f, 0.76f, 0.014f)));
            float dPx = d * sz;
            float wc = Math.Clamp(0.5f - (dPx - outPx) / 0.85f, 0f, 1f);
            float bc = Math.Clamp(0.5f - dPx / 0.80f, 0f, 1f);
            float lum = 1f * (1f - bc) + 0.04f * bc;
            return (lum, lum, lum, Math.Max(wc, bc));
        });
    }

    private static byte[] RenderCrosshair(int sz)
    {
        float outPx = MathF.Max(0.8f, sz / 32f * 0.85f);
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float px = sx / sz, py = sy / sz;
            float d = MathF.Min(
                DistCapsule(px, py, 0.5f, 0.24f, 0.5f, 0.76f, 0.016f),
                DistCapsule(px, py, 0.24f, 0.5f, 0.76f, 0.5f, 0.016f));
            float dPx = d * sz;
            float wc = Math.Clamp(0.5f - (dPx - outPx) / 0.85f, 0f, 1f);
            float bc = Math.Clamp(0.5f - dPx / 0.80f, 0f, 1f);
            float lum = 1f * (1f - bc) + 0.04f * bc;
            return (lum, lum, lum, Math.Max(wc, bc));
        });
    }

    private static byte[] RenderDoubleArrow(int sz, float angleDeg)
    {
        float rad = angleDeg * MathF.PI / 180f;
        float ca = MathF.Cos(-rad), sa = MathF.Sin(-rad);
        float outPx = MathF.Max(0.8f, sz / 32f * 0.85f);
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float rx = sx / sz - 0.5f, ry = sy / sz - 0.5f;
            float px = rx * ca - ry * sa + 0.5f;
            float py = rx * sa + ry * ca + 0.5f;
            float d = DistCapsule(px, py, 0.30f, 0.5f, 0.70f, 0.5f, 0.020f);
            d = MathF.Min(d, DistCapsule(px, py, 0.25f, 0.5f, 0.37f, 0.39f, 0.020f));
            d = MathF.Min(d, DistCapsule(px, py, 0.25f, 0.5f, 0.37f, 0.61f, 0.020f));
            d = MathF.Min(d, DistCapsule(px, py, 0.75f, 0.5f, 0.63f, 0.39f, 0.020f));
            d = MathF.Min(d, DistCapsule(px, py, 0.75f, 0.5f, 0.63f, 0.61f, 0.020f));
            float dPx = d * sz;
            float wc = Math.Clamp(0.5f - (dPx - outPx) / 0.85f, 0f, 1f);
            float bc = Math.Clamp(0.5f - dPx / 0.80f, 0f, 1f);
            float lum = 1f * (1f - bc) + 0.04f * bc;
            return (lum, lum, lum, Math.Max(wc, bc));
        });
    }

    private static byte[] RenderFourWayArrow(int sz)
    {
        float outPx = MathF.Max(0.8f, sz / 32f * 0.80f);
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float px = sx / sz, py = sy / sz;
            float d = MathF.Min(
                DistCapsule(px, py, 0.28f, 0.5f, 0.72f, 0.5f, 0.019f),
                DistCapsule(px, py, 0.5f, 0.28f, 0.5f, 0.72f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.24f, 0.5f, 0.33f, 0.41f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.24f, 0.5f, 0.33f, 0.59f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.76f, 0.5f, 0.67f, 0.41f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.76f, 0.5f, 0.67f, 0.59f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.24f, 0.41f, 0.33f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.24f, 0.59f, 0.33f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.76f, 0.41f, 0.67f, 0.019f));
            d = MathF.Min(d, DistCapsule(px, py, 0.5f, 0.76f, 0.59f, 0.67f, 0.019f));
            float dPx = d * sz;
            float wc = Math.Clamp(0.5f - (dPx - outPx) / 0.85f, 0f, 1f);
            float bc = Math.Clamp(0.5f - dPx / 0.80f, 0f, 1f);
            float lum = 1f * (1f - bc) + 0.04f * bc;
            return (lum, lum, lum, Math.Max(wc, bc));
        });
    }

    private static byte[] RenderNoCursor(int sz)
    {
        float outPx = MathF.Max(0.85f, sz / 32f * 0.85f);
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float px = sx / sz - 0.5f, py = sy / sz - 0.5f;
            float ring = MathF.Abs(MathF.Sqrt(px * px + py * py) - 0.22f) - 0.030f;
            float slash = DistCapsule(px + 0.5f, py + 0.5f, 0.35f, 0.35f, 0.65f, 0.65f, 0.026f);
            float dPx = MathF.Min(ring, slash) * sz;
            float wc = Math.Clamp(0.5f - (dPx - outPx) / 0.85f, 0f, 1f);
            float rc = Math.Clamp(0.5f - dPx / 0.80f, 0f, 1f);
            float r = 1f * (1f - rc) + 0.92f * rc;
            float g = 1f * (1f - rc) + 0.22f * rc;
            float b = 1f * (1f - rc) + 0.20f * rc;
            return (r, g, b, Math.Max(wc, rc));
        });
    }

    private static byte[] RenderWaitRing(int sz)
    {
        return RenderSupersampled(sz, (sx, sy) =>
        {
            float px = sx / sz - 0.5f, py = sy / sz - 0.5f;
            float dist = MathF.Sqrt(px * px + py * py);
            float dPx = (MathF.Abs(dist - 0.21f) - 0.042f) * sz;
            if (dPx > 1.2f) return (0, 0, 0, 0);
            float cov = Math.Clamp(0.5f - dPx / 0.85f, 0f, 1f);
            float ang = MathF.Atan2(py, px) / (2f * MathF.PI) + 0.5f;
            // Subtle macOS gradient ring
            float r = 0.08f + 0.62f * MathF.Abs(MathF.Sin(ang * MathF.PI * 2f));
            float g = 0.45f + 0.40f * MathF.Cos(ang * MathF.PI * 2f);
            float b = 0.98f;
            return (Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), b, cov);
        });
    }

    // 2×2 supersampling (4 samples per pixel) for razor-sharp, flicker-free edges!
    private static byte[] RenderSupersampled(int sz, Func<float, float, (float R, float G, float B, float A)> shade)
    {
        var buf = new byte[sz * sz * 4];
        ReadOnlySpan<(float Ox, float Oy)> offsets = [(0.25f, 0.25f), (0.75f, 0.25f), (0.25f, 0.75f), (0.75f, 0.75f)];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float sr = 0, sg = 0, sb = 0, sa = 0;
                for (int k = 0; k < 4; k++)
                {
                    var (r, g, b, a) = shade(x + offsets[k].Ox, y + offsets[k].Oy);
                    sr += r * a; sg += g * a; sb += b * a; sa += a;
                }
                sa *= 0.25f;
                int i = (y * sz + x) * 4;
                if (sa > 0.002f)
                {
                    float inv = 0.25f / sa;
                    buf[i] = (byte)Math.Clamp((int)MathF.Round(sb * inv * 255f), 0, 255);
                    buf[i + 1] = (byte)Math.Clamp((int)MathF.Round(sg * inv * 255f), 0, 255);
                    buf[i + 2] = (byte)Math.Clamp((int)MathF.Round(sr * inv * 255f), 0, 255);
                    buf[i + 3] = (byte)Math.Clamp((int)MathF.Round(sa * 255f), 0, 255);
                }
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

    /// <summary>Encodes multiple BGRA cursor frames into a valid multi-DPI Windows .cur file.</summary>
    private static byte[] EncodeMultiCur(List<(int Size, byte[] Bgra, int HotX, int HotY)> frames)
    {
        int headerBytes = 6 + frames.Count * 16;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write((ushort)0);
        bw.Write((ushort)2); // CUR
        bw.Write((ushort)frames.Count);

        int offset = headerBytes;
        var blobs = new List<byte[]>(frames.Count);
        foreach (var (sz, bgra, hx, hy) in frames)
        {
            byte[] blob = BuildDibBlob(bgra, sz, sz);
            blobs.Add(blob);
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)hx);
            bw.Write((ushort)hy);
            bw.Write((uint)blob.Length);
            bw.Write((uint)offset);
            offset += blob.Length;
        }
        foreach (var blob in blobs) bw.Write(blob);
        return ms.ToArray();
    }

    private static byte[] BuildDibBlob(byte[] bgra, int w, int h)
    {
        int xorSize = w * h * 4;
        int andRowBytes = ((w + 31) / 32) * 4;
        int andSize = andRowBytes * h;
        using var ms = new MemoryStream(40 + xorSize + andSize);
        using var bw = new BinaryWriter(ms);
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
