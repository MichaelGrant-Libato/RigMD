using RigMD.Application.Models;

namespace RigMD.Application.Contracts.Providers;

public interface ICpuProvider
{
    CpuStatsDto GetCpuStats();
    CpuStatsDto GetCpuInventory() => GetCpuStats();
    void RefreshActivity(CpuStatsDto cpu) { }
    void RefreshSustainedActivity(CpuStatsDto cpu, MemoryStatsDto? ram = null) => RefreshActivity(cpu);
}

public interface IGpuProvider
{
    GpuStatsDto GetGpuStats();
}

public interface IMemoryProvider
{
    MemoryStatsDto GetMemoryStats();
}

public interface IOperatingSystemProvider
{
    string GetDeviceName();
    string GetOsVersion();
    string GetSystemAge();
    string? GetSystemModel() => null;
    bool? IsPendingReboot() => null;
}

public interface IStorageProvider
{
    string GetPrimaryStorageType();
    List<StorageDriveDto> GetStorageDrives();
    List<DiskVolumeDto> GetAllDisks();
    DiskIoStatsDto? GetDiskIoStats() => null;
}

public interface IMotherboardProvider
{
    string GetChipsetDriver();
}

public interface IProcessProvider
{
    ProcessInsightsDto GetProcessInsights();
    AppProcessObservationDto ObserveApp(string processName) => new(null, null);
}

public interface INetworkProvider
{
    NetworkStatsDto GetNetworkStats();
    NetworkStatsDto GetAdapterSnapshot() => GetNetworkStats();
}

public interface IBatteryProvider
{
    BatteryStatsDto? GetBatteryStats();
}

public interface IDeviceTypeProvider
{
    string GetDeviceType();
}

public interface IPowerProvider
{
    string GetActivePowerPlan();
}

public interface IDisplayProvider
{
    int? GetConnectedDisplays();
    List<DisplayStatsDto> GetDisplays();
}

public interface IWindowsSystemProfileService
{
    HardwareProfileDto GetLiveSystemProfile();
    HardwareProfileDto GetDeviceInventory() => GetLiveSystemProfile();

    HardwarePresenceProbeDto GetHardwarePresenceProbe()
    {
        var profile = GetLiveSystemProfile();
        return profile.Presence ?? new HardwarePresenceProbeDto
        {
            DeviceType = profile.DeviceType,
            HasBattery = profile.Battery?.HasBattery == true,
            HasGpu = profile.Gpu.HasGpu,
            HasDedicatedGpu = profile.Gpu.HasDedicatedGpu,
            GpuName = profile.Gpu.Name,
            GpuType = profile.Gpu.Type
        };
    }
}
