using RigMD.Application.Models;
using RigMD.Application.Services;

namespace RigMD.Tests.Application;

public class PerformanceBottleneckTests
{
    [Fact]
    public void SlowSystem_DetectsDiskIoBottleneck_WhenCpuRamAndDiskSpaceLookNormal()
    {
        var hw = ScannerEvidenceAuditTests.KnownReadings();
        hw.DiskIo = new DiskIoStatsDto
        {
            QuerySucceeded = true,
            BusiestDiskName = "0 C:",
            ActiveTimePercent = 94.0,
            AvgQueueLength = 3.2
        };

        var result = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "scenario",
            ScenarioId = "slow-system",
            Hardware = hw
        });

        Assert.Equal("OS performance degradation", result.DiagnosedCategory);
        Assert.Contains(result.Proof, p => p.MetricId == "disk_io_activity" && p.Status == "high");
        var recheck = new ResolutionService().CheckResolution(result.DiagnosedCategory, hw, scenarioId: "slow-system", diagnosisMode: "scenario");
        Assert.Equal("still_active", recheck.resolution_status);

        hw.DiskIo.ActiveTimePercent = 8.0;
        hw.DiskIo.AvgQueueLength = 0.1;
        var cleared = new ResolutionService().CheckResolution(result.DiagnosedCategory, hw, scenarioId: "slow-system", diagnosisMode: "scenario");
        Assert.Equal("resolved", cleared.resolution_status);
    }

    [Fact]
    public void SlowSystem_DetectsCpuClockThrottlingUnderLoad_WithoutFalseAlarmAtIdle()
    {
        var hw = ScannerEvidenceAuditTests.KnownReadings();
        hw.Cpu.MaxFrequencyMhz = 2400;
        hw.Cpu.FrequencyMhz = 400;
        hw.Cpu.UsagePercent = 45;

        var active = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "scenario",
            ScenarioId = "stuttering-freezing",
            Hardware = hw
        });

        Assert.Equal("OS performance degradation", active.DiagnosedCategory);
        Assert.Contains(active.Proof, p => p.MetricId == "cpu_clock_throttle" && p.Status == "high");
        Assert.Equal("still_active", new ResolutionService().CheckResolution(active.DiagnosedCategory, hw, scenarioId: "stuttering-freezing", diagnosisMode: "scenario").resolution_status);

        // Idle downclocking should not raise a clock-throttling false positive.
        hw.Cpu.UsagePercent = 12;
        var idle = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "scenario",
            ScenarioId = "stuttering-freezing",
            Hardware = hw
        });
        Assert.Equal("No Active Issue Detected", idle.DiagnosedCategory);
        Assert.DoesNotContain(idle.Proof, p => p.MetricId == "cpu_clock_throttle");
    }

    [Fact]
    public void SlowSystem_DetectsCommitLimitExhaustion_BeforePhysicalRamHitsThreshold()
    {
        var hw = ScannerEvidenceAuditTests.KnownReadings();
        hw.Ram.UsagePercent = 68;
        hw.Ram.CommittedGb = 15.0;
        hw.Ram.CommitLimitGb = 16.0;

        var result = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "scenario",
            ScenarioId = "slow-system",
            Hardware = hw
        });

        Assert.Contains(result.Proof, p => p.MetricId == "memory_commit" && p.Status == "high");
        Assert.NotEqual("No Active Issue Detected", result.DiagnosedCategory);
        Assert.Equal("still_active", new ResolutionService().CheckResolution(result.DiagnosedCategory, hw, scenarioId: "slow-system", diagnosisMode: "scenario").resolution_status);
    }

    [Fact]
    public void SlowSystem_FlagsPendingWindowsRestart_AndClearsWhenRebootNotPending()
    {
        var hw = ScannerEvidenceAuditTests.KnownReadings();
        hw.PendingRebootRequired = true;

        var result = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "scenario",
            ScenarioId = "slow-system",
            Hardware = hw
        });

        Assert.Equal("OS performance degradation", result.DiagnosedCategory);
        Assert.Contains(result.Proof, p => p.MetricId == "os_pending_reboot" && p.Status == "elevated");
        Assert.Equal("still_active", new ResolutionService().CheckResolution(result.DiagnosedCategory, hw, scenarioId: "slow-system", diagnosisMode: "scenario").resolution_status);

        hw.PendingRebootRequired = false;
        Assert.Equal("resolved", new ResolutionService().CheckResolution(result.DiagnosedCategory, hw, scenarioId: "slow-system", diagnosisMode: "scenario").resolution_status);
    }

    [Fact]
    public void StorageVolumePolicy_BuildDriveHealthTargets_ReturnsAllMappedDrivesForLiveChecks()
    {
        var drives = new List<StorageDriveDto>
        {
            new()
            {
                DiskIndex = 0,
                Model = "Healthy NVMe",
                SizeGb = 512,
                IsFailingSmart = false,
                Volumes = [new() { Drive = "C:", TotalGb = 512, UsagePercent = 45 }]
            }
        };

        var atRiskOnly = StorageVolumePolicy.BuildDriveHealthTargets(drives, onlyAtRisk: true);
        var liveTargets = StorageVolumePolicy.BuildDriveHealthTargets(drives, onlyAtRisk: false);

        Assert.Empty(atRiskOnly);
        var target = Assert.Single(liveTargets);
        Assert.Equal(0, target.Number);
        Assert.Equal("Healthy NVMe", target.Model);
        Assert.Equal(["C:"], target.Volumes);
    }
}
