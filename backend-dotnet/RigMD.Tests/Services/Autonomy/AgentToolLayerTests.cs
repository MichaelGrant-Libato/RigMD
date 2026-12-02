using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using RigMD.Application.Contracts.Autonomy;
using RigMD.Application.Contracts.Providers;
using RigMD.Application.Models;
using RigMD.Application.Services.Autonomy;
using RigMD.Infrastructure.Remediation.Actions;
using RigMD.Infrastructure.Remediation.Tools;
using RigMD.Infrastructure.Remediation.Tools.Diagnostic;
using RigMD.Infrastructure.Remediation.Tools.Remediation;
using Xunit;

namespace RigMD.Tests.Services.Autonomy;

public class AgentToolLayerTests
{
    private sealed class StubHardwareProviders :
        ICpuProvider,
        IMemoryProvider,
        IProcessProvider,
        IStorageProvider,
        IGpuProvider,
        IDisplayProvider,
        INetworkProvider,
        IBatteryProvider,
        IPowerProvider,
        IDeviceTypeProvider
    {
        public CpuStatsDto GetCpuStats() => new()
        {
            Name = "AMD Ryzen 7 7800X3D",
            UsagePercent = 34.5,
            FrequencyMhz = 4650,
            MaxFrequencyMhz = 5050,
            Cores = 8,
            Threads = 16,
            IsThermallyThrottling = false,
            TemperatureCelsius = 61.5
        };

        public MemoryStatsDto GetMemoryStats() => new()
        {
            TotalGb = 32,
            UsedGb = 18.4,
            UsagePercent = 57.5,
            CommittedGb = 21.2
        };

        public ProcessInsightsDto GetProcessInsights() => new()
        {
            BrowserDetected = true,
            BrowserProcessCount = 14,
            BrowserMemoryMb = 1420.5,
            BrowserHeavy = false
        };

        public string GetPrimaryStorageType() => "NVMe SSD";

        public List<StorageDriveDto> GetStorageDrives() => new()
        {
            new() { Model = "Samsung SSD 990 PRO 1TB", Type = "NVMe SSD", SizeGb = 931.5, IsFailingSmart = false }
        };

        public List<DiskVolumeDto> GetAllDisks() => new()
        {
            new() { Drive = "C:\\", FsType = "NTFS", TotalGb = 931.5, UsedGb = 512.0, UsagePercent = 55.0 }
        };

        public GpuStatsDto GetGpuStats() => new()
        {
            Name = "NVIDIA GeForce RTX 4070",
            Type = "Dedicated",
            HasGpu = true,
            HasDedicatedGpu = true,
            Driver = "32.0.15.6094",
            DriverDate = "2026-01-15",
            VramGb = 12.0,
            DedicatedMemoryGb = 12.0
        };

        public int? GetConnectedDisplays() => 1;

        public List<DisplayStatsDto> GetDisplays() => new()
        {
            new() { Name = "Primary Monitor", Resolution = "2560 x 1440", RefreshRate = 165 }
        };

        public NetworkStatsDto GetNetworkStats() => new()
        {
            HasActiveAdapter = true,
            AdapterName = "Intel Wi-Fi 6E AX210",
            HasIpv4Address = true,
            HasDefaultGateway = true,
            HasDnsServers = true,
            IsWifi = true,
            WifiSignalStrength = 92
        };

        public BatteryStatsDto? GetBatteryStats() => null;

        public string GetActivePowerPlan() => "Balanced";

        public string GetDeviceType() => "Desktop";
    }

    private static IRigMdAgentToolRegistry CreateFullRegistry()
    {
        var providers = new StubHardwareProviders();
        var loggerFactory = NullLoggerFactory.Instance;

        var tools = new IRigMdAgentTool[]
        {
            new InspectCpuAndThermalsTool(providers),
            new InspectMemoryAndProcessesTool(providers, providers),
            new InspectStorageHealthTool(providers),
            new InspectGpuAndDisplaysTool(providers, providers),
            new InspectNetworkConnectivityTool(providers),
            new InspectBatteryAndPowerTool(providers, providers, providers),
            new QueryWindowsEventLogsTool(),
            new QueryStartupAppsTool(),
            new InspectFullDeviceProfileTool(null!),
            new QueryPastChecksAndRemediationsTool(null!, null!),
            new QueryRecurringProblemsAndWarningsTool(null!, null!, null!),
            new TerminateProcessesTool(loggerFactory),
            new ClearTempFilesTool(loggerFactory),
            new ClearBrowserCacheTool(loggerFactory),
            new FlushDnsCacheTool(loggerFactory),
            new RestartWindowsExplorerTool(loggerFactory),
            new ClearWindowsUpdateCacheTool(loggerFactory),
            new RunSystemFileCheckerTool(loggerFactory),
            new RescanPlugAndPlayDevicesTool()
        };

        return new RigMdAgentToolRegistry(tools);
    }

    [Fact]
    public void Registry_MatchesProductionRegistrations_WithExpectedSafetyTiersAndDeclarations()
    {
        var registry = CreateFullRegistry();
        var allTools = registry.GetAllTools();

        Assert.Equal(19, allTools.Count);
        var production = new ServiceCollection().AddRigMdAgentTools().Where(row => row.ServiceType == typeof(IRigMdAgentTool))
            .Select(row => row.ImplementationType!.FullName).Order().ToArray();
        Assert.Equal(production, allTools.Select(tool => tool.GetType().FullName).Order().ToArray());
        Assert.Equal(11, registry.GetToolsByTier(ToolSafetyTier.Tier0_ReadOnly).Count);
        Assert.Equal(2, registry.GetToolsByTier(ToolSafetyTier.Tier1_SafeReversible).Count);
        Assert.Equal(6, registry.GetToolsByTier(ToolSafetyTier.Tier2_DestructiveOrAdmin).Count);

        var readOnlyDeclarations = registry.GetFunctionDeclarations(includeWriteTools: false);
        Assert.Equal(11, readOnlyDeclarations.Count);

        var allDeclarations = registry.GetFunctionDeclarations(includeWriteTools: true);
        Assert.Equal(19, allDeclarations.Count);

        foreach (var decl in allDeclarations)
        {
            Assert.False(string.IsNullOrWhiteSpace(decl.Name));
            Assert.False(string.IsNullOrWhiteSpace(decl.Description));
        }

        // Verify aliases for prompt compatibility
        Assert.NotNull(registry.GetTool("inspect_gpu_status"));
        Assert.Equal("inspect_gpu_and_displays", registry.GetTool("inspect_gpu_status")!.Name);
        Assert.NotNull(registry.GetTool("inspect_dns"));
        Assert.Equal("inspect_network_connectivity", registry.GetTool("inspect_dns")!.Name);
    }

    [Fact]
    public void DiagnosticScopeMapper_MapsComponentsAndScenariosAccurately()
    {
        // Component filtering: selecting ONLY "Memory" must only allow inspect_memory_and_processes
        var (memoryTools, _) = DiagnosticScopeMapper.GetAllowedToolsForComponents(new[] { "Memory" });
        Assert.Single(memoryTools);
        Assert.Contains("inspect_memory_and_processes", memoryTools);
        Assert.DoesNotContain("inspect_storage_health", memoryTools);

        // Scenario mapping: supports both snake_case and kebab-case scenario IDs
        var slowBootTools = DiagnosticScopeMapper.GetRequiredToolsForScenario("slow_boot");
        Assert.Contains(slowBootTools, t => t.ToolName == "query_startup_apps");
        Assert.Contains(slowBootTools, t => t.ToolName == "query_windows_event_logs" && t.ArgumentsJson.Contains("Boot"));

        var blueScreenTools = DiagnosticScopeMapper.GetRequiredToolsForScenario("blue-screen-crash");
        Assert.Contains(blueScreenTools, t => t.ToolName == "query_windows_event_logs" && t.ArgumentsJson.Contains("BugCheck"));
        Assert.Contains(blueScreenTools, t => t.ToolName == "inspect_gpu_and_displays");

        var appCrashTools = DiagnosticScopeMapper.GetRequiredToolsForScenario("app-crashes");
        Assert.Contains(appCrashTools, t => t.ToolName == "query_windows_event_logs" && t.ArgumentsJson.Contains("ApplicationCrash"));

        var appCrashRemediations = DiagnosticScopeMapper.GetAllowedRemediationToolsForScenario("app-crashes");
        Assert.Empty(appCrashRemediations);
    }

    [Fact]
    public async Task Tier0DiagnosticTools_ReturnStructuredJsonObservations()
    {
        var registry = CreateFullRegistry();
        using var emptyArgs = JsonDocument.Parse("{}");

        var cpuTool = registry.GetTool("inspect_cpu_and_thermals")!;
        var cpuResult = await cpuTool.ExecuteAsync(emptyArgs.RootElement);
        Assert.True(cpuResult.Success);
        Assert.Contains("AMD Ryzen 7 7800X3D", cpuResult.DataJson);
        Assert.Contains("61.5", cpuResult.DataJson);

        var gpuTool = registry.GetTool("inspect_gpu_and_displays")!;
        var gpuResult = await gpuTool.ExecuteAsync(emptyArgs.RootElement);
        Assert.True(gpuResult.Success);
        Assert.Contains("RTX 4070", gpuResult.DataJson);

        var powerTool = registry.GetTool("inspect_battery_and_power")!;
        var powerResult = await powerTool.ExecuteAsync(emptyArgs.RootElement);
        Assert.True(powerResult.Success);
        Assert.Contains("Balanced", powerResult.DataJson);

        var startupTool = registry.GetTool("query_startup_apps")!;
        var startupResult = await startupTool.ExecuteAsync(emptyArgs.RootElement);
        Assert.True(startupResult.Success);
        Assert.Contains("startupAppCount", startupResult.DataJson);

        var eventLogDeclaration = registry.GetTool("query_windows_event_logs")!.GetFunctionDeclaration();
        var eventFocusValues = eventLogDeclaration.Parameters["eventFocus"].EnumValues;
        Assert.NotNull(eventFocusValues);
        Assert.Contains("ApplicationCrash", eventFocusValues!);
    }

    [Theory]
    [InlineData("lsass")]
    [InlineData("svchost.exe")]
    [InlineData("csrss")]
    [InlineData("explorer")]
    [InlineData("rigmd.api")]
    [InlineData("msmpeng")]
    [InlineData("MsSense")]
    public async Task TerminateProcessesTool_Preview_StrictlyBlocksProtectedSystemProcesses(string protectedName)
    {
        var registry = CreateFullRegistry();
        var tool = registry.GetTool("terminate_processes")!;

        using var argsDoc = JsonDocument.Parse(
            JsonSerializer.Serialize(new
            {
                processNames = new[] { protectedName },
                reason = "Test protected process denylist"
            }));

        var preview = await tool.PreviewImpactAsync(argsDoc.RootElement);

        Assert.False(preview.CanExecute);
        Assert.True(TerminateProcessesAction.IsProtectedProcess(protectedName));
        Assert.Contains(preview.Warnings, w => w.Contains("protected", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RemediationTools_DryRunPreviews_ReportRealImpactWithoutMutatingState()
    {
        var registry = CreateFullRegistry();
        using var emptyArgs = JsonDocument.Parse("{}");

        var tempPreview = await registry.GetTool("clear_temp_files")!.PreviewImpactAsync(emptyArgs.RootElement);
        Assert.True(tempPreview.CanExecute);
        Assert.True(tempPreview.RequiresUserConfirmation);
        Assert.NotEmpty(tempPreview.AffectedTargets);

        var dnsPreview = await registry.GetTool("flush_dns_cache")!.PreviewImpactAsync(emptyArgs.RootElement);
        Assert.True(dnsPreview.CanExecute);
        Assert.Contains("DNS", dnsPreview.WhatWillHappen);

        var browserPreview = await registry.GetTool("clear_browser_cache")!.PreviewImpactAsync(emptyArgs.RootElement);
        Assert.True(browserPreview.RequiresUserConfirmation);
        Assert.Equal(browserPreview.AffectedItemsCount > 0, browserPreview.CanExecute);

        var sfcPreview = await registry.GetTool("run_system_file_checker")!.PreviewImpactAsync(emptyArgs.RootElement);
        Assert.True(sfcPreview.RequiresAdmin);
    }

    [Fact]
    public async Task InspectStorageHealthTool_PrioritizesSystemVolumeOverAmpleSecondaryDrive()
    {
        var tool = new InspectStorageHealthTool(new CustomStorageProvider(
            [new() { Model = "Primary NVMe", Type = "NVMe SSD", SizeGb = 256, IsFailingSmart = false }],
            [
                new() { Drive = "D:\\", Mountpoint = "D:\\", FsType = "NTFS", TotalGb = 1000, UsedGb = 850, UsagePercent = 85 },
                new() { Drive = "C:\\", Mountpoint = "C:\\", FsType = "NTFS", TotalGb = 256, UsedGb = 128, UsagePercent = 50 }
            ]));
        using var args = JsonDocument.Parse("{}");

        var result = await tool.ExecuteAsync(args.RootElement);

        Assert.True(result.Success);
        using var data = JsonDocument.Parse(result.DataJson!);
        var evaluated = data.RootElement.GetProperty("evaluatedVolume");
        Assert.Equal("C:\\", evaluated.GetProperty("drive").GetString());
        Assert.Equal(50.0, evaluated.GetProperty("usagePercent").GetDouble());
        Assert.False(evaluated.GetProperty("isElevated").GetBoolean());
        Assert.DoesNotContain("D:\\ at 85.0%", result.Summary);
        Assert.Contains("C:\\ at 50.0% used", result.Summary);
    }

    [Fact]
    public async Task InspectFullDeviceProfileTool_FiltersNonActionableErrors_AndEnrichesCode28()
    {
        var profile = new HardwareProfileDto
        {
            DeviceName = "WORKSTATION",
            DeviceType = "Desktop",
            OsVersion = "Windows 11 Pro",
            Cpu = new() { Name = "Intel Core Ultra 5 238V", UsagePercent = 12, UsageAvailable = true },
            Gpu = new() { Name = "Intel Arc 130V" },
            Ram = new() { TotalGb = 32, UsedGb = 10, UsagePercent = 31.3, UsageAvailable = true },
            DeviceErrorsAvailable = true,
            DeviceErrors =
            [
                new() { Name = "Disabled Audio Device", DeviceId = "HDAUDIO\\DISABLED", PnpClass = "MEDIA", ErrorCode = 22 },
                new() { Name = "Disconnected USB Dock", DeviceId = "USB\\DISCONNECTED", PnpClass = "USB", ErrorCode = 45 },
                new()
                {
                    Name = "PCI Device",
                    DeviceId = @"PCI\VEN_8086&DEV_A840&SUBSYS_231417AA\3&11583659&0&A0",
                    PnpClass = "",
                    ErrorCode = 28
                }
            ]
        };

        var tool = new InspectFullDeviceProfileTool(new StubProfileService(profile));
        using var args = JsonDocument.Parse("{}");

        var result = await tool.ExecuteAsync(args.RootElement);

        Assert.True(result.Success);
        using var data = JsonDocument.Parse(result.DataJson!);
        Assert.Equal(1, data.RootElement.GetProperty("deviceErrorsCount").GetInt32());
        Assert.Equal(2, data.RootElement.GetProperty("ignoredDisabledOrDisconnectedCount").GetInt32());
        var errors = data.RootElement.GetProperty("deviceErrors");
        Assert.Equal(1, errors.GetArrayLength());
        Assert.Equal("driver_missing", errors[0].GetProperty("errorCategory").GetString());
        Assert.Contains("driver installed", errors[0].GetProperty("errorMeaning").GetString(), System.StringComparison.OrdinalIgnoreCase);
        Assert.Equal(@"Intel PCI hardware (PCI\VEN_8086&DEV_A840)", errors[0].GetProperty("hardwareHint").GetString());
        Assert.Contains("1 (2 disabled/disconnected ignored)", result.Summary);
    }

    [Fact]
    public async Task InspectNetworkConnectivityTool_ExposesHttpsReachabilityFields()
    {
        var tool = new InspectNetworkConnectivityTool(new CustomNetworkProvider(new NetworkStatsDto
        {
            QuerySucceeded = true,
            HasActiveAdapter = true,
            AdapterName = "Ethernet",
            HasIpv4Address = true,
            HasDefaultGateway = true,
            HasDnsServers = true,
            DnsResolutionSucceeded = true,
            HttpsReachable = true
        }));
        using var args = JsonDocument.Parse("{\"targetHost\":\"localhost\"}");

        var result = await tool.ExecuteAsync(args.RootElement);

        Assert.True(result.Success);
        using var data = JsonDocument.Parse(result.DataJson!);
        Assert.True(data.RootElement.GetProperty("httpsReachable").GetBoolean());
        var liveProbe = data.RootElement.GetProperty("liveProbe");
        Assert.True(liveProbe.TryGetProperty("httpsReachable", out _));
        Assert.True(liveProbe.TryGetProperty("icmpFilteredLikely", out _));
    }

    private sealed class CustomStorageProvider(
        List<StorageDriveDto> drives,
        List<DiskVolumeDto> disks) : IStorageProvider
    {
        public string GetPrimaryStorageType() => "NVMe SSD";
        public List<StorageDriveDto> GetStorageDrives() => drives;
        public List<DiskVolumeDto> GetAllDisks() => disks;
    }

    private sealed class CustomNetworkProvider(NetworkStatsDto stats) : INetworkProvider
    {
        public NetworkStatsDto GetNetworkStats() => stats;
    }

    private sealed class StubProfileService(HardwareProfileDto profile) : IWindowsSystemProfileService
    {
        public HardwareProfileDto GetLiveSystemProfile() => profile;
    }
}
