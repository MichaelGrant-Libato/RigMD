using System.Management;
using RigMD.Application.Contracts.Providers;

namespace RigMD.Infrastructure.Windows;

public class WmiMotherboardProvider : IMotherboardProvider
{
    public string GetChipsetDriver()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            searcher.Options.Timeout = TimeSpan.FromSeconds(2);
            foreach (ManagementObject obj in searcher.Get())
            using (obj)
            {
                var combined = HardwareIdentitySanitizer.CombineVendorAndModel(
                    obj["Manufacturer"]?.ToString(),
                    obj["Product"]?.ToString());
                if (!string.IsNullOrWhiteSpace(combined))
                {
                    return combined;
                }
            }
        }
        catch
        {
            // Ignore WMI query failure and fall back to Unavailable.
        }

        return "Unavailable";
    }
}
