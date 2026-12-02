using RigMD.Application.Models;
using RigMD.Application.Services;

namespace RigMD.Tests.Application;

public class StorageAndNetworkAccuracyTests
{
    [Fact]
    public void SecondaryLargeDataDriveAt84Percent_DoesNotFalselyTriggerStorageAlert()
    {
        var hardware = ScannerEvidenceAuditTests.KnownReadings();
        hardware.AllDisks =
        [
            new() { Drive = "C:\\", Mountpoint = "C:\\", TotalGb = 500, UsedGb = 200, UsagePercent = 40 },
            new() { Drive = "D:\\", Mountpoint = "D:\\", TotalGb = 2000, UsedGb = 1680, UsagePercent = 84 }
        ];

        var componentResult = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "component",
            ComponentIds = ["storage"],
            Hardware = hardware
        });

        Assert.Equal("No Active Issue Detected", componentResult.DiagnosedCategory);
        Assert.Contains(componentResult.Proof, p => p.MetricId == "storage_usage_C:" && p.Value == "40% used" && p.Status == "normal");

        var fullResult = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "full",
            Hardware = hardware
        });

        Assert.NotEqual("Elevated Storage Utilization", fullResult.DiagnosedCategory);
        Assert.DoesNotContain(fullResult.Proof, p => p.MetricId.StartsWith("storage_usage") && p.Status == "high");
    }

    [Fact]
    public void SecondaryDriveCriticallyLowOnFreeSpace_StillTriggersStorageAlert()
    {
        var hardware = ScannerEvidenceAuditTests.KnownReadings();
        hardware.AllDisks =
        [
            new() { Drive = "C:\\", Mountpoint = "C:\\", TotalGb = 500, UsedGb = 200, UsagePercent = 40 },
            new() { Drive = "D:\\", Mountpoint = "D:\\", DiskIndex = 1, TotalGb = 200, UsedGb = 190, UsagePercent = 95 }
        ];
        hardware.StorageDrives.Add(new() { DiskIndex = 1, Type = "HDD" });

        var result = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "full",
            Hardware = hardware
        });

        Assert.Equal("Elevated Storage Utilization", result.DiagnosedCategory);
        var proof = Assert.Single(result.Proof, p => p.MetricId == "storage_usage_D:");
        Assert.Equal("95% used", proof.Value);
        Assert.Equal("high", proof.Status);
        Assert.Contains("volume D: (HDD)", proof.Meaning);

        var original = new object[] { new { metric_id = proof.MetricId, label = proof.Label, status = proof.Status } };
        hardware.AllDisks[1].UsedGb = 100;
        hardware.AllDisks[1].UsagePercent = 50;
        var recheck = new ResolutionService().CheckResolution(result.DiagnosedCategory, hardware,
            componentIds: "[\"storage\"]", originalProof: original);
        Assert.Equal("resolved", recheck.resolution_status);
        Assert.Contains("Storage space (D:): no longer detected", recheck.resolution_summary);

        hardware.AllDisks.RemoveAt(1);
        var disconnected = new ResolutionService().CheckResolution(result.DiagnosedCategory, hardware,
            componentIds: "[\"storage\"]", originalProof: original);
        Assert.Equal("needs_recheck", disconnected.resolution_status);
    }

    [Fact]
    public void FullScan_Prioritizes93PercentSystemStorageOverMissingDriverCode28_WhileKeepingBothVisible()
    {
        var hardware = ScannerEvidenceAuditTests.KnownReadings();
        hardware.AllDisks =
        [
            new() { Drive = "C:\\", Mountpoint = "C:\\", TotalGb = 954, UsedGb = 887, UsagePercent = 93 }
        ];
        hardware.DeviceErrors =
        [
            new()
            {
                Name = "PCI Device",
                DeviceId = @"PCI\VEN_8086&DEV_A840&SUBSYS_231417AA\3&11583659&0&A0",
                PnpClass = "",
                ErrorCode = 28
            }
        ];

        var result = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "full",
            Hardware = hardware
        });

        Assert.Equal("Elevated Storage Utilization", result.DiagnosedCategory);
        Assert.Contains("critically low (90%+ used)", result.RecommendedNextStep, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.Proof, p => p.MetricId == "storage_usage_C:" && p.Status == "high" && p.Meaning.Contains("Critically low free space", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Proof, p => p.Label == "PCI Device" && p.Status == "high");
    }

    [Theory]
    [InlineData(true, "No Active Issue Detected", "info", "resolved")]
    [InlineData(false, "Network issue", "high", "still_active")]
    [InlineData(null, "Network issue", "high", "still_active")]
    public void IcmpBlockedNetwork_IsNotFalsePositiveWhenDnsAndHttpsSucceed(
        bool? httpsReachable,
        string expectedCategory,
        string expectedLossStatus,
        string expectedResolutionStatus)
    {
        var hardware = ScannerEvidenceAuditTests.KnownReadings();
        hardware.Network.PingLatencyMs = null;
        hardware.Network.PacketLossPercent = 100;
        hardware.Network.HttpsReachable = httpsReachable;

        var diagnosis = new AutomaticDiagnosisService().Diagnose(new AutomaticDiagnosisInput
        {
            Mode = "component",
            ComponentIds = ["network"],
            Hardware = hardware
        });

        Assert.Equal(expectedCategory, diagnosis.DiagnosedCategory);
        Assert.Contains(diagnosis.Proof, p => p.MetricId == "network_loss" && p.Status == expectedLossStatus);

        var recheck = new ResolutionService().CheckResolution("Network issue", hardware, componentIds: "[\"network\"]");
        Assert.Equal(expectedResolutionStatus, recheck.resolution_status);
    }
}
