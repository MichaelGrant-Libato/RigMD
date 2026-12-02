namespace RigMD.Infrastructure.Windows;

/// <summary>
/// Normalizes OEM chassis and baseboard strings returned by WMI so generic placeholder
/// values do not leak into user-facing hardware labels.
/// </summary>
internal static class HardwareIdentitySanitizer
{
    private static readonly string[] Placeholders =
    [
        "default string",
        "to be filled by o.e.m.",
        "system product name",
        "system manufacturer",
        "system version",
        "base board",
        "not specified",
        "not applicable",
        "none",
        "n/a",
        "unknown",
        "standard/auto-managed"
    ];

    public static bool IsPlaceholder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var trimmed = value.Trim().TrimEnd('.');
        return Placeholders.Any(p => trimmed.Equals(p.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
    }

    public static string? CombineVendorAndModel(string? manufacturer, string? model)
    {
        var cleanModel = IsPlaceholder(model) ? null : model!.Trim();
        var cleanVendor = IsPlaceholder(manufacturer) ? null : manufacturer!.Trim();

        if (cleanModel == null && cleanVendor == null)
            return null;
        if (cleanModel == null)
            return cleanVendor;
        if (cleanVendor == null)
            return cleanModel;
        if (cleanModel.StartsWith(cleanVendor, StringComparison.OrdinalIgnoreCase))
            return cleanModel;

        return $"{cleanVendor} {cleanModel}";
    }
}
