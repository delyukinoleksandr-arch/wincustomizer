using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace WindowsCustomizer.Core.Widgets;

/// <summary>
/// Ultra-lightweight native Win32 telemetry service (zero WMI / PerformanceCounter overhead).
/// Shares a single snapshot across all active System, Disk, and Network widgets.
/// </summary>
public sealed class SystemTelemetryService
{
    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasCpuBaseline;

    private long _prevRxBytes, _prevTxBytes;
    private long _prevNetTickMs;

    private long _lastDiskTickMs;
    private List<DiskEntry> _cachedDisks = new();

    private readonly float[] _cpuHistory = new float[28];
    private int _histCursor;

    public TelemetrySnapshot Latest { get; private set; } = new();

    public TelemetrySnapshot Sample()
    {
        float cpu = SampleCpuPercent();
        _cpuHistory[_histCursor] = cpu;
        _histCursor = (_histCursor + 1) % _cpuHistory.Length;

        float[] orderedHist = new float[_cpuHistory.Length];
        for (int i = 0; i < _cpuHistory.Length; i++)
            orderedHist[i] = _cpuHistory[(_histCursor + i) % _cpuHistory.Length];

        var (ramPct, ramUsedGb, ramTotalGb) = SampleMemory();
        var (downBps, upBps) = SampleNetwork();
        var (hasBat, batPct, charging) = SampleBattery();

        long now = Environment.TickCount64;
        if (now - _lastDiskTickMs > 5000 || _cachedDisks.Count == 0)
        {
            _cachedDisks = SampleDisks();
            _lastDiskTickMs = now;
        }

        Latest = new TelemetrySnapshot
        {
            CpuPercent = cpu,
            CpuHistory = orderedHist,
            RamPercent = ramPct,
            RamUsedGb = ramUsedGb,
            RamTotalGb = ramTotalGb,
            NetDownBps = downBps,
            NetUpBps = upBps,
            HasBattery = hasBat,
            BatteryPercent = batPct,
            IsCharging = charging,
            Disks = _cachedDisks
        };
        return Latest;
    }

    public static List<string> GetAvailableDrives()
    {
        var list = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.IsReady && d.DriveType == DriveType.Fixed)
                    list.Add(d.Name);
            }
        }
        catch { }
        if (list.Count == 0) list.Add(@"C:\");
        return list;
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return "0 KB/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024) return $"{kb:0} KB/s";
        double mb = kb / 1024.0;
        if (mb < 100) return $"{mb:0.0} MB/s";
        return $"{mb:0} MB/s";
    }

    private float SampleCpuPercent()
    {
        try
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt)) return 0f;
            ulong idle = ToUInt64(idleFt);
            ulong kernel = ToUInt64(kernelFt);
            ulong user = ToUInt64(userFt);

            if (!_hasCpuBaseline)
            {
                _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
                _hasCpuBaseline = true;
                return 0f;
            }

            ulong dIdle = idle - _prevIdle;
            ulong dKernel = kernel - _prevKernel;
            ulong dUser = user - _prevUser;
            _prevIdle = idle; _prevKernel = kernel; _prevUser = user;

            ulong total = dKernel + dUser;
            if (total == 0) return 0f;
            double busy = (double)(total - dIdle) / total * 100.0;
            return (float)Math.Clamp(busy, 0.0, 100.0);
        }
        catch { return 0f; }
    }

    private static (float Percent, double UsedGb, double TotalGb) SampleMemory()
    {
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
                return (0f, 0, 0);
            double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
            return (Math.Clamp((float)mem.dwMemoryLoad, 0f, 100f), usedGb, totalGb);
        }
        catch { return (0f, 0, 0); }
    }

    private (double DownBps, double UpBps) SampleNetwork()
    {
        try
        {
            long rx = 0, tx = 0;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                try
                {
                    var stats = ni.GetIPStatistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                }
                catch { }
            }

            long now = Environment.TickCount64;
            if (_prevNetTickMs == 0)
            {
                _prevRxBytes = rx; _prevTxBytes = tx; _prevNetTickMs = now;
                return (0, 0);
            }

            double dtSec = Math.Max(0.25, (now - _prevNetTickMs) / 1000.0);
            double down = Math.Max(0, rx - _prevRxBytes) / dtSec;
            double up = Math.Max(0, tx - _prevTxBytes) / dtSec;
            _prevRxBytes = rx; _prevTxBytes = tx; _prevNetTickMs = now;
            return (down, up);
        }
        catch { return (0, 0); }
    }

    private static (bool HasBattery, int Percent, bool IsCharging) SampleBattery()
    {
        try
        {
            if (!GetSystemPowerStatus(out var sps)) return (false, 0, false);
            if ((sps.BatteryFlag & 128) != 0 || sps.BatteryLifePercent > 100) return (false, 0, false);
            bool charging = sps.ACLineStatus == 1 || (sps.BatteryFlag & 8) != 0;
            return (true, sps.BatteryLifePercent, charging);
        }
        catch { return (false, 0, false); }
    }

    private static List<DiskEntry> SampleDisks()
    {
        var list = new List<DiskEntry>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed || d.TotalSize <= 0) continue;
                    double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double usedGb = Math.Max(0, totalGb - freeGb);
                    float ratio = (float)Math.Clamp(usedGb / totalGb, 0.0, 1.0);
                    list.Add(new DiskEntry(d.Name, usedGb, totalGb, freeGb, ratio));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime, dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
}
