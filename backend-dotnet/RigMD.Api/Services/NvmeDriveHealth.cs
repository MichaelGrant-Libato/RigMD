using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RigMD.Api.Services;

internal static class NvmeDriveHealth
{
    internal const string Source = "NVMe SMART log";
    private const int LogLength = 512;
    private const int QueryHeaderLength = 8;
    private const int ProtocolLength = 40;
    private const uint QueryStorageProperty = 0x002D1400;
    private static readonly SemaphoreSlim ReadGate = new(1, 1);

    internal sealed record Reading(double? Temperature, int Wear, BigInteger PowerOnHours, DriveHealthDetail[] Details);

    internal static async Task<Reading?> TryReadAsync(string? devicePath, CancellationToken token)
    {
        if (devicePath == null || !devicePath.StartsWith(@"\\?\", StringComparison.Ordinal) || !ReadGate.Wait(0)) return null;
        var pending = Task.Run(() =>
        {
            try { return Read(devicePath); }
            finally { ReadGate.Release(); }
        });
        try { return await pending.WaitAsync(TimeSpan.FromSeconds(3), token); }
        catch (TimeoutException) { return null; }
    }

    private static Reading? Read(string devicePath)
    {
        // The path belongs to the Windows disk identified in the current request. Open for metadata access only.
        using var handle = CreateFile(devicePath, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;

        var input = new byte[QueryHeaderLength + ProtocolLength + LogLength];
        Write(input, 0, 50); // StorageDeviceProtocolSpecificProperty
        Write(input, 8, 3);  // ProtocolTypeNvme
        Write(input, 12, 2); // NVMeDataTypeLogPage
        Write(input, 16, 2); // SMART / Health Information log
        Write(input, 24, ProtocolLength);
        Write(input, 28, LogLength);
        var output = new byte[input.Length];
        if (!DeviceIoControl(handle, QueryStorageProperty, input, input.Length, output, output.Length, out var length, IntPtr.Zero) ||
            length < QueryHeaderLength + ProtocolLength || length > output.Length) return null;

        var offset = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(24));
        if (offset < ProtocolLength || offset > length - QueryHeaderLength - LogLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(28)) < LogLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(8)) != 3 ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(12)) != 2) return null;
        return Parse(output.AsSpan(QueryHeaderLength + (int)offset, LogLength));
    }

    internal static Reading? Parse(ReadOnlySpan<byte> log)
    {
        if (log.Length != LogLength || log.IndexOfAnyExcept((byte)0) < 0 || log[3] > 100) return null;
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        var warning = log[0];
        var warnings = new List<string>();
        if ((warning & 1) != 0) warnings.Add("Low spare capacity");
        if ((warning & 2) != 0) warnings.Add("Temperature threshold");
        if ((warning & 4) != 0) warnings.Add("Degraded reliability");
        if ((warning & 8) != 0) warnings.Add("Read-only media");
        if ((warning & 16) != 0) warnings.Add("Volatile memory backup failure");
        if ((warning & ~31) != 0) warnings.Add($"Additional warning bits (0x{warning & ~31:X2})");
        return new(kelvin is >= 273 and <= 423 ? kelvin - 273 : null, log[5], Counter(log, 128),
        [
            new("Critical warnings", warnings.Count == 0 ? "None reported" : string.Join(", ", warnings), Source),
            new("Available spare", Percent(log[3]), Source),
            new("Media and data integrity errors", Counter(log, 160).ToString(CultureInfo.InvariantCulture), Source),
            new("Unsafe shutdowns", Counter(log, 144).ToString(CultureInfo.InvariantCulture), Source),
            new("Power cycles", Counter(log, 112).ToString(CultureInfo.InvariantCulture), Source)
        ]);
    }

    private static string Percent(byte number) => number.ToString(CultureInfo.InvariantCulture) + "%";
    private static BigInteger Counter(ReadOnlySpan<byte> log, int offset) => new(log.Slice(offset, 16), isUnsigned: true);
    private static void Write(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode, byte[] input, int inputLength,
        [Out] byte[] output, int outputLength, out int returned, IntPtr overlapped);
}
