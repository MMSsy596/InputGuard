using System.Runtime.InteropServices;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

public readonly record struct SystemHealthSnapshot(
    int CpuPercent,
    int RamPercent,
    double UsedRamGb,
    double TotalRamGb,
    int BatteryPercent,
    bool IsCharging,
    bool HasBattery);

/// <summary>
/// Ultra-fast (~2 microsecond, 0 allocation) OS kernel sampler using GetSystemTimes + GlobalMemoryStatusEx + GetSystemPowerStatus.
/// Never touches WMI or PerformanceCounter. Invoked ONLY when a System Health widget is actively visible.
/// </summary>
public sealed class LightweightTelemetrySampler
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasBaseline;
    private int _lastCpuPercent;

    public SystemHealthSnapshot Sample(bool includeSystem = true, bool includeBattery = true)
    {
        int cpuPct = _lastCpuPercent;
        if (includeSystem && NativeMethods.GetSystemTimes(out ulong curIdle, out ulong curKernel, out ulong curUser))
        {
            if (_hasBaseline)
            {
                cpuPct = ThemePaletteCatalog.ComputeCpuUsagePercent(
                    _prevIdle,
                    _prevKernel,
                    _prevUser,
                    curIdle,
                    curKernel,
                    curUser);
                _lastCpuPercent = cpuPct;
            }

            _prevIdle = curIdle;
            _prevKernel = curKernel;
            _prevUser = curUser;
            _hasBaseline = true;
        }

        int ramPct = 0;
        double usedGb = 0;
        double totalGb = 0;
        var mem = new NativeMethods.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>() };
        if (includeSystem && NativeMethods.GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
        {
            ramPct = Math.Clamp((int)mem.dwMemoryLoad, 0, 100);
            totalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
            usedGb = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0), 1);
        }

        int batPct = 100;
        bool charging = true;
        bool hasBat = false;
        if (includeBattery && NativeMethods.GetSystemPowerStatus(out var pwr))
        {
            hasBat = (pwr.BatteryFlag & 128) == 0 && pwr.BatteryLifePercent <= 100;
            batPct = hasBat ? pwr.BatteryLifePercent : 100;
            charging = pwr.ACLineStatus == 1;
        }

        return new SystemHealthSnapshot(cpuPct, ramPct, usedGb, totalGb, batPct, charging, hasBat);
    }
}
