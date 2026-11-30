using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using RigMD.Api.Controllers;
using RigMD.Application.Contracts.Providers;
using RigMD.Application.Models;

namespace RigMD.Tests.Api;

public class HardwareControllerTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void NetworkQueryAndRouteFailuresRemainDistinctFromAHealthyConnection(bool collected, bool adapter)
    {
        var profile = new HardwareProfileDto { Network = new() { QuerySucceeded = collected, HasActiveAdapter = adapter } };
        var response = Assert.IsType<OkObjectResult>(new HardwareController(new StubProfileService(profile)).GetLiveHardware());
        var network = JsonSerializer.SerializeToElement(response.Value).GetProperty("network");
        Assert.Equal(collected, network.GetProperty("query_succeeded").GetBoolean());
        Assert.Equal(adapter, network.GetProperty("has_active_adapter").GetBoolean());
        Assert.False(network.GetProperty("dns_resolution_succeeded").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UsageSamplingFailure_IsNull_NotMeasuredZero(bool available)
    {
        var profile = new HardwareProfileDto();
        profile.Cpu.UsageAvailable = available;
        profile.Ram.UsageAvailable = available;
        var result = Assert.IsType<OkObjectResult>(new HardwareController(new StubProfileService(profile)).GetLiveHardware());
        var data = JsonSerializer.SerializeToElement(result.Value);
        foreach (var key in new[] { "cpu", "ram" })
        {
            var usage = data.GetProperty(key).GetProperty("usage_percent");
            Assert.Equal(available ? JsonValueKind.Number : JsonValueKind.Null, usage.ValueKind);
            if (available) Assert.Equal(0, usage.GetDouble());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveHardware_PreservesCpuTemperatureProvenanceAndUnavailableValues(bool hasReading)
    {
        var capturedAt = new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);
        var profile = new HardwareProfileDto();
        profile.Cpu.SetTemperatureReading(hasReading
            ? new CpuTemperatureReading(61.5, @"root\LibreHardwareMonitor", "/intelcpu/0/temperature/1", capturedAt)
            : null);
        var controller = new HardwareController(new StubProfileService(profile));

        var result = Assert.IsType<OkObjectResult>(controller.GetLiveHardware());
        var cpu = JsonSerializer.SerializeToElement(result.Value).GetProperty("cpu");

        if (hasReading)
        {
            Assert.Equal(61.5, cpu.GetProperty("temperature_celsius").GetDouble());
            Assert.Equal(@"root\LibreHardwareMonitor", cpu.GetProperty("temperature_source").GetString());
            Assert.Equal("/intelcpu/0/temperature/1", cpu.GetProperty("temperature_sensor_identifier").GetString());
            Assert.Equal(capturedAt, cpu.GetProperty("temperature_captured_at_utc").GetDateTimeOffset());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, cpu.GetProperty("temperature_celsius").ValueKind);
            Assert.Equal("Unavailable", cpu.GetProperty("temperature_source").GetString());
            Assert.Equal(JsonValueKind.Null, cpu.GetProperty("temperature_sensor_identifier").ValueKind);
            Assert.Equal(JsonValueKind.Null, cpu.GetProperty("temperature_captured_at_utc").ValueKind);
        }
    }

    [Fact]
    public void LiveHardware_EnrichesDeviceErrorsWithCategoryMeaningAndVendorHint()
    {
        var profile = new HardwareProfileDto
        {
            DeviceErrorsAvailable = true,
            DeviceErrors =
            [
                new DeviceErrorDto
                {
                    Name = "PCI Device",
                    DeviceId = @"PCI\VEN_8086&DEV_A840&SUBSYS_231417AA\3&11583659&0&A0",
                    ErrorCode = 28
                }
            ]
        };

        var result = Assert.IsType<OkObjectResult>(new HardwareController(new StubProfileService(profile)).GetLiveHardware());
        var errors = JsonSerializer.SerializeToElement(result.Value).GetProperty("device_errors");
        Assert.Equal(1, errors.GetArrayLength());

        var first = errors[0];
        Assert.Equal("PCI Device", first.GetProperty("name").GetString());
        Assert.Equal(28, first.GetProperty("error_code").GetInt32());
        Assert.Equal("driver_missing", first.GetProperty("error_category").GetString());
        Assert.Contains("driver installed", first.GetProperty("error_meaning").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(@"Intel PCI hardware (PCI\VEN_8086&DEV_A840)", first.GetProperty("hardware_hint").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void LiveHardware_IncludesHttpsReachableFieldInNetworkPayload(bool? httpsReachable)
    {
        var profile = new HardwareProfileDto
        {
            Network = new()
            {
                QuerySucceeded = true,
                HasActiveAdapter = true,
                DnsResolutionSucceeded = true,
                HttpsReachable = httpsReachable
            }
        };

        var result = Assert.IsType<OkObjectResult>(new HardwareController(new StubProfileService(profile)).GetLiveHardware());
        var network = JsonSerializer.SerializeToElement(result.Value).GetProperty("network");
        var prop = network.GetProperty("https_reachable");

        if (httpsReachable.HasValue)
        {
            Assert.Equal(httpsReachable.Value, prop.GetBoolean());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, prop.ValueKind);
        }
    }

    [Fact]
    public void LiveHardware_ExposesSystemModelPendingRebootSampleCountAndDiskIo()
    {
        var profile = new HardwareProfileDto
        {
            DeviceName = "WORKSTATION",
            SystemModel = "LENOVO ThinkPad X1 Carbon",
            PendingRebootRequired = true,
            Cpu = new() { Name = "CPU", UsageAvailable = true, UsagePercent = 25, UsageSampleCount = 3 },
            DiskIo = new() { QuerySucceeded = true, ActiveTimePercent = 65.5, AvgQueueLength = 1.2, BusiestDiskName = "0 C:" }
        };

        var result = Assert.IsType<OkObjectResult>(new HardwareController(new StubProfileService(profile)).GetLiveHardware());
        var root = JsonSerializer.SerializeToElement(result.Value);

        Assert.Equal("LENOVO ThinkPad X1 Carbon", root.GetProperty("system_model").GetString());
        Assert.True(root.GetProperty("pending_reboot_required").GetBoolean());
        Assert.Equal(3, root.GetProperty("cpu").GetProperty("usage_sample_count").GetInt32());
        var diskIo = root.GetProperty("disk_io");
        Assert.True(diskIo.GetProperty("query_succeeded").GetBoolean());
        Assert.Equal(65.5, diskIo.GetProperty("active_time_percent").GetDouble());
        Assert.Equal(1.2, diskIo.GetProperty("avg_queue_length").GetDouble());
        Assert.Equal("0 C:", diskIo.GetProperty("busiest_disk").GetString());
    }

    private sealed class StubProfileService(HardwareProfileDto profile) : IWindowsSystemProfileService
    {
        public HardwareProfileDto GetLiveSystemProfile() => profile;
    }
}
