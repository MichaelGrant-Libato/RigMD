using RigMD.Application.Models;

namespace RigMD.Application.Services;

/// <summary>
/// Shared responsiveness bottleneck rules evaluated across AutomaticDiagnosisService
/// and ResolutionService so disk I/O stalls, CPU clock throttling, and commit-limit
/// exhaustion use identical thresholds on initial scans and follow-up rechecks.
/// </summary>
public static class PerformanceBottleneckPolicy
{
    public const double DiskBusyPercent = 85;
    public const double DiskQueueHigh = 2.0;
    public const double DiskQueueCritical = 4.0;
    public const double ThrottleClockRatio = 0.55;
    public const double ThrottleMinMaxClockMhz = 1500;
    public const double ThrottleMinCpuUsagePercent = 30;
    public const double CommitExhaustionPercent = 90;

    public static bool IsDiskIoBottleneck(DiskIoStatsDto? diskIo)
    {
        if (diskIo?.QuerySucceeded != true)
            return false;

        var active = diskIo.ActiveTimePercent ?? 0;
        var queue = diskIo.AvgQueueLength ?? 0;
        return (active >= DiskBusyPercent && queue >= DiskQueueHigh) || queue >= DiskQueueCritical;
    }

    public static bool IsClockThrottled(CpuStatsDto cpu)
    {
        if (cpu.UsageAvailable == false ||
            !double.IsFinite(cpu.UsagePercent) ||
            cpu.UsagePercent < ThrottleMinCpuUsagePercent)
        {
            return false;
        }

        if (!double.IsFinite(cpu.MaxFrequencyMhz) || cpu.MaxFrequencyMhz < ThrottleMinMaxClockMhz ||
            !double.IsFinite(cpu.FrequencyMhz) || cpu.FrequencyMhz <= 0)
        {
            return false;
        }

        return cpu.FrequencyMhz < cpu.MaxFrequencyMhz * ThrottleClockRatio;
    }

    public static double? GetCommitUsagePercent(MemoryStatsDto ram)
    {
        if (ram.UsageAvailable == false ||
            ram.CommitLimitGb is not { } commitLimit ||
            ram.CommittedGb is not { } committed ||
            !double.IsFinite(commitLimit) || commitLimit <= 0 ||
            !double.IsFinite(committed) || committed <= 0)
        {
            return null;
        }

        return Math.Clamp((committed / commitLimit) * 100.0, 0, 100);
    }

    public static bool IsCommitExhausted(MemoryStatsDto ram) =>
        GetCommitUsagePercent(ram) >= CommitExhaustionPercent;
}
