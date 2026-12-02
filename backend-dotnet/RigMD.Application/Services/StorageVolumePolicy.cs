using RigMD.Application.Models;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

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

    public static string? DiskIdentity(string? uniqueId) => string.IsNullOrWhiteSpace(uniqueId) ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uniqueId.Trim().ToUpperInvariant())));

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
            var fallbackUsage = storageDrives?.Select(drive => drive.UsagePercent)
                .FirstOrDefault(usage => usage is >= 0 and <= 100) ?? 0;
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

    private static string? DriveLetter(string? value) => value?.TrimEnd('\\') is { Length: 2 } drive &&
        char.IsAsciiLetter(drive[0]) && drive[1] == ':' ? drive.ToUpperInvariant() : null;

    private static string? VolumeLetter(DiskVolumeDto volume) => DriveLetter(volume.Drive) ?? DriveLetter(volume.Mountpoint);

    public static bool IsSystemDrive(DiskVolumeDto volume) =>
        DriveLetter(Path.GetPathRoot(Environment.SystemDirectory)) is { } windowsDrive && VolumeLetter(volume) == windowsDrive;

    internal static bool IsUsageMetric(string metric) => metric == "storage_usage" ||
        metric.StartsWith("storage_usage_", StringComparison.Ordinal);

    internal static string DescribeVolume(HardwareProfileDto hardware, DiskVolumeDto? volume)
    {
        if (volume == null || VolumeLetter(volume) is not { } letter) return "the measured storage";
        var physical = volume.DiskIndex.HasValue
            ? hardware.StorageDrives.FirstOrDefault(drive => drive.DiskIndex == volume.DiskIndex)
            : null;
        return string.IsNullOrWhiteSpace(physical?.Type) || physical.Type == "Unknown"
            ? $"volume {letter}" : $"volume {letter} ({physical.Type})";
    }

    internal static AutomaticDiagnosisProof UsageProof(HardwareProfileDto hardware, StorageEvaluationResult evaluation, string? metric = null)
    {
        var volume = evaluation.TriggerVolume;
        var letter = volume == null ? null : VolumeLetter(volume);
        var measured = evaluation.EffectiveUsagePercent is >= 0 and <= 100 &&
            (volume is { TotalGb: > 0 } || volume == null && hardware.StorageDrives.Any(drive => drive.UsagePercent is >= 0 and <= 100));
        var description = DescribeVolume(hardware, volume);
        var free = volume != null && evaluation.FreeGb is { } gb ? $" ({gb:0.#} GB free of {volume.TotalGb:0.#} GB)" : "";
        return new()
        {
            MetricId = metric ?? (letter != null ? "storage_usage_" + letter : measured ? "storage_usage_unidentified" : "storage_usage"),
            Label = letter == null ? "Storage space" : $"Storage space ({letter})",
            Value = measured ? evaluation.EffectiveUsagePercent.ToString("0.#", CultureInfo.InvariantCulture) + "% used" : "Unavailable",
            Status = !measured ? "unknown" : evaluation.IsElevated ? "high" : "normal",
            Meaning = $"Space used on {description}{free}. " +
                (evaluation.IsElevated && evaluation.EffectiveUsagePercent >= CriticalUsagePercent
                    ? "Critically low free space can slow Windows updates, paging, and temporary files. " : "") +
                "Space use is separate from drive health."
        };
    }

    internal static AutomaticDiagnosisProof? RecheckVolume(HardwareProfileDto hardware, string metric)
    {
        const string prefix = "storage_usage_";
        if (!metric.StartsWith(prefix, StringComparison.Ordinal) || DriveLetter(metric[prefix.Length..]) is not { } letter)
            return null;
        var matches = hardware.AllDisks.Where(volume => VolumeLetter(volume) == letter).Take(2).ToArray();
        if (matches.Length != 1) return new()
        {
            MetricId = metric, Label = $"Storage space ({letter})", Value = "Unavailable", Status = "unknown",
            Meaning = "The volume from the original check could not be identified in the current readings."
        };
        var volume = matches[0];
        return UsageProof(hardware, new(null, volume, volume.UsagePercent, CalculateFreeGb(volume),
            IsSystemDrive(volume) ? volume.UsagePercent >= ElevatedUsagePercent : IsSecondaryVolumeTight(volume)), metric);
    }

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
                onlyAtRisk ? item.ElevatedVolumes : item.AllVolumes,
                item.Drive.HealthIdentity,
                item.Drive.Type))
            .ToArray();
}
