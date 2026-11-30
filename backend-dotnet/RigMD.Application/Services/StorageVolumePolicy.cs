using RigMD.Application.Models;

namespace RigMD.Application.Services;

public sealed record StorageEvaluationResult(
    DiskVolumeDto? PrimaryVolume,
    DiskVolumeDto? TriggerVolume,
    double EffectiveUsagePercent,
    double? FreeGb,
    bool IsElevated);

/// <summary>
/// Shared storage evaluation policy used across AutomaticDiagnosisService, ResolutionService,
/// and diagnostic tools so checks prioritize the Windows system volume and avoid false alarms
/// from large secondary data drives with ample free space.
/// </summary>
public static class StorageVolumePolicy
{
    public const double ElevatedUsagePercent = 80;
    public const double CriticalUsagePercent = 90;
    public const double SecondaryLowFreeSpaceGb = 25;

    public static DiskVolumeDto? GetPrimaryVolume(HardwareProfileDto hardware) =>
        GetPrimaryVolume(hardware.AllDisks);

    public static DiskVolumeDto? GetPrimaryVolume(IEnumerable<DiskVolumeDto>? allDisks)
    {
        var disks = allDisks as IReadOnlyList<DiskVolumeDto> ?? allDisks?.ToList() ?? [];
        return disks.FirstOrDefault(IsSystemDrive) ?? disks.FirstOrDefault();
    }

    public static StorageEvaluationResult Evaluate(HardwareProfileDto hardware) =>
        Evaluate(hardware.AllDisks, hardware.StorageDrives);

    public static StorageEvaluationResult Evaluate(
        IEnumerable<DiskVolumeDto>? allDisks,
        IEnumerable<StorageDriveDto>? storageDrives = null)
    {
        var disks = allDisks as IReadOnlyList<DiskVolumeDto> ?? allDisks?.ToList() ?? [];
        var primary = GetPrimaryVolume(disks);
        if (primary == null)
        {
            var fallbackUsage = storageDrives?.FirstOrDefault()?.UsagePercent ?? 0;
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

    public static IReadOnlyList<DriveHealthTarget> BuildDriveHealthTargets(
        IEnumerable<StorageDriveDto>? drives,
        bool onlyAtRisk = true) =>
        (drives ?? Enumerable.Empty<StorageDriveDto>())
            .Where(drive => drive is not null && drive.DiskIndex >= 0 && drive.SizeGb > 0 && !string.IsNullOrWhiteSpace(drive.Model))
            .Select(drive => new
            {
                Drive = drive,
                ElevatedVolumes = (drive.Volumes ?? [])
                    .Where(volume => volume is not null && volume.TotalGb > 0 &&
                        volume.UsagePercent is >= ElevatedUsagePercent and <= 100 &&
                        !string.IsNullOrWhiteSpace(volume.Drive))
                    .Select(volume => volume.Drive)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                AllVolumes = (drive.Volumes ?? [])
                    .Where(volume => volume is not null && !string.IsNullOrWhiteSpace(volume.Drive))
                    .Select(volume => volume.Drive)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            })
            .Where(item => !onlyAtRisk || item.Drive.IsFailingSmart || item.ElevatedVolumes.Length > 0)
            .Select(item => new DriveHealthTarget(
                item.Drive.DiskIndex!.Value,
                item.Drive.Model,
                item.Drive.SizeGb,
                onlyAtRisk ? item.ElevatedVolumes : item.AllVolumes))
            .ToArray();
}
