using System.Text.RegularExpressions;
using RigMD.Application.Models;

namespace RigMD.Application.Services;

/// <summary>
/// Translates Windows Device Manager ConfigManagerErrorCode values and PnP hardware IDs
/// into plain-English categories, explanations, and safe vendor hints.
/// </summary>
public static partial class DeviceErrorClassifier
{
    public const uint CodeDisabled = 22;
    public const uint CodeMissingDriver = 28;
    public const uint CodeDisconnected = 45;

    private static readonly IReadOnlyDictionary<string, string> KnownVendors =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["8086"] = "Intel",
            ["8087"] = "Intel",
            ["1022"] = "AMD",
            ["1002"] = "AMD",
            ["10DE"] = "NVIDIA",
            ["10EC"] = "Realtek",
            ["0BDA"] = "Realtek",
            ["17AA"] = "Lenovo",
            ["14C3"] = "MediaTek",
            ["168C"] = "Qualcomm Atheros",
            ["17CB"] = "Qualcomm",
            ["104C"] = "Texas Instruments",
            ["1B21"] = "ASMedia",
            ["1912"] = "Renesas",
            ["14E4"] = "Broadcom",
            ["1180"] = "Ricoh",
        };

    [GeneratedRegex(@"^(PCI|USB|HDAUDIO|ACPI)\\(?:VEN|VID)_([0-9A-Fa-f]{4})(?:&(?:DEV|PID)_([0-9A-Fa-f]{4}))?", RegexOptions.IgnoreCase)]
    private static partial Regex HardwareIdRegex();

    public static string ClassifyCategory(uint errorCode) => errorCode switch
    {
        0 => "ok",
        CodeDisabled => "disabled",
        CodeDisconnected => "disconnected",
        CodeMissingDriver => "driver_missing",
        _ => "fault"
    };

    public static bool IsActionableWarning(uint errorCode) =>
        errorCode != 0 && errorCode != CodeDisabled && errorCode != CodeDisconnected;

    public static string GetErrorMeaning(uint errorCode) => errorCode switch
    {
        0 => "This device is working properly.",
        1 => "This device is not configured correctly in Windows (Code 1).",
        3 => "The driver for this device may be corrupted or Windows is low on resources (Code 3).",
        10 => "This device could not start (Code 10).",
        12 => "Not enough free system resources are available for this device (Code 12).",
        18 => "The drivers for this device need to be reinstalled (Code 18).",
        19 => "Windows could not start this device due to incomplete configuration data (Code 19).",
        21 => "Windows is currently removing this device (Code 21).",
        CodeDisabled => "This device is turned off (disabled) in Windows Device Manager (Code 22).",
        24 => "This device is not present, not working properly, or missing drivers (Code 24).",
        CodeMissingDriver => "Windows does not have a driver installed for this device (Code 28).",
        29 => "This device is disabled because system firmware did not assign resources to it (Code 29).",
        31 => "Windows could not load the drivers required for this device (Code 31).",
        32 => "The startup driver service for this device has been disabled (Code 32).",
        37 => "Windows could not initialize the driver for this hardware (Code 37).",
        39 => "Windows could not load the device driver because it may be missing or corrupted (Code 39).",
        43 => "Windows stopped this device because it reported a problem (Code 43).",
        CodeDisconnected => "This hardware device is not currently connected to the computer (Code 45).",
        47 => "Windows cannot use this device until the computer is restarted (Code 47).",
        52 => "Windows cannot verify the digital signature for this device's driver (Code 52).",
        _ => $"Windows Device Manager reported status code {errorCode}."
    };

    public static string ExtractHardwareHint(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return string.Empty;

        var match = HardwareIdRegex().Match(deviceId.Trim());
        if (!match.Success)
            return string.Empty;

        var bus = match.Groups[1].Value.ToUpperInvariant();
        var vendorId = match.Groups[2].Value.ToUpperInvariant();
        var productId = match.Groups[3].Success ? match.Groups[3].Value.ToUpperInvariant() : string.Empty;

        var idPrefix = bus == "USB" ? $"USB\\VID_{vendorId}" : $"{bus}\\VEN_{vendorId}";
        if (!string.IsNullOrEmpty(productId))
            idPrefix += bus == "USB" ? $"&PID_{productId}" : $"&DEV_{productId}";

        return KnownVendors.TryGetValue(vendorId, out var vendorName)
            ? $"{vendorName} {bus} hardware ({idPrefix})"
            : $"{bus} hardware ({idPrefix})";
    }

    public static string Describe(DeviceErrorDto error)
    {
        var meaning = string.IsNullOrWhiteSpace(error.ErrorMeaning)
            ? GetErrorMeaning(error.ErrorCode)
            : error.ErrorMeaning;

        var hint = string.IsNullOrWhiteSpace(error.HardwareHint)
            ? ExtractHardwareHint(error.DeviceId)
            : error.HardwareHint;

        return string.IsNullOrWhiteSpace(hint) ? meaning : $"{meaning} Hardware ID: {hint}.";
    }
}
