using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RigMD.Application.Contracts.Autonomy;
using RigMD.Application.Contracts.Providers;
using RigMD.Application.Models;
using RigMD.Application.Services;

namespace RigMD.Infrastructure.Remediation.Tools.Diagnostic;

public class InspectFullDeviceProfileTool : IRigMdAgentTool
{
    private readonly IWindowsSystemProfileService _profileService;

    public InspectFullDeviceProfileTool(IWindowsSystemProfileService profileService)
    {
        _profileService = profileService;
    }

    public string Name => "inspect_full_device_profile";

    public string DisplayName => "Inspect Full Device Info & Hardware Profile";

    public string Description =>
        "Reads reported Windows hardware/OS metadata, available resource readings and device-status warnings. This is not a comprehensive hardware, memory-cell, startup-impact or Windows-integrity test.";

    public ToolSafetyTier SafetyTier => ToolSafetyTier.Tier0_ReadOnly;

    public AgentToolFunctionDeclaration GetFunctionDeclaration()
    {
        return new AgentToolFunctionDeclaration
        {
            Name = Name,
            Description = Description,
            Parameters = new Dictionary<string, AgentToolParameterProperty>(),
            Required = new List<string>()
        };
    }

    public Task<ToolDryRunPreview> PreviewImpactAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new ToolDryRunPreview
        {
            ToolName = Name,
            DisplayName = DisplayName,
            SafetyTier = SafetyTier,
            CanExecute = true,
            RequiresAdmin = false,
            IsRunningAsAdmin = ToolArgumentHelper.IsCurrentProcessElevated(),
            RequiresUserConfirmation = false,
            WhatWillHappen = "Reads the full Windows hardware and OS device profile without modifying system state."
        });
    }

    public Task<AgentToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        Action<string>? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        progressReporter?.Invoke("Reading full Windows hardware & OS profile (My Device Info)...");

        var profile = _profileService.GetLiveSystemProfile();
        var presence = _profileService.GetHardwarePresenceProbe();

        var driveSummaries = (profile.StorageDrives ?? new List<StorageDriveDto>())
            .Select(d => new
            {
                model = d.Model,
                type = d.Type,
                sizeGb = Math.Round(d.SizeGb, 1),
                usedGb = d.UsedGb.HasValue ? Math.Round(d.UsedGb.Value, 1) : (double?)null,
                usagePercent = d.UsagePercent.HasValue ? Math.Round(d.UsagePercent.Value, 1) : (double?)null,
                isFailingSmart = d.IsFailingSmart
            })
            .ToList();

        var errorsAvailable = profile.DeviceErrorsAvailable == true;
        var actionableErrors = errorsAvailable
            ? DeviceErrorAttribution.Select(profile.DeviceErrors)
            : new List<DeviceErrorDto>();
        var ignoredErrorCount = errorsAvailable
            ? Math.Max(0, (profile.DeviceErrors?.Count ?? 0) - actionableErrors.Count)
            : 0;

        var payload = new
        {
            capturedAtUtc = DateTimeOffset.UtcNow,
            deviceName = profile.DeviceName,
            systemModel = profile.SystemModel,
            deviceType = profile.DeviceType,
            osVersion = profile.OsVersion,
            systemAge = profile.SystemAge,
            pendingRebootRequired = profile.PendingRebootRequired,
            chipsetDriver = profile.ChipsetDriver,
            activePowerPlan = profile.ActivePowerPlan,
            primaryStorageType = profile.PrimaryStorageType,
            diskIo = profile.DiskIo,
            hardwarePresence = new
            {
                hasBattery = presence.HasBattery,
                hasGpu = presence.HasGpu,
                hasDedicatedGpu = presence.HasDedicatedGpu
            },
            cpu = new
            {
                name = profile.Cpu.Name,
                cores = profile.Cpu.Cores,
                threads = profile.Cpu.Threads,
                usagePercent = profile.Cpu.UsageAvailable != false && double.IsFinite(profile.Cpu.UsagePercent) && profile.Cpu.UsagePercent is >= 0 and <= 100 ? (double?)Math.Round(profile.Cpu.UsagePercent, 1) : null,
                frequencyMhz = Math.Round(profile.Cpu.FrequencyMhz, 0),
                temperatureCelsius = profile.Cpu.TemperatureCelsius
            },
            gpu = new
            {
                name = profile.Gpu.Name,
                type = profile.Gpu.Type,
                vramGb = Math.Round(profile.Gpu.VramGb, 1),
                driver = profile.Gpu.Driver,
                temperatureCelsius = profile.Gpu.TemperatureCelsius
            },
            ram = new
            {
                totalGb = Math.Round(profile.Ram.TotalGb, 1),
                usedGb = profile.Ram.UsageAvailable == false ? (double?)null : Math.Round(profile.Ram.UsedGb, 1),
                usagePercent = profile.Ram.UsageAvailable != false && double.IsFinite(profile.Ram.UsagePercent) && profile.Ram.UsagePercent is >= 0 and <= 100 ? (double?)Math.Round(profile.Ram.UsagePercent, 1) : null,
                speedMtps = profile.Ram.SpeedMtps,
                slotsUsed = profile.Ram.SlotsUsed,
                slotsTotal = profile.Ram.SlotsTotal
            },
            storageDrives = driveSummaries,
            battery = profile.Battery,
            connectedDisplays = profile.ConnectedDisplays,
            deviceErrorsCount = errorsAvailable ? actionableErrors.Count : (int?)null,
            ignoredDisabledOrDisconnectedCount = errorsAvailable ? ignoredErrorCount : (int?)null,
            deviceErrors = errorsAvailable
                ? actionableErrors.Take(5).Select(e => new
                {
                    name = e.Name,
                    deviceId = e.DeviceId,
                    pnpClass = e.PnpClass,
                    errorCode = e.ErrorCode,
                    errorCategory = DeviceErrorClassifier.ClassifyCategory(e.ErrorCode),
                    errorMeaning = DeviceErrorClassifier.GetErrorMeaning(e.ErrorCode),
                    hardwareHint = DeviceErrorClassifier.ExtractHardwareHint(e.DeviceId),
                    description = string.IsNullOrWhiteSpace(e.Description)
                        ? DeviceErrorClassifier.Describe(e)
                        : e.Description
                }).ToList()
                : null
        };

        var summary =
            $"Device: {profile.DeviceName} ({profile.DeviceType}, {profile.OsVersion}) | " +
            $"CPU: {profile.Cpu.Name} ({(profile.Cpu.UsageAvailable == false ? "activity unavailable" : $"{profile.Cpu.UsagePercent:F1}%")}, {(profile.Cpu.TemperatureCelsius.HasValue ? $"{profile.Cpu.TemperatureCelsius.Value:F0}°C" : "temperature unavailable")}) | " +
            $"RAM: {(profile.Ram.UsageAvailable == false ? "unavailable" : $"{profile.Ram.UsedGb:F1}/{profile.Ram.TotalGb:F1} GB ({profile.Ram.UsagePercent:F1}%)")} | " +
            $"GPU: {profile.Gpu.Name} | " +
            $"Drives: {driveSummaries.Count} ({profile.PrimaryStorageType}) | " +
            $"Device Manager Errors: {(errorsAvailable ? $"{actionableErrors.Count}{(ignoredErrorCount > 0 ? $" ({ignoredErrorCount} disabled/disconnected ignored)" : string.Empty)}" : "unavailable")}. These are reported readings, not functional health certification.";

        return Task.FromResult(new AgentToolExecutionResult
        {
            ToolName = Name,
            Success = true,
            Summary = summary,
            DataJson = JsonSerializer.Serialize(payload, ToolArgumentHelper.JsonOptions),
            OutputLog = summary
        });
    }
}
