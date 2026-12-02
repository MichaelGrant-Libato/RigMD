using RigMD.Application.Models;

namespace RigMD.Application.Services;

// Describes collected evidence, never a probability of a hardware fault or a root cause.
internal static class ReadingEvidence
{
    public const string RuleVersion = "windows-review-v2";
    public static string Version(string metric) => StorageVolumePolicy.IsUsageMetric(metric) ? "windows-storage-v3" : RuleVersion;
    public static string Kind(string metric, string status) => status == "unknown" ? "unavailable"
        : metric is "application_crash_history" or "system_crash_history" ? "event_log"
        : metric.StartsWith("device_error_", StringComparison.Ordinal) || metric is "graphics_devices" or "display_count" or "storage_health" or "cpu_throttling" or "cpu_clock_throttle" or "os_pending_reboot" or "memory_app_warning" ? "reported_status"
        : metric is "cpu_usage" or "memory_usage" or "memory_commit" or "disk_io_activity" or "cpu_temperature" or "gpu_temperature" or "battery_charge" || metric.StartsWith("network_", StringComparison.Ordinal) || StorageVolumePolicy.IsUsageMetric(metric) ? "measurement"
        : "context";

    public static string Coverage(IReadOnlyList<AutomaticDiagnosisProof> proof)
    {
        var available = proof.Any(p => p.EvidenceKind is "measurement" or "event_log" or "reported_status");
        var missing = proof.Any(p => p.Status == "unknown");
        return missing ? available ? "Partial" : "Unavailable" : available ? "Available" : "ContextOnly";
    }
}
