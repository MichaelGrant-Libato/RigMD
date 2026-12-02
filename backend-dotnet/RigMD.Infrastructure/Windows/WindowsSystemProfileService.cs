using System.Diagnostics;
using System.Xml.Linq;
using RigMD.Application.Contracts.Providers;
using RigMD.Application.Models;
using RigMD.Application.Services;

namespace RigMD.Infrastructure.Windows;

public class WindowsSystemProfileService : IWindowsSystemProfileService
{
    private readonly ICpuProvider _cpuProvider;
    private readonly IGpuProvider _gpuProvider;
    private readonly IMemoryProvider _memoryProvider;
    private readonly IOperatingSystemProvider _osProvider;
    private readonly IStorageProvider _storageProvider;
    private readonly IMotherboardProvider _motherboardProvider;
    private readonly IProcessProvider _processProvider;
    private readonly INetworkProvider _networkProvider;
    private readonly IBatteryProvider _batteryProvider;
    private readonly IDeviceTypeProvider _deviceTypeProvider;
    private readonly IPowerProvider _powerProvider;
    private readonly IDisplayProvider _displayProvider;
    private readonly IHardwareMonitorService? _hardwareMonitor;

    public WindowsSystemProfileService(
        ICpuProvider cpuProvider,
        IGpuProvider gpuProvider,
        IMemoryProvider memoryProvider,
        IOperatingSystemProvider osProvider,
        IStorageProvider storageProvider,
        IMotherboardProvider motherboardProvider,
        IProcessProvider processProvider,
        INetworkProvider networkProvider,
        IBatteryProvider batteryProvider,
        IDeviceTypeProvider deviceTypeProvider,
        IPowerProvider powerProvider,
        IDisplayProvider displayProvider,
        IHardwareMonitorService? hardwareMonitor = null)
    {
        _cpuProvider = cpuProvider;
        _gpuProvider = gpuProvider;
        _memoryProvider = memoryProvider;
        _osProvider = osProvider;
        _storageProvider = storageProvider;
        _motherboardProvider = motherboardProvider;
        _processProvider = processProvider;
        _networkProvider = networkProvider;
        _batteryProvider = batteryProvider;
        _deviceTypeProvider = deviceTypeProvider;
        _powerProvider = powerProvider;
        _displayProvider = displayProvider;
        _hardwareMonitor = hardwareMonitor;
    }

    public HardwareProfileDto GetLiveSystemProfile() => BuildProfile(true);

    public HardwareProfileDto GetDeviceInventory() => BuildProfile(false);

    private HardwareProfileDto BuildProfile(bool diagnostic)
    {
        var storageDrives = _storageProvider.GetStorageDrives();
        var allDisks = _storageProvider.GetAllDisks();

        foreach (var drive in storageDrives)
        {
            if (drive.DiskIndex.HasValue)
            {
                drive.Volumes = allDisks.Where(d => d.DiskIndex == drive.DiskIndex.Value).ToList();
                
                if (drive.Volumes.Any())
                {
                    double totalGb = 0;
                    double usedGb = 0;
                    foreach (var v in drive.Volumes)
                    {
                        totalGb += v.TotalGb;
                        usedGb += v.UsedGb;
                    }
                    
                    drive.UsedGb = Math.Round(usedGb, 2);
                    if (totalGb > 0)
                    {
                        drive.UsagePercent = Math.Round((usedGb / totalGb) * 100, 1);
                    }
                }
            }
        }

        var cpuStats = diagnostic ? _cpuProvider.GetCpuStats() : _cpuProvider.GetCpuInventory();
        var gpuStats = _gpuProvider.GetGpuStats();

        if (diagnostic && _hardwareMonitor != null)
        {
            try
            {
                _hardwareMonitor.Tick();
                gpuStats.SetAdapterReadings(_hardwareMonitor.GetGpuAdapters());
                cpuStats.SetTemperatureReading(_hardwareMonitor.GetCpuTemperatureReading());

                var totalVramGb = _hardwareMonitor.GetGpuDedicatedMemoryTotalGb();
                if (totalVramGb.HasValue && totalVramGb.Value > gpuStats.VramGb)
                {
                    gpuStats.VramGb = Math.Round(totalVramGb.Value, 1);
                    gpuStats.DedicatedMemoryGb = gpuStats.VramGb;
                }
            }
            catch { }
        }

        var deviceType = _deviceTypeProvider.GetDeviceType();
        var battery = _batteryProvider.GetBatteryStats();
        var presence = BuildPresenceProbe(deviceType, battery, gpuStats);
        var deviceErrors = GetDeviceErrors(out var deviceErrorsAvailable);

        var displayCount = _displayProvider.GetConnectedDisplays();
        var ramStats = _memoryProvider.GetMemoryStats();
        var profile = new HardwareProfileDto
        {
            DeviceName = _osProvider.GetDeviceName(),
            SystemModel = _osProvider.GetSystemModel(),
            DeviceType = deviceType,
            OsVersion = _osProvider.GetOsVersion(),
            SystemAge = _osProvider.GetSystemAge(),
            PendingRebootRequired = diagnostic ? _osProvider.IsPendingReboot() : null,
            ChipsetDriver = _motherboardProvider.GetChipsetDriver(),
            PrimaryStorageType = _storageProvider.GetPrimaryStorageType(),
            ActivePowerPlan = _powerProvider.GetActivePowerPlan(),
            ConnectedDisplays = displayCount,
            Displays = _displayProvider.GetDisplays(),
            DeviceErrors = deviceErrors,
            DeviceErrorsAvailable = deviceErrorsAvailable,
            
            Battery = battery,
            
            Cpu = cpuStats,
            Gpu = gpuStats,
            Network = diagnostic ? _networkProvider.GetNetworkStats() : _networkProvider.GetAdapterSnapshot(),
            
            StorageDrives = storageDrives,
            AllDisks = allDisks,
            DiskIo = diagnostic ? _storageProvider.GetDiskIoStats() : null,
            
            ProcessInsights = _processProvider.GetProcessInsights(),
            StabilityEvents = diagnostic ? GetStabilityEvents() : new(),
            Ram = ramStats,
            Presence = presence
        };
        // Long inventory/network queries must not publish an earlier activity reading as current.
        if (diagnostic)
        {
            _cpuProvider.RefreshSustainedActivity(cpuStats, ramStats);
        }
        else
        {
            _cpuProvider.RefreshActivity(cpuStats);
        }
        return profile;
    }

    public HardwarePresenceProbeDto GetHardwarePresenceProbe()
    {
        var deviceType = _deviceTypeProvider.GetDeviceType();
        var battery = _batteryProvider.GetBatteryStats();
        var gpu = _gpuProvider.GetGpuStats();
        return BuildPresenceProbe(deviceType, battery, gpu);
    }

    internal static HardwarePresenceProbeDto BuildPresenceProbe(
        string deviceType,
        BatteryStatsDto? battery,
        GpuStatsDto gpu)
    {
        bool hasBattery = battery?.HasBattery == true;
        bool hasGpu = gpu.HasGpu && !string.IsNullOrWhiteSpace(gpu.Name) &&
            !string.Equals(gpu.Name, "Unknown GPU", StringComparison.OrdinalIgnoreCase);
        bool gpuAbsent = !hasGpu && gpu.AbsenceConfirmed;
        bool hasDedicatedGpu = gpu.HasDedicatedGpu || string.Equals(gpu.Type, "Dedicated", StringComparison.OrdinalIgnoreCase);

        var probe = new HardwarePresenceProbeDto
        {
            DeviceType = string.IsNullOrWhiteSpace(deviceType) ? (hasBattery ? "Laptop" : "Desktop") : deviceType,
            HasBattery = hasBattery,
            HasGpu = hasGpu,
            HasDedicatedGpu = hasDedicatedGpu,
            GpuName = gpu.Name,
            GpuType = gpu.Type
        };

        var alwaysPresentIds = new[] { "cpu", "memory", "storage", "os", "startup", "drivers", "network", "display" };
        foreach (var id in alwaysPresentIds)
        {
            probe.Components[id] = new ComponentPresenceInfoDto
            {
                ComponentId = id,
                Status = nameof(ComponentStatus.Present),
                IsSelectable = true
            };
        }

        probe.Components["gpu"] = new ComponentPresenceInfoDto
        {
            ComponentId = "gpu",
            Status = hasGpu ? nameof(ComponentStatus.Present) : gpuAbsent ? nameof(ComponentStatus.NotPresent) : "Unknown",
            IsSelectable = !gpuAbsent,
            Badge = hasGpu ? (hasDedicatedGpu ? "Dedicated GPU" : string.Equals(gpu.Type, "Integrated", StringComparison.OrdinalIgnoreCase) ? "Integrated GPU" : null)
                : gpuAbsent ? "Not present" : "Detection unavailable",
            Reason = hasGpu ? null : gpuAbsent ? "Windows reported no graphics adapter." : "Windows could not identify the graphics adapter."
        };

        probe.Components["battery"] = new ComponentPresenceInfoDto
        {
            ComponentId = "battery",
            Status = battery?.QuerySucceeded != true ? "Unknown" : hasBattery ? nameof(ComponentStatus.Present) : nameof(ComponentStatus.NotPresent),
            IsSelectable = battery?.QuerySucceeded != true || hasBattery,
            Badge = battery?.QuerySucceeded != true ? "Detection unavailable" : hasBattery ? "Battery Present" : "Not Present",
            Reason = battery?.QuerySucceeded != true ? "Battery detection could not be completed." : hasBattery ? null : "Windows reported no battery."
        };

        return probe;
    }

    private List<DeviceErrorDto> GetDeviceErrors(out bool available)
    {
        available = false;
        var errors = new List<DeviceErrorDto>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, DeviceID, PNPClass, ClassGuid, ConfigManagerErrorCode, Status FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0");
            foreach (var obj in searcher.Get())
            {
                var name = obj["Name"]?.ToString() ?? "Unknown Device";
                var deviceId = obj["DeviceID"]?.ToString() ?? "";
                var errorCode = obj["ConfigManagerErrorCode"] != null ? Convert.ToUInt32(obj["ConfigManagerErrorCode"]) : 0;
                var status = obj["Status"]?.ToString() ?? "";

                var error = new DeviceErrorDto
                {
                    Name = name,
                    DeviceId = deviceId,
                    PnpClass = obj["PNPClass"]?.ToString() ?? string.Empty,
                    ClassGuid = obj["ClassGuid"]?.ToString() ?? string.Empty,
                    ErrorCode = errorCode,
                    ErrorCategory = DeviceErrorClassifier.ClassifyCategory(errorCode),
                    ErrorMeaning = DeviceErrorClassifier.GetErrorMeaning(errorCode),
                    HardwareHint = DeviceErrorClassifier.ExtractHardwareHint(deviceId)
                };
                error.Description = DeviceErrorClassifier.Describe(error);
                if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "Error", StringComparison.OrdinalIgnoreCase))
                    error.Description += $" Status: {status}.";

                errors.Add(error);
            }
            available = true;
        }
        catch
        {
            // Ignore
        }
        return errors;
    }

    private static StabilityEventSnapshotDto GetStabilityEvents()
    {
        const int hoursBack = 168;
        const int maxEvents = 40;

        var snapshot = new StabilityEventSnapshotDto
        {
            WindowDescription = "Last 7 days"
        };

        var timeDiffMs = (long)TimeSpan.FromHours(hoursBack).TotalMilliseconds;

        var applicationQuery =
            $"*[System[((EventID=1000 and Provider[@Name='Application Error']) or (EventID=1001 and Provider[@Name='Windows Error Reporting']) or (EventID=1002 and Provider[@Name='Application Hang']) or (EventID=1026 and Provider[@Name='.NET Runtime'])) and TimeCreated[timediff(@SystemTime) <= {timeDiffMs}]]]";
        var systemQuery =
            $"*[System[({BugcheckEventSelector}) and TimeCreated[timediff(@SystemTime) <= {timeDiffMs}]]]";

        var warnings = new List<string>();

        snapshot.ApplicationCrashEvents = QueryRecentWindowsEvents("Application", applicationQuery, maxEvents, warnings)
            .Where(IsApplicationCrashEvent)
            .Take(12)
            .ToList();

        snapshot.SystemCrashEvents = QueryRecentWindowsEvents("System", systemQuery, maxEvents, warnings)
            .Where(IsSystemCrashEvent)
            .Take(12)
            .ToList();

        if (warnings.Count > 0)
        {
            snapshot.QueryWarning = string.Join(" | ", warnings.Distinct());
        }
        snapshot.QuerySucceeded = warnings.Count == 0;

        return snapshot;
    }

    private static List<WindowsEventSummaryDto> QueryRecentWindowsEvents(
        string logName,
        string xpathQuery,
        int maxEvents,
        List<string> warnings)
    {
        var events = new List<WindowsEventSummaryDto>();

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = $"qe {logName} /c:{maxEvents} /rd:true /f:RenderedXml /q:\"{xpathQuery}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null)
            {
                warnings.Add($"Could not start Windows Event Log query for {logName}.");
                return events;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(5000))
            {
                TryKill(process);
                process.WaitForExit(1000);
                warnings.Add($"Windows Event Log query timed out for {logName}.");
                return events;
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();

            if (process.ExitCode != 0)
                warnings.Add($"{logName}: event query failed (exit code {process.ExitCode}).");

            if (!string.IsNullOrWhiteSpace(stderr) &&
                !stderr.Contains("No events were found", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"{logName}: {stderr.Trim()}");
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                return events;
            }

            return ParseRenderedEventsXml(stdout);
        }
        catch (Exception ex)
        {
            warnings.Add($"{logName}: {ex.Message}");
        }

        return events;
    }

    internal static List<WindowsEventSummaryDto> ParseRenderedEventsXml(string stdout)
    {
        var events = new List<WindowsEventSummaryDto>();
        if (string.IsNullOrWhiteSpace(stdout))
            return events;

        var wrappedXml = $"<Events>{stdout}</Events>";
        var doc = XDocument.Parse(wrappedXml);
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";

        foreach (var ev in doc.Root?.Elements(ns + "Event") ?? Enumerable.Empty<XElement>())
        {
            var sys = ev.Element(ns + "System");
            var renderingInfo = ev.Element(ns + "RenderingInfo");

            var providerName = sys?.Element(ns + "Provider")?.Attribute("Name")?.Value ?? "Unknown";
            var eventIdText = sys?.Element(ns + "EventID")?.Value ?? "0";
            var eventId = int.TryParse(eventIdText, out var parsedEventId) ? parsedEventId : 0;
            var levelCode = sys?.Element(ns + "Level")?.Value ?? "0";
            var timeCreatedText = sys?.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value ?? string.Empty;
            var eventDataElements = ev.Element(ns + "EventData")?.Elements(ns + "Data").ToList() ?? [];

            if (IsCleanPowerButtonEvent41(providerName, eventId, eventDataElements))
                continue;

            var message = renderingInfo?.Element(ns + "Message")?.Value;

            if (string.IsNullOrWhiteSpace(message))
            {
                var dataItems = eventDataElements
                    .Select(d => d.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Take(6)
                    .ToList();

                if (dataItems.Count > 0)
                    message = string.Join(" | ", dataItems);
            }

            message = FormatSystemStabilityEventMessage(providerName, eventId, eventDataElements, message);

            if (!string.IsNullOrWhiteSpace(message) && message.Length > 320)
                message = message[..320] + "...";

            events.Add(new WindowsEventSummaryDto
            {
                TimeUtc = DateTimeOffset.TryParse(timeCreatedText, out var parsedTime)
                    ? parsedTime.ToUniversalTime()
                    : null,
                Level = levelCode switch
                {
                    "1" => "Critical",
                    "2" => "Error",
                    "3" => "Warning",
                    _ => $"Level {levelCode}"
                },
                Provider = providerName,
                EventId = eventId,
                Message = message ?? "(No rendered message)"
            });
        }

        return events;
    }

    private static ulong? ReadEventDataUInt64(IReadOnlyList<XElement> dataElements, string name)
    {
        var text = dataElements
            .FirstOrDefault(d => string.Equals(d.Attribute("Name")?.Value, name, StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var hex) ? hex : null;
        return ulong.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var num) ? num : null;
    }

    private static bool IsApplicationCrashEvent(WindowsEventSummaryDto ev)
    {
        var provider = ev.Provider ?? string.Empty;
        var message = ev.Message ?? string.Empty;

        return ev.EventId is 1000 or 1001 or 1002 or 1026 ||
               provider.Contains("Application Error", StringComparison.OrdinalIgnoreCase) ||
               provider.Contains("Windows Error Reporting", StringComparison.OrdinalIgnoreCase) ||
               provider.Contains(".NET Runtime", StringComparison.OrdinalIgnoreCase) ||
               provider.Contains("Application Hang", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("stopped working", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("faulting application", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("application hang", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("appcrash", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSystemCrashEvent(WindowsEventSummaryDto ev)
    {
        var provider = ev.Provider ?? string.Empty;
        var message = ev.Message ?? string.Empty;

        return ev.EventId is 41 or 1001 or 6008 or 4101 or 18 or 19 or 20 ||
               provider.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) ||
               provider.Contains("BugCheck", StringComparison.OrdinalIgnoreCase) ||
               provider.Contains("EventLog", StringComparison.OrdinalIgnoreCase) ||
               provider.Contains("WHEA-Logger", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(provider, "Display", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("bugcheck", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("unexpected shutdown", StringComparison.OrdinalIgnoreCase);
    }

    internal const string BugcheckEventSelector =
        "(EventID=41 and Provider[@Name='Microsoft-Windows-Kernel-Power']) or " +
        "(EventID=1001 and (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] or Provider[@Name='BugCheck'])) or " +
        "(EventID=6008 and Provider[@Name='EventLog']) or " +
        "(EventID=4101 and Provider[@Name='Display']) or " +
        "((EventID=18 or EventID=19 or EventID=20) and Provider[@Name='Microsoft-Windows-WHEA-Logger'])";

    internal static bool IsBugcheckOrHardwareStabilityProviderEvent(string provider, string eventId)
    {
        bool Is(string name) => string.Equals(provider, name, StringComparison.OrdinalIgnoreCase);
        return (eventId == "41" && Is("Microsoft-Windows-Kernel-Power")) ||
            (eventId == "1001" && (Is("Microsoft-Windows-WER-SystemErrorReporting") || Is("BugCheck"))) ||
            (eventId == "6008" && Is("EventLog")) ||
            (eventId == "4101" && Is("Display")) ||
            ((eventId == "18" || eventId == "19" || eventId == "20") && Is("Microsoft-Windows-WHEA-Logger"));
    }

    internal static bool IsCleanPowerButtonEvent41(
        string providerName,
        int eventId,
        IReadOnlyList<XElement> eventDataElements)
    {
        // Exclude intentional forced power-button holds (Event 41 with BugcheckCode=0 and PowerButtonTimestamp>0).
        if (eventId != 41 || !providerName.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase))
            return false;

        var bugcheckCode = ReadEventDataUInt64(eventDataElements, "BugcheckCode");
        var powerButtonTs = ReadEventDataUInt64(eventDataElements, "PowerButtonTimestamp");
        return bugcheckCode == 0 && powerButtonTs is > 0;
    }

    internal static string? FormatSystemStabilityEventMessage(
        string providerName,
        int eventId,
        IReadOnlyList<XElement> eventDataElements,
        string? message)
    {
        if (eventId == 41 && providerName.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase))
        {
            var bugcheckCode = ReadEventDataUInt64(eventDataElements, "BugcheckCode");
            return bugcheckCode is > 0
                ? $"Kernel-Power (Event 41, BugCheck 0x{bugcheckCode.Value:X}): {message ?? "System rebooted without a clean shutdown."}"
                : $"Unexpected power loss without bugcheck code (Event 41): {message ?? "Power interrupted."}";
        }
        if (eventId == 4101 && string.Equals(providerName, "Display", StringComparison.OrdinalIgnoreCase))
            return $"Display driver timeout and recovery (TDR Event 4101): {message ?? "Display driver stopped responding and successfully recovered."}";
        if (eventId is 18 or 19 or 20 && providerName.Contains("WHEA-Logger", StringComparison.OrdinalIgnoreCase))
            return $"Hardware error reported (WHEA Event {eventId}): {message ?? "Processor or hardware bus error logged."}";
        return message;
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }
}
