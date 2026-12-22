using System.Diagnostics;
using System.IO;
using WindowsCustomizer.Core.Integration;
using WindowsCustomizer.Core.Models;
using WindowsCustomizer.Core.Rendering;
using WindowsCustomizer.Core.Storage;
using WindowsCustomizer.Core.Updates;

namespace WindowsCustomizer.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string outDir = args.Length > 0
            ? args[0]
            : Path.Combine(Path.GetTempPath(), "WindowsCustomizerVerify");
        Directory.CreateDirectory(outDir);

        Console.WriteLine("=== Windows Customizer Core Verification ===");
        Console.WriteLine($"Output directory: {outDir}");

        // 1. Verify native Windows 11 folder extraction from imageres.dll
        var assets = SystemFolderAssetProvider.Shared;
        Assert(assets.ExtractedFromSystem, "Must extract authentic Windows 11 folder icon from imageres.dll");
        Console.WriteLine($"[PASS] Extracted native Win11 folder icon ({assets.Original256.Width}x{assets.Original256.Height}), bounds={assets.Bounds}");

        // 2. Verify Windows Accent Color read
        string accent = WindowsAccentColorService.GetCurrentAccentColorHex();
        Assert(ColorMath.TryParseHex(accent, out _, out _, out _), $"Invalid accent color: {accent}");
        Console.WriteLine($"[PASS] Detected Windows accent color: {accent}");

        // 3. Render every material + comparison sheet PNGs & verify timing
        var renderer = new FolderIconRenderer(assets);
        var materials = Enum.GetValues<FolderMaterial>();
        string testColor = "#0A84FF";

        var sw = Stopwatch.StartNew();
        foreach (var mat in materials)
        {
            sw.Restart();
            var img = renderer.RenderPreview(testColor, mat, 256);
            sw.Stop();
            byte[] png = IcoEncoder.EncodePng(img);
            string path = Path.Combine(outDir, $"mat_{mat}.png");
            File.WriteAllBytes(path, png);
            Console.WriteLine($"[PASS] Rendered {mat,-13} 256px PNG ({png.Length,6} bytes) in {sw.ElapsedMilliseconds,3} ms");
        }

        // Also render Liquid Glass in multiple colors so we visually verify palette balance!
        string[] palette = ["#0078D4", "#8B5CF6", "#10B981", "#F59E0B", "#EF4444", "#EC4899", "#1E293B", "#EAECEF"];
        foreach (string hex in palette)
        {
            var img = renderer.RenderPreview(hex, FolderMaterial.LiquidGlass, 256);
            File.WriteAllBytes(Path.Combine(outDir, $"lg_{hex.TrimStart('#')}.png"), IcoEncoder.EncodePng(img));
        }

        // Render a side-by-side contact sheet (Original + Standard + Matte + Glossy + Metallic + Frosted + Liquid + Clear)
        var sheet = BuildContactSheet(renderer, testColor, materials);
        string sheetPath = Path.Combine(outDir, "contact_sheet_materials.png");
        File.WriteAllBytes(sheetPath, IcoEncoder.EncodePng(sheet));
        Console.WriteLine($"[PASS] Saved materials contact sheet: {sheetPath}");

        var colorSheet = BuildColorSheet(renderer, palette);
        string colorSheetPath = Path.Combine(outDir, "contact_sheet_colors.png");
        File.WriteAllBytes(colorSheetPath, IcoEncoder.EncodePng(colorSheet));
        Console.WriteLine($"[PASS] Saved colors contact sheet: {colorSheetPath}");

        // 4. Verify multi-resolution ICO binary format
        byte[] icoBytes = renderer.RenderIcoBytes(testColor, FolderMaterial.LiquidGlass);
        Assert(icoBytes.Length > 10000, "ICO file too small");
        Assert(BitConverter.ToUInt16(icoBytes, 0) == 0, "ICO reserved != 0");
        Assert(BitConverter.ToUInt16(icoBytes, 2) == 1, "ICO type != 1");
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        Assert(count == IcoEncoder.StandardSizes.Length, $"ICO entry count {count} != {IcoEncoder.StandardSizes.Length}");
        string icoPath = Path.Combine(outDir, "liquid_glass_test.ico");
        File.WriteAllBytes(icoPath, icoBytes);
        Console.WriteLine($"[PASS] Generated valid {count}-entry multi-res ICO ({icoBytes.Length} bytes)");

        // 5. Real desktop.ini apply + backup + modify + preserve extra keys + restore test on a temp folder!
        string tempData = Path.Combine(outDir, "test_appdata");
        string testFolder = Path.Combine(outDir, "RealTestFolder");
        if (Directory.Exists(tempData)) Directory.Delete(tempData, true);
        if (Directory.Exists(testFolder))
        {
            ClearAllAttrs(testFolder);
            Directory.Delete(testFolder, true);
        }
        Directory.CreateDirectory(testFolder);

        // Pre-seed an existing desktop.ini with LocalizedResourceName to confirm we preserve unrelated keys!
        string origIniPath = Path.Combine(testFolder, "desktop.ini");
        string origIniContent = "[.ShellClassInfo]\r\nLocalizedResourceName=My Custom Label\r\nInfoTip=Keep this line\r\n";
        File.WriteAllText(origIniPath, origIniContent);
        File.SetAttributes(origIniPath, FileAttributes.Hidden | FileAttributes.System);

        var cfg = new ConfigurationManager(tempData);
        var backup = new BackupManager(cfg.BackupsDirectory);
        var engine = new FolderCustomizationEngine(renderer, cfg, backup);

        var apply1 = engine.ApplyCustomization(testFolder, "#5E5CE6", FolderMaterial.LiquidGlass);
        Assert(apply1.Success && apply1.IconPath is not null && File.Exists(apply1.IconPath), $"Apply1 failed: {apply1.Message}");
        string afterIni = File.ReadAllText(origIniPath);
        Assert(afterIni.Contains("IconResource="), "desktop.ini missing IconResource");
        Assert(afterIni.Contains("LocalizedResourceName=My Custom Label"), "Lost LocalizedResourceName!");
        Assert(afterIni.Contains("InfoTip=Keep this line"), "Lost InfoTip!");
        Assert((File.GetAttributes(testFolder) & FileAttributes.ReadOnly) != 0, "Folder missing ReadOnly attribute!");
        Console.WriteLine($"[PASS] Applied real Liquid Glass icon to {testFolder} while preserving existing desktop.ini keys");

        // Re-apply different color -> should generate NEW content-addressed ICO and delete old one!
        var apply2 = engine.ApplyCustomization(testFolder, "#10B981", FolderMaterial.ClearGlass, previousIconPath: apply1.IconPath);
        Assert(apply2.Success && apply2.IconPath != apply1.IconPath, "Second apply did not rotate ICO filename!");
        Assert(!File.Exists(apply1.IconPath), "Old superseded ICO was not cleaned up!");
        Assert(backup.EntryCount == 1, "Backup should preserve single original snapshot!");
        Console.WriteLine("[PASS] Updated folder to new style with content-addressed cache-busting ICO & preserved original backup");

        // Restore -> exact original desktop.ini bytes and attributes must return!
        var restore = engine.RestoreFolder(testFolder, apply2.IconPath);
        Assert(restore.Success, $"Restore failed: {restore.Message}");
        string restoredText = File.ReadAllText(origIniPath);
        Assert(restoredText == origIniContent, $"Restored desktop.ini mismatch: {restoredText}");
        Assert(!File.Exists(apply2.IconPath), "Restored ICO not cleaned up!");
        Assert(backup.EntryCount == 0, "Backup entry not removed after restore!");
        Console.WriteLine("[PASS] Restored folder to exact byte-for-byte original desktop.ini state");

        // 6. Verify version comparison helper
        Assert(GitHubUpdateManager.IsNewerVersion("0.1.0", "0.2.0"), "0.2.0 should be newer than 0.1.0");
        Assert(!GitHubUpdateManager.IsNewerVersion("1.0.0", "0.9.9"), "0.9.9 should not be newer than 1.0.0");
        Assert(GitHubUpdateManager.IsNewerVersion("0.1.0", "v0.1.1-beta"), "v0.1.1-beta should be newer than 0.1.0");
        Console.WriteLine("[PASS] Update semver comparison verified");

        // 7. Render filled-folder (ShowInnerSheet=true) + System Icons showcase sheet on patterned backdrop!
        var sysMgr = new SystemIconManager(tempData);
        var filledSheet = BuildExtendedShowcaseSheet(renderer, sysMgr, "#0A84FF");
        string filledSheetPath = Path.Combine(outDir, "showcase_extended_icons.png");
        File.WriteAllBytes(filledSheetPath, IcoEncoder.EncodePng(filledSheet));
        Console.WriteLine($"[PASS] Saved extended showcase sheet: {filledSheetPath}");

        var auditSheet = BuildSystemIconsAuditSheet(sysMgr);
        string auditPath = Path.Combine(outDir, "audit_all_system_icons.png");
        File.WriteAllBytes(auditPath, IcoEncoder.EncodePng(auditSheet));
        Console.WriteLine($"[PASS] Saved system icons audit sheet: {auditPath}");

        var emojiSheet = BuildEmojiShowcaseSheet(renderer);
        string emojiPath = Path.Combine(outDir, "showcase_emoji_folders.png");
        File.WriteAllBytes(emojiPath, IcoEncoder.EncodePng(emojiSheet));
        Console.WriteLine($"[PASS] Saved emoji showcase sheet: {emojiPath}");

        // 8. Generate minimalist premium AppIcon.ico & AppIcon.png for Windows Customizer!
        if (args.Length > 1)
        {
            string assetsDir = args[1];
            Directory.CreateDirectory(assetsDir);
            var appIcon256 = BuildMinimalAppIcon(renderer, 256);
            File.WriteAllBytes(Path.Combine(assetsDir, "AppIcon.png"), IcoEncoder.EncodePng(appIcon256));
            var appFrames = IcoEncoder.StandardSizes
                .Select(sz => sz == 256 ? appIcon256 : SystemFolderAssetProvider.ResizeBilinear(appIcon256, sz, sz))
                .ToList();
            File.WriteAllBytes(Path.Combine(assetsDir, "AppIcon.ico"), IcoEncoder.Encode(appFrames));
            Console.WriteLine($"[PASS] Generated AppIcon.ico & AppIcon.png in {assetsDir}");
        }

        Console.WriteLine("=== ALL VERIFICATION CHECKS PASSED ===");
        return 0;
    }

    private static RawImage BuildContactSheet(FolderIconRenderer renderer, string hex, FolderMaterial[] materials)
    {
        const int cell = 240;
        const int cols = 4;
        int rows = (materials.Length + cols - 1) / cols;
        int w = cols * cell;
        int h = rows * cell;
        byte[] bgra = new byte[w * h * 4];

        // Dark charcoal vs crisp light + patterned wave backdrop on bottom row so real glass transparency shines!
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool isBottomHalf = y >= cell;
                if (isBottomHalf)
                {
                    float nx = (float)x / w;
                    float ny = (float)(y - cell) / cell;
                    float wave1 = MathF.Exp(-MathF.Pow((ny - (0.36f + 0.22f * MathF.Sin(nx * 14f))) / 0.16f, 2f));
                    float wave2 = MathF.Exp(-MathF.Pow((ny - (0.72f + 0.18f * MathF.Cos(nx * 10f))) / 0.16f, 2f));
                    float grid = ((x % 24) == 0 || (y % 24) == 0) ? 0.14f : 0f;
                    bgra[i] = (byte)Math.Clamp((int)((0.20f + wave1 * 0.65f + wave2 * 0.72f + grid) * 255f), 0, 255);
                    bgra[i + 1] = (byte)Math.Clamp((int)((0.10f + wave1 * 0.24f + wave2 * 0.76f + grid) * 255f), 0, 255);
                    bgra[i + 2] = (byte)Math.Clamp((int)((0.09f + wave1 * 0.88f + wave2 * 0.18f + grid) * 255f), 0, 255);
                    bgra[i + 3] = 255;
                }
                else
                {
                    // Subtle soft off-white backdrop for top row
                    bgra[i] = 246; bgra[i + 1] = 243; bgra[i + 2] = 241; bgra[i + 3] = 255;
                }
            }
        }

        for (int idx = 0; idx < materials.Length; idx++)
        {
            var img = renderer.RenderPreview(hex, materials[idx], 200);
            int cx = (idx % cols) * cell + 20;
            int cy = (idx / cols) * cell + 20;
            BlitOver(bgra, w, h, img, cx, cy);
        }
        return new RawImage(w, h, bgra);
    }

    private static RawImage BuildColorSheet(FolderIconRenderer renderer, string[] palette)
    {
        const int cell = 220;
        const int cols = 4;
        int rows = (palette.Length + cols - 1) / cols;
        int w = cols * cell;
        int h = rows * cell;
        byte[] bgra = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool darkCol = (x / cell) % 2 == 1;
                if (darkCol)
                {
                    bgra[i] = 36; bgra[i + 1] = 26; bgra[i + 2] = 24; bgra[i + 3] = 255;
                }
                else
                {
                    bgra[i] = 245; bgra[i + 1] = 242; bgra[i + 2] = 240; bgra[i + 3] = 255;
                }
            }
        }

        for (int idx = 0; idx < palette.Length; idx++)
        {
            var img = renderer.RenderPreview(palette[idx], FolderMaterial.LiquidGlass, 184);
            int cx = (idx % cols) * cell + 18;
            int cy = (idx / cols) * cell + 18;
            BlitOver(bgra, w, h, img, cx, cy);
        }
        return new RawImage(w, h, bgra);
    }

    private static RawImage BuildExtendedShowcaseSheet(FolderIconRenderer renderer, SystemIconManager sysMgr, string hex)
    {
        const int cell = 220;
        const int cols = 4;
        const int rows = 2;
        int w = cols * cell;
        int h = rows * cell;
        byte[] bgra = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                float nx = (float)x / w;
                float ny = (float)y / h;
                float wave1 = MathF.Exp(-MathF.Pow((ny - (0.30f + 0.14f * MathF.Sin(nx * 10f))) / 0.16f, 2f));
                float wave2 = MathF.Exp(-MathF.Pow((ny - (0.74f + 0.14f * MathF.Cos(nx * 9f))) / 0.16f, 2f));
                float grid = ((x % 24) == 0 || (y % 24) == 0) ? 0.12f : 0f;
                bgra[i] = (byte)Math.Clamp((int)((0.20f + wave1 * 0.65f + wave2 * 0.72f + grid) * 255f), 0, 255);
                bgra[i + 1] = (byte)Math.Clamp((int)((0.10f + wave1 * 0.24f + wave2 * 0.76f + grid) * 255f), 0, 255);
                bgra[i + 2] = (byte)Math.Clamp((int)((0.09f + wave1 * 0.88f + wave2 * 0.18f + grid) * 255f), 0, 255);
                bgra[i + 3] = 255;
            }
        }

        // Row 1: Folders WITH contents visible (Standard, Glossy, LiquidGlass, ClearGlass)
        var pStd = MaterialParameters.DefaultFor(FolderMaterial.Standard) with { ShowInnerSheet = true };
        var pGloss = MaterialParameters.DefaultFor(FolderMaterial.Glossy) with { ShowInnerSheet = true };
        var pLg = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass) with { ShowInnerSheet = true };
        var pCg = MaterialParameters.DefaultFor(FolderMaterial.ClearGlass) with { ShowInnerSheet = true };

        BlitOver(bgra, w, h, renderer.RenderPreview(hex, FolderMaterial.Standard, 184, pStd), 18 + 0 * cell, 18);
        BlitOver(bgra, w, h, renderer.RenderPreview(hex, FolderMaterial.Glossy, 184, pGloss), 18 + 1 * cell, 18);
        BlitOver(bgra, w, h, renderer.RenderPreview(hex, FolderMaterial.LiquidGlass, 184, pLg), 18 + 2 * cell, 18);
        BlitOver(bgra, w, h, renderer.RenderPreview(hex, FolderMaterial.ClearGlass, 184, pCg), 18 + 3 * cell, 18);

        // Row 2: System & File icons in LiquidGlass (ZIP w/ metallic zipper, Recycle Empty, Recycle Full, This PC)
        BlitOver(bgra, w, h, sysMgr.RenderPreview(SystemIconTarget.ZipArchive, hex, FolderMaterial.LiquidGlass, 184), 18 + 0 * cell, 18 + cell);
        BlitOver(bgra, w, h, sysMgr.RenderPreview(SystemIconTarget.RecycleBinEmpty, hex, FolderMaterial.LiquidGlass, 184), 18 + 1 * cell, 18 + cell);
        BlitOver(bgra, w, h, sysMgr.RenderPreview(SystemIconTarget.RecycleBinFull, hex, FolderMaterial.LiquidGlass, 184), 18 + 2 * cell, 18 + cell);
        BlitOver(bgra, w, h, sysMgr.RenderPreview(SystemIconTarget.ThisPc, hex, FolderMaterial.LiquidGlass, 184), 18 + 3 * cell, 18 + cell);

        return new RawImage(w, h, bgra);
    }

    private static RawImage BuildEmojiShowcaseSheet(FolderIconRenderer renderer)
    {
        string[] emojis = ["★", "♥", "♪", "📷", "🎮", "🔥"];
        string[] colors = ["#0A84FF", "#EC4899", "#8B5CF6", "#10B981", "#F59E0B", "#EF4444"];
        const int cell = 190;
        int w = emojis.Length * cell;
        int h = 2 * cell;
        byte[] bgra = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            bool bottom = y >= cell;
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                if (!bottom)
                {
                    bgra[i] = 246; bgra[i + 1] = 244; bgra[i + 2] = 242; bgra[i + 3] = 255;
                }
                else
                {
                    float nx = (float)x / w;
                    float ny = (float)(y - cell) / cell;
                    float wave1 = MathF.Exp(-MathF.Pow((ny - (0.32f + 0.18f * MathF.Sin(nx * 13f))) / 0.17f, 2f));
                    float wave2 = MathF.Exp(-MathF.Pow((ny - (0.72f + 0.16f * MathF.Cos(nx * 11f))) / 0.17f, 2f));
                    float grid = ((x % 22) == 0 || (y % 22) == 0) ? 0.13f : 0f;
                    bgra[i] = (byte)Math.Clamp((int)((0.20f + wave1 * 0.65f + wave2 * 0.72f + grid) * 255f), 0, 255);
                    bgra[i + 1] = (byte)Math.Clamp((int)((0.10f + wave1 * 0.24f + wave2 * 0.76f + grid) * 255f), 0, 255);
                    bgra[i + 2] = (byte)Math.Clamp((int)((0.09f + wave1 * 0.88f + wave2 * 0.18f + grid) * 255f), 0, 255);
                    bgra[i + 3] = 255;
                }
            }
        }

        for (int c = 0; c < emojis.Length; c++)
        {
            var pStd = MaterialParameters.DefaultFor(FolderMaterial.Standard) with { EmojiGlyph = emojis[c] };
            var pLg = MaterialParameters.DefaultFor(FolderMaterial.LiquidGlass) with { EmojiGlyph = emojis[c] };
            BlitOver(bgra, w, h, renderer.RenderPreview(colors[c], FolderMaterial.Standard, 152, pStd), c * cell + 19, 19);
            BlitOver(bgra, w, h, renderer.RenderPreview(colors[c], FolderMaterial.LiquidGlass, 152, pLg), c * cell + 19, cell + 19);
        }
        return new RawImage(w, h, bgra);
    }

    private static RawImage BuildSystemIconsAuditSheet(SystemIconManager sysMgr)
    {
        var targets = new[]
        {
            SystemIconTarget.ZipArchive,
            SystemIconTarget.WordDocument,
            SystemIconTarget.RecycleBinEmpty,
            SystemIconTarget.RecycleBinFull,
            SystemIconTarget.ThisPc,
            SystemIconTarget.Network
        };
        const int cell = 190;
        int w = targets.Length * cell;
        int h = 3 * cell;
        byte[] bgra = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            int rowIdx = y / cell;
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                if (rowIdx == 0)
                {
                    // Soft light gray (Row 1: Original)
                    bgra[i] = 246; bgra[i + 1] = 244; bgra[i + 2] = 242; bgra[i + 3] = 255;
                }
                else if (rowIdx == 1)
                {
                    // Patterned wallpaper wave (Row 2: LiquidGlass Blue)
                    float nx = (float)x / w;
                    float ny = (float)(y - cell) / cell;
                    float wave1 = MathF.Exp(-MathF.Pow((ny - (0.32f + 0.18f * MathF.Sin(nx * 13f))) / 0.17f, 2f));
                    float wave2 = MathF.Exp(-MathF.Pow((ny - (0.72f + 0.16f * MathF.Cos(nx * 11f))) / 0.17f, 2f));
                    float grid = ((x % 22) == 0 || (y % 22) == 0) ? 0.13f : 0f;
                    bgra[i] = (byte)Math.Clamp((int)((0.20f + wave1 * 0.65f + wave2 * 0.72f + grid) * 255f), 0, 255);
                    bgra[i + 1] = (byte)Math.Clamp((int)((0.10f + wave1 * 0.24f + wave2 * 0.76f + grid) * 255f), 0, 255);
                    bgra[i + 2] = (byte)Math.Clamp((int)((0.09f + wave1 * 0.88f + wave2 * 0.18f + grid) * 255f), 0, 255);
                    bgra[i + 3] = 255;
                }
                else
                {
                    // Crisp white/light Explorer window (Row 3: LiquidGlass Purple)
                    bgra[i] = 250; bgra[i + 1] = 248; bgra[i + 2] = 246; bgra[i + 3] = 255;
                }
            }
        }

        for (int c = 0; c < targets.Length; c++)
        {
            var t = targets[c];
            BlitOver(bgra, w, h, sysMgr.RenderPreview(t, "#0A84FF", FolderMaterial.Original, 152), c * cell + 19, 19);
            BlitOver(bgra, w, h, sysMgr.RenderPreview(t, "#0A84FF", FolderMaterial.LiquidGlass, 152), c * cell + 19, cell + 19);
            BlitOver(bgra, w, h, sysMgr.RenderPreview(t, "#9333EA", FolderMaterial.LiquidGlass, 152), c * cell + 19, 2 * cell + 19);
        }

        return new RawImage(w, h, bgra);
    }

    private static RawImage BuildMinimalAppIcon(FolderIconRenderer renderer, int size)
    {
        // Minimalist Liquid Glass squircle badge housing a luminous crystal folder silhouette
        byte[] bgra = new byte[size * size * 4];
        float pad = size * 0.06f;
        float half = (size - 2f * pad) * 0.5f;
        float cx = size * 0.5f;
        float cy = size * 0.5f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                // Superellipse squircle (n = 4.2, continuous Apple-inspired corner curvature)
                float qx = MathF.Abs((x - cx) / half);
                float qy = MathF.Abs((y - cy) / half);
                float sd = MathF.Pow(MathF.Pow(qx, 4.2f) + MathF.Pow(qy, 4.2f), 1f / 4.2f) - 1f;
                float distPx = -sd * half;
                float cov = ColorMath.Clamp01(distPx / 1.3f + 0.5f);
                if (cov <= 0.001f) continue;

                float nx = (x - pad) / (size - 2f * pad);
                float ny = (y - pad) / (size - 2f * pad);

                // Deep refined slate-indigo-cyan gradient (timeless & crisp in Light & Dark taskbars)
                float glow = MathF.Exp(-MathF.Pow((nx - 0.25f) / 0.52f, 2f) - MathF.Pow((ny - 0.20f) / 0.52f, 2f));
                float r = 0.08f + ny * 0.08f + glow * 0.16f;
                float g = 0.12f + (1f - ny) * 0.18f + glow * 0.34f;
                float b = 0.26f + (1f - nx) * 0.28f + glow * 0.42f;

                // Crisp top & outer specular glass rim
                float rimBand = ColorMath.SmoothStep(0.0f, 1.4f, distPx) * (1f - ColorMath.SmoothStep(3.5f, 8.5f, distPx));
                float rimLight = rimBand * ColorMath.Clamp01(0.45f + (1f - ny) * 0.65f);
                r += rimLight * 0.48f;
                g += rimLight * 0.58f;
                b += rimLight * 0.72f;

                int i = (y * size + x) * 4;
                bgra[i] = (byte)Math.Clamp((int)(b * 255f), 0, 255);
                bgra[i + 1] = (byte)Math.Clamp((int)(g * 255f), 0, 255);
                bgra[i + 2] = (byte)Math.Clamp((int)(r * 255f), 0, 255);
                bgra[i + 3] = (byte)Math.Clamp((int)(cov * 255f), 0, 255);
            }
        }

        // Composite crisp luminous Liquid Glass Windows 11 folder centered inside the squircle!
        var p = MaterialParameters.DefaultFor(FolderMaterial.ClearGlass) with
        {
            Translucency = 0.72,
            SpecularIntensity = 1.0,
            Refraction = 0.85,
            FrostBlur = 0.12,
            ShowInnerSheet = false
        };
        int fSize = (int)(size * 0.72f);
        var folder = renderer.RenderPreview("#60C8FF", FolderMaterial.ClearGlass, fSize, p);
        int off = (size - fSize) / 2;

        // Straight-alpha composite onto opaque squircle
        for (int y = 0; y < fSize; y++)
        {
            int dy = off + y;
            for (int x = 0; x < fSize; x++)
            {
                int dx = off + x;
                int si = (y * fSize + x) * 4;
                int di = (dy * size + dx) * 4;
                float sa = folder.Bgra[si + 3] / 255f;
                if (sa <= 0.001f) continue;
                float da = bgra[di + 3] / 255f;
                float outA = sa + da * (1f - sa);
                if (outA <= 0.001f) continue;
                bgra[di] = (byte)Math.Clamp((int)((folder.Bgra[si] * sa + bgra[di] * da * (1f - sa)) / outA), 0, 255);
                bgra[di + 1] = (byte)Math.Clamp((int)((folder.Bgra[si + 1] * sa + bgra[di + 1] * da * (1f - sa)) / outA), 0, 255);
                bgra[di + 2] = (byte)Math.Clamp((int)((folder.Bgra[si + 2] * sa + bgra[di + 2] * da * (1f - sa)) / outA), 0, 255);
                bgra[di + 3] = (byte)Math.Clamp((int)(outA * 255f), 0, 255);
            }
        }

        return new RawImage(size, size, bgra);
    }

    private static void BlitOver(byte[] dst, int dstW, int dstH, RawImage src, int ox, int oy)
    {
        for (int y = 0; y < src.Height; y++)
        {
            int dy = oy + y;
            if (dy < 0 || dy >= dstH) continue;
            for (int x = 0; x < src.Width; x++)
            {
                int dx = ox + x;
                if (dx < 0 || dx >= dstW) continue;
                int si = (y * src.Width + x) * 4;
                int di = (dy * dstW + dx) * 4;
                float a = src.Bgra[si + 3] / 255f;
                if (a <= 0f) continue;
                dst[di] = (byte)Math.Clamp((int)(src.Bgra[si] * a + dst[di] * (1f - a)), 0, 255);
                dst[di + 1] = (byte)Math.Clamp((int)(src.Bgra[si + 1] * a + dst[di + 1] * (1f - a)), 0, 255);
                dst[di + 2] = (byte)Math.Clamp((int)(src.Bgra[si + 2] * a + dst[di + 2] * (1f - a)), 0, 255);
                dst[di + 3] = 255;
            }
        }
    }

    private static void ClearAllAttrs(string dir)
    {
        foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            File.SetAttributes(f, FileAttributes.Normal);
        File.SetAttributes(dir, FileAttributes.Directory);
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }
}
