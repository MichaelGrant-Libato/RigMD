using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RigMD.Application.Contracts.Ai;
using RigMD.Domain.Rules;

namespace RigMD.Infrastructure.Ai;

public class OfflineAiExplainer : IAiExplainer
{
    public async Task<DiagnosticExplanation> GenerateExplanationWithSourceAsync(DiagnosticResult result, DiagnosticSymptomPayload symptomPayload)
        => new(await GenerateExplanationAsync(result, symptomPayload), "local");

    public Task<string> GenerateExplanationAsync(DiagnosticResult result, DiagnosticSymptomPayload symptomPayload)
    {
        var category = result.DiagnosedCategory ?? string.Empty;
        if (category.Equals("No active issue detected", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(BuildNoIssueExplanation(result.Proof));

        if (category.Equals("Component not present", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult("The selected hardware component was not detected on this device during a completed Windows check. No repair or adjustment is needed.");

        return Task.FromResult(
            BuildPlainExplanation(
                category,
                result.ConfidenceLabel,
                result.Evidence,
                result.AllLiveProof.Count > 0 ? result.AllLiveProof : result.Proof));
    }

    private string BuildNoIssueExplanation(List<DiagnosticProofItem> proof)
    {
        var normalItems = proof
            .Where(p => p.Status.Equals("normal", StringComparison.OrdinalIgnoreCase) ||
                        p.Status.Equals("observed", StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{p.Label} is {p.Value}")
            .ToList();

        var detail = normalItems.Any()
            ? string.Join(", ", normalItems.Take(4))
            : "no detailed measurements were recorded";

        return $"No warning was found in the readings checked at this time ({detail}). This does not establish overall hardware health or rule out an intermittent problem. Recheck if symptoms return.";
    }

    private string BuildPlainExplanation(
        string category,
        string confidenceLabel,
        List<DiagnosticEvidenceItem> evidence,
        List<DiagnosticProofItem> proof)
    {
        var cat = category.ToLowerInvariant();
        var liveFindings = new List<string>();

        DiagnosticProofItem? FindProof(params string[] labels) =>
            proof.FirstOrDefault(x =>
                labels.Any(l => x.Label.Contains(l, StringComparison.OrdinalIgnoreCase)));

        bool HasPressure(params string[] labels) =>
            proof.Any(x =>
                labels.Any(l => x.Label.Contains(l, StringComparison.OrdinalIgnoreCase)) &&
                (x.Status.Equals("elevated", StringComparison.OrdinalIgnoreCase) ||
                 x.Status.Equals("high", StringComparison.OrdinalIgnoreCase) ||
                 x.Status.Equals("still needs attention", StringComparison.OrdinalIgnoreCase)));

        string ProofValue(params string[] labels) =>
            FindProof(labels)?.Value ?? string.Empty;

        var cpuVal = ProofValue("CPU load", "Processor (CPU)");
        var cpuTempVal = ProofValue("Processor temperature", "CPU temperature");
        var gpuTempVal = ProofValue("Graphics temperature", "GPU temperature");
        var ramVal = ProofValue("RAM usage", "Physical Memory (RAM)");
        var storageVal = ProofValue("Storage space", "Storage usage", "Storage & S.M.A.R.T.");
        var driveHealthVal = ProofValue("Drive-health warnings", "Storage health");
        var gpuVal = ProofValue("Graphics & Drivers");
        var dnsVal = ProofValue("Website address lookup");
        var latencyVal = ProofValue("Connection test latency", "Network Connectivity");
        var lossVal = ProofValue("Connection test replies lost");
        var batteryVal = ProofValue("Battery & Power State", "Battery");

        if (cat.Contains("application crash"))
        {
            var appCrashVal = ProofValue("Application crash records");
            if (!string.IsNullOrEmpty(appCrashVal)) liveFindings.Add($"application crash records: {appCrashVal}");
            if (!string.IsNullOrEmpty(cpuVal)) liveFindings.Add($"CPU is at {cpuVal}");
            if (!string.IsNullOrEmpty(ramVal)) liveFindings.Add($"RAM is at {ramVal}");
        }
        else if (cat.Contains("system crash") || cat.Contains("stop error"))
        {
            var sysCrashVal = ProofValue("System crash or unexpected restart records");
            if (!string.IsNullOrEmpty(sysCrashVal)) liveFindings.Add($"system stability records: {sysCrashVal}");
            if (!string.IsNullOrEmpty(gpuVal)) liveFindings.Add($"device status: {gpuVal}");
        }
        else if (cat.Contains("os performance") || cat.Contains("memory") || cat.Contains("resource exhaustion"))
        {
            if (HasPressure("CPU load", "Processor (CPU)") && !string.IsNullOrEmpty(cpuVal))
                liveFindings.Add($"CPU load is {cpuVal}");
            if (!string.IsNullOrEmpty(ramVal))
                liveFindings.Add($"RAM usage is {ramVal}");
            if (HasPressure("Browser workload"))
                liveFindings.Add($"browser workload is {ProofValue("Browser workload")}");
            if (HasPressure("Storage space", "Storage usage", "Storage & S.M.A.R.T.") && !string.IsNullOrEmpty(storageVal))
                liveFindings.Add($"storage is {storageVal}");
        }
        else if (cat.Contains("boot") || cat.Contains("startup"))
        {
            if (!string.IsNullOrEmpty(storageVal)) liveFindings.Add($"storage is {storageVal}");
            if (!string.IsNullOrEmpty(ramVal)) liveFindings.Add($"RAM usage is {ramVal}");
        }
        else if (cat.Contains("storage"))
        {
            if (!string.IsNullOrEmpty(storageVal)) liveFindings.Add($"storage capacity is {storageVal}");
            if (!string.IsNullOrEmpty(driveHealthVal)) liveFindings.Add($"drive health check: {driveHealthVal}");
        }
        else if (cat.Contains("thermal") || cat.Contains("cpu"))
        {
            if (!string.IsNullOrEmpty(cpuVal)) liveFindings.Add($"CPU load is {cpuVal}");
            if (!string.IsNullOrEmpty(cpuTempVal)) liveFindings.Add($"CPU temperature is {cpuTempVal}");
            if (!string.IsNullOrEmpty(gpuTempVal)) liveFindings.Add($"GPU temperature is {gpuTempVal}");
            var game = ProofValue("Game or launcher process");
            if (!string.IsNullOrEmpty(game) && game != "None detected")
                liveFindings.Add($"active workload detected: {game}");
        }
        else if (cat.Contains("device status") || cat.Contains("driver") || cat.Contains("display"))
        {
            var flaggedDevices = proof
                .Where(p => p.Status.Equals("high", StringComparison.OrdinalIgnoreCase) &&
                            p.Value.Contains("Device Manager code", StringComparison.OrdinalIgnoreCase))
                .Select(p => $"{p.Label} ({p.Value})")
                .ToList();
            if (flaggedDevices.Count > 0)
                liveFindings.Add(string.Join(", ", flaggedDevices.Take(3)));
            else if (!string.IsNullOrEmpty(gpuVal))
                liveFindings.Add($"device status shows {gpuVal}");
        }
        else if (cat.Contains("network"))
        {
            if (!string.IsNullOrEmpty(dnsVal)) liveFindings.Add($"address lookup: {dnsVal}");
            if (!string.IsNullOrEmpty(latencyVal)) liveFindings.Add($"latency: {latencyVal}");
            if (!string.IsNullOrEmpty(lossVal)) liveFindings.Add($"packet loss: {lossVal}");
        }
        else if (cat.Contains("battery"))
        {
            if (!string.IsNullOrEmpty(batteryVal)) liveFindings.Add($"battery state is {batteryVal}");
        }
        else if (cat.Contains("unavailable"))
        {
            var missingLabels = proof
                .Where(p => p.Status.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Label)
                .ToList();
            if (missingLabels.Count > 0)
                liveFindings.Add($"unavailable or unassessed checks: {string.Join(", ", missingLabels.Take(4))}");
        }

        string reason;
        if (liveFindings.Any())
        {
            reason = string.Join(", ", liveFindings);
        }
        else if (proof.Any())
        {
            reason = string.Join(", ", proof.Take(3).Select(p => $"{p.Label}: {p.Value}"));
        }
        else if (evidence.Any())
        {
            reason = string.Join(", ", evidence.Take(3).Select(e => $"{e.Label}: {e.Value}"));
        }
        else
        {
            reason = "your selected check points to this area";
        }

        string intro;
        if (cat.Contains("application crash"))
        {
            intro = "When individual programs freeze or close unexpectedly, the details are recorded in Windows Reliability Monitor and Application Event Logs rather than live CPU or RAM percentages alone.";
        }
        else if (cat.Contains("system crash") || cat.Contains("stop error"))
        {
            intro = "Unexpected restarts, display driver resets, or stop errors point to events recorded in Windows System Logs that need driver or stability review.";
        }
        else if (cat.Contains("memory pressure") || cat.Contains("high memory") || cat.Contains("resource exhaustion"))
        {
            intro = HasPressure("RAM usage", "Physical Memory (RAM)")
                ? "Running apps exceeded RigMD's memory review threshold. This reading alone does not establish paging, a memory leak, or faulty RAM."
                : "An application memory warning needs review separately from the total RAM usage. This does not establish a memory leak or faulty RAM.";
        }
        else if (cat.Contains("elevated cpu"))
        {
            intro = "Your processor is handling heavy active work from running apps or background tasks.";
        }
        else if (cat.Contains("os performance"))
        {
            intro = HasPressure("Storage space", "Storage usage", "Storage & S.M.A.R.T.")
                ? "System responsiveness can suffer when memory, CPU, or main storage space run near RigMD's review thresholds."
                : "System responsiveness can suffer when active apps or background tasks place sustained pressure on CPU or memory.";
        }
        else if (cat.Contains("storage health"))
        {
            intro = "Windows reported a drive-health warning for your storage device; back up important files before making system changes.";
        }
        else if (cat.Contains("storage"))
        {
            intro = HasPressure("Storage space", "Storage usage")
                ? "Available space on a monitored volume crossed RigMD's storage review threshold, which can hinder Windows updates and caching."
                : "This check focused on your storage capacity and Windows drive-health status.";
        }
        else if (cat.Contains("device status") || cat.Contains("driver conflict"))
        {
            var hasCode28 = proof.Any(p => p.Value.Contains("code 28", StringComparison.OrdinalIgnoreCase));
            intro = hasCode28
                ? "Windows Device Manager shows a device without an installed driver (Code 28). Check Windows Optional Updates or your PC maker's drivers rather than assuming a hardware defect."
                : "Windows Device Manager reported a non-zero status code for one or more devices; review the exact code before applying changes.";
        }
        else if (cat.Contains("boot") || cat.Contains("startup"))
        {
            intro = "Startup duration depends on launch programs, background services, and boot drive readiness; startup entries alone do not time how long Windows takes to sign in.";
        }
        else if (cat.Contains("display"))
        {
            intro = "This check reviewed graphics adapter status, Device Manager codes, and reported displays.";
        }
        else if (cat.Contains("thermal"))
        {
            intro = "Measured temperatures or heat-throttling indicators reached RigMD's thermal review threshold; verify airflow, vents, and cooling limits.";
        }
        else if (cat.Contains("network"))
        {
            intro = "This check examined your network adapter, website address lookup (DNS), reachability, and Wi-Fi signal readings.";
        }
        else if (cat.Contains("battery"))
        {
            intro = "Battery charge dropped to RigMD's low-charge review level while unplugged; connect power and review battery wear separately if drain continues.";
        }
        else if (cat.Contains("unavailable"))
        {
            intro = "Some measurements required for this check could not be verified or confirmed by Windows, so no healthy verdict was inferred.";
        }
        else
        {
            intro = "RigMD evaluated the live readings for your selected check.";
        }

        var coverage = confidenceLabel.ToLowerInvariant() switch
        {
            "available" => "Readings were available for the items checked.",
            "partial" => "Some readings were unavailable; review unverified items separately.",
            "unavailable" => "The required readings were unavailable.",
            "contextonly" => "Only contextual hardware details were available.",
            "notapplicable" => "This check does not apply to the detected hardware.",
            _ => "Threshold alerts indicate items to review, not a confirmed hardware failure."
        };
        return $"{intro} Scan readings: {reason}. {coverage} Review the recommended next steps before approving any change.";
    }
}
