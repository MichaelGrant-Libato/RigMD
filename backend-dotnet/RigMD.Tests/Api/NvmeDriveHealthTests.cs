using System.Buffers.Binary;
using RigMD.Api.Services;

namespace RigMD.Tests.Api;

public sealed class NvmeDriveHealthTests
{
    [Fact]
    public void ReadsHealthWithWearAboveOneHundredAndKeepsMediaErrorsSeparate()
    {
        var log = new byte[512];
        log[0] = 0x05;
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), 318);
        log[3] = 95;
        log[5] = 104;
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(128), 42_700);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(160), 3);

        var reading = Assert.IsType<NvmeDriveHealth.Reading>(NvmeDriveHealth.Parse(log));
        Assert.Equal(45, reading.Temperature);
        Assert.Equal(104, reading.Wear);
        Assert.Equal(42_700, (long)reading.PowerOnHours);
        Assert.Contains(reading.Details, item => item.Label == "Media and data integrity errors" && item.Value == "3");
        Assert.Contains(reading.Details, item => item.Label == "Critical warnings" && item.Value.Contains("Degraded reliability"));
    }

    [Fact]
    public void EmptyAndTruncatedDataStayUnavailable()
    {
        Assert.Null(NvmeDriveHealth.Parse(new byte[512]));
        Assert.Null(NvmeDriveHealth.Parse(new byte[511]));
    }
}
