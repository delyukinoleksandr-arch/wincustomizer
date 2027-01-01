using System.Runtime.InteropServices;
using WindowsCustomizer.Core.Models;

namespace WindowsCustomizer.Core.Performance;

/// <summary>
/// Auto-detects low-end ("potato") PCs so animations, blur downscale ratios, and
/// background caches stay snappy everywhere without sacrificing visuals on fast rigs.
/// </summary>
public static class PerformanceProfile
{
    private static readonly Lazy<bool> DetectedLowEnd = new(DetectIsLowEnd);

    public static bool IsLowEndHardware => DetectedLowEnd.Value;

    public static bool IsLowEndEffective(PerformanceMode mode) => mode switch
    {
        PerformanceMode.LowEnd => true,
        PerformanceMode.Quality => false,
        _ => DetectedLowEnd.Value
    };

    private static bool DetectIsLowEnd()
    {
        try
        {
            int cores = Environment.ProcessorCount;
            double ramGb = GetTotalRamGb();
            return cores <= 4 || (ramGb > 0 && ramGb <= 6.5);
        }
        catch { return false; }
    }

    private static double GetTotalRamGb()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0) return 0;
        return mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
