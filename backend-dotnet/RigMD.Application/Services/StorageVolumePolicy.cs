using RigMD.Application.Models;

namespace RigMD.Application.Services;

internal sealed record StorageEvaluationResult(
    DiskVolumeDto? PrimaryVolume,
    DiskVolumeDto? TriggerVolume,
    double EffectiveUsagePercent,
    double? FreeGb,
    bool IsElevated);

/// <summary>
/// Shared storage evaluation policy used across AutomaticDiagnosisService and ResolutionService
/// so initial checks and follow-up rechecks prioritize the Windows system volume and avoid
/// false alarms from large secondary data drives with ample free space.
/// </summary>
internal static class StorageVolumePolicy
{
    public const double ElevatedUsagePercent = 80;
    public const double CriticalUsagePercent = 90;
    public const double SecondaryLowFreeSpaceGb = 25;

    public static DiskVolumeDto? GetPrimaryVolume(HardwareProfileDto hardware) =>
        hardware.AllDisks?.FirstOrDefault(IsSystemDrive)
        ?? hardware.AllDisks?.FirstOrDefault();

    public static StorageEvaluationResult Evaluate(HardwareProfileDto hardware)
    {
        var disks = hardware.AllDisks ?? [];
        var primary = GetPrimaryVolume(hardware);
        if (primary == null)
        {
            var fallbackUsage = hardware.StorageDrives?.FirstOrDefault()?.UsagePercent ?? 0;
            return new StorageEvaluationResult(
                null,
                null,
                fallbackUsage,
                null,
                fallbackUsage >= ElevatedUsagePercent);
        }

        if (primary.UsagePercent >= ElevatedUsagePercent)
        {
            return new StorageEvaluationResult(
                primary,
                primary,
                primary.UsagePercent,
                CalculateFreeGb(primary),
                true);
        }

        // Non-system volumes only trigger storage pressure when nearly exhausted in both % and GB.
        var tightSecondary = disks
            .Where(d => !ReferenceEquals(d, primary))
            .Where(IsSecondaryVolumeTight)
            .OrderByDescending(d => d.UsagePercent)
            .FirstOrDefault();

        if (tightSecondary != null)
        {
            return new StorageEvaluationResult(
                primary,
                tightSecondary,
                tightSecondary.UsagePercent,
                CalculateFreeGb(tightSecondary),
                true);
        }

        return new StorageEvaluationResult(
            primary,
            primary,
            primary.UsagePercent,
            CalculateFreeGb(primary),
            false);
    }

    public static bool IsSystemDrive(DiskVolumeDto volume) =>
        volume.Drive.Equals("C:\\", StringComparison.OrdinalIgnoreCase) ||
        volume.Drive.Equals("C:", StringComparison.OrdinalIgnoreCase) ||
        volume.Mountpoint.Equals("C:\\", StringComparison.OrdinalIgnoreCase) ||
        volume.Mountpoint.Equals("C:", StringComparison.OrdinalIgnoreCase);

    public static double? CalculateFreeGb(DiskVolumeDto volume)
    {
        if (volume.TotalGb <= 0)
            return null;
        if (volume.UsedGb >= 0 && volume.UsedGb <= volume.TotalGb)
            return Math.Round(volume.TotalGb - volume.UsedGb, 2);
        return Math.Round(volume.TotalGb * (1.0 - Math.Clamp(volume.UsagePercent, 0, 100) / 100.0), 2);
    }

    private static bool IsSecondaryVolumeTight(DiskVolumeDto volume)
    {
        if (volume.UsagePercent < CriticalUsagePercent)
            return false;
        var freeGb = CalculateFreeGb(volume);
        return freeGb is null or < SecondaryLowFreeSpaceGb;
    }
}
