using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using RigMD.Application.Services;

namespace RigMD.Api.Services;

public sealed record DriveHealthReading(string State, DateTimeOffset CapturedAt, string? Model = null,
    double? Temperature = null, double? WearPercent = null, double? PowerOnHours = null,
    double? UncorrectedReads = null, double? UncorrectedWrites = null)
{
    public string? BusType { get; init; }
    public string? WearSource { get; init; }
    public string? PowerOnHoursSource { get; init; }
    public string? TemperatureSource { get; init; }
    public IReadOnlyList<DriveHealthDetail> Details { get; init; } = [];
}
public sealed record DriveHealthDetail(string Label, string Value, string Source);
public sealed record BatteryCapacity(string Name, double? DesignMwh, double? FullChargeMwh, double? CycleCount);
public sealed record BatteryDrain(DateTimeOffset At, double? RemainingMwh, double? DrainedMwh);
public sealed record BatteryHealthReading(string State, DateTimeOffset CapturedAt, BatteryCapacity[] Batteries, BatteryDrain[] Recent);

public static class WindowsHardwareHealth
{
    internal const string CounterSource = "Windows reliability counters";

    public static async Task<DriveHealthReading> ReadDriveAsync(int number, CancellationToken token, string? expectedIdentity = null)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            try { $disk = Get-Disk -Number {{number.ToString(CultureInfo.InvariantCulture)}} }
            catch { exit 3 }
            $state = 'unavailable'
            try {
                $measurement = Get-StorageReliabilityCounter -Disk $disk
                if ($null -ne $measurement) { $state = 'measured' }
            } catch {
                if ($_.CategoryInfo.Category -in @('PermissionDenied', 'SecurityError') -or $_.Exception.StatusCode -eq 'AccessDenied') {
                    $state = 'permission denied'
                }
            }
            [pscustomobject]@{
                state = $state; model = $disk.FriendlyName; uniqueId = $disk.UniqueId; devicePath = $disk.Path
                bus = [string]$disk.BusType; firmware = $disk.FirmwareVersion; windowsHealth = [string]$disk.HealthStatus
                temperature = $measurement.Temperature; wearPercent = $measurement.Wear
                powerOnHours = $measurement.PowerOnHours
                uncorrectedReads = $measurement.ReadErrorsUncorrected; uncorrectedWrites = $measurement.WriteErrorsUncorrected
                correctedReads = $measurement.ReadErrorsCorrected; correctedWrites = $measurement.WriteErrorsCorrected
                startStop = $measurement.StartStopCycleCount; loadUnload = $measurement.LoadUnloadCycleCount
            } | ConvertTo-Json -Compress
            """;
        var (code, output) = await DeviceDiagnosticRunner.RunPowerShellAsync(script, token);
        var now = DateTimeOffset.UtcNow;
        if (code != 0) return new(expectedIdentity != null ? "drive unavailable" : "unavailable", now);
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            var identity = StorageVolumePolicy.DiskIdentity(Text(root, "uniqueId"));
            if (expectedIdentity != null && (identity == null || !identity.Equals(expectedIdentity, StringComparison.OrdinalIgnoreCase)))
                return new("drive changed", now);
            var temperature = Number(root, "temperature", 150);
            var wear = Number(root, "wearPercent", 100);
            var hours = Number(root, "powerOnHours");
            var reads = Number(root, "uncorrectedReads");
            var writes = Number(root, "uncorrectedWrites");
            var details = new List<DriveHealthDetail>();
            void Add(string label, string? value, string source)
            {
                if (!string.IsNullOrWhiteSpace(value)) details.Add(new(label, value, source));
            }
            Add("Firmware", Text(root, "firmware"), "Windows disk inventory");
            Add("Windows health status", Text(root, "windowsHealth"), "Windows disk inventory");
            Add("Corrected read errors", Count(root, "correctedReads"), CounterSource);
            Add("Corrected write errors", Count(root, "correctedWrites"), CounterSource);
            Add("Start/stop cycles", Count(root, "startStop"), CounterSource);
            Add("Load/unload cycles", Count(root, "loadUnload"), CounterSource);

            var bus = Text(root, "bus");
            var nvme = identity != null && bus is "NVMe" or "17"
                ? await NvmeDriveHealth.TryReadAsync(Text(root, "devicePath"), token) : null;
            if (nvme != null) details.AddRange(nvme.Details);
            var nativeHours = nvme != null && hours == null && nvme.PowerOnHours <= 9_007_199_254_740_991L
                ? (double?)nvme.PowerOnHours : null;
            return new(temperature.HasValue || wear.HasValue || hours.HasValue || reads.HasValue || writes.HasValue || nvme != null
                ? "measured" : Text(root, "state") == "permission denied" ? "permission denied" : "unavailable",
                DateTimeOffset.UtcNow, Text(root, "model"), temperature ?? nvme?.Temperature, (double?)nvme?.Wear ?? wear,
                hours ?? nativeHours, reads, writes)
            {
                BusType = bus == "17" ? "NVMe" : bus,
                TemperatureSource = temperature.HasValue ? CounterSource : nvme?.Temperature != null ? NvmeDriveHealth.Source : null,
                WearSource = nvme != null ? NvmeDriveHealth.Source : wear.HasValue ? CounterSource : null,
                PowerOnHoursSource = hours.HasValue ? CounterSource : nativeHours.HasValue ? NvmeDriveHealth.Source : null,
                Details = details
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        { return new("unavailable", now); }
    }

    public static async Task<BatteryHealthReading> ReadBatteryAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("rigmd-battery-");
        var file = Path.Combine(directory.FullName, "battery.xml");
        try
        {
            var (code, _) = await DeviceDiagnosticRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                ["/batteryreport", "/duration", "3", "/output", file, "/xml"], token);
            if (code != 0 || !File.Exists(file))
                return new("unavailable", DateTimeOffset.UtcNow, [], []);

            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 8 * 1024 * 1024 };
            using var reader = XmlReader.Create(file, settings);
            return ParseBatteryReport(XDocument.Load(reader), DateTimeOffset.UtcNow);
        }
        catch (XmlException) { return new("unavailable", DateTimeOffset.UtcNow, [], []); }
        finally
        {
            try { File.Delete(file); directory.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static BatteryHealthReading ParseBatteryReport(XDocument report, DateTimeOffset now)
    {
        var batteries = report.Descendants().Where(node => node.Name.LocalName is "Batteries" or "InstalledBatteries")
            .SelectMany(node => node.Elements().Where(item => item.Name.LocalName == "Battery")).Take(8)
            .Select((item, index) => new BatteryCapacity(
                ReadValue(item, "Name", "Model", "Id") ?? $"Battery {index + 1}",
                Positive(ReadValue(item, "DesignCapacity", "DesignedCapacity")),
                Positive(ReadValue(item, "FullChargeCapacity", "FullChargedCapacity")),
                Positive(ReadValue(item, "CycleCount")))).ToArray();
        var recent = report.Descendants()
            .Where(node => node.Name.LocalName is "RecentUsage" or "BatteryUsage" or "EnergyDrains")
            .SelectMany(node => node.Descendants()).Distinct()
            .Select(node =>
            {
                var timestamp = ReadValue(node, "Timestamp", "StartTime", "Time");
                return DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) &&
                    at <= now && at >= now.AddDays(-3)
                    ? new BatteryDrain(at, Positive(ReadValue(node, "ChargeCapacity", "RemainingCapacity", "CapacityRemaining")),
                        Positive(ReadValue(node, "Discharge", "EnergyDrained", "EnergyDrain", "Energy")))
                    : null;
            }).OfType<BatteryDrain>().Where(row => row.RemainingMwh.HasValue || row.DrainedMwh.HasValue)
            .OrderByDescending(row => row.At).Take(12).ToArray();
        return new(batteries.Length == 0 && recent.Length == 0 ? "unavailable" : "measured", now, batteries, recent);
    }

    private static string? ReadValue(XElement element, params string[] names) =>
        element.Elements().FirstOrDefault(child => names.Contains(child.Name.LocalName))?.Value
        ?? element.Attributes().FirstOrDefault(attribute => names.Contains(attribute.Name.LocalName))?.Value;

    private static double? Positive(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
        double.IsFinite(number) && number is > 0 and < uint.MaxValue ? number : null;

    private static double? Number(JsonElement root, string name, double ceiling = uint.MaxValue - 1d) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && number >= 0 && number <= ceiling ? number : null;

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Count(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var count) && count != ulong.MaxValue
            ? count.ToString(CultureInfo.InvariantCulture) : null;
}
