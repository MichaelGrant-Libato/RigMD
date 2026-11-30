using RigMD.Application.Models;
using RigMD.Infrastructure.Windows;

namespace RigMD.Tests.Infrastructure;

public class LiveUsageSamplingTests
{
    [Fact]
    public void DirectAppObservation_UsesACompleteNameQuery_NotTheRankedMemoryList()
    {
        var result = SelectedAppObservation.Read("RigMDMissingApp" + Guid.NewGuid().ToString("N"));
        Assert.Equal(0, result.ProcessCount);
        Assert.Equal(0, result.MemoryMb);
    }
    [Fact]
    public void LongSamplingGapRequiresNewWarmup_AndPublishesActualWindow()
    {
        var time = new Clock();
        var sampler = new CpuUsageSampler(() => 25, time);
        sampler.Read();
        time.Milliseconds = 1500;
        Assert.Equal(25, sampler.Read());
        Assert.Equal(1.5, sampler.WindowSeconds);
        time.Milliseconds = 8000;
        Assert.Null(sampler.Read());
        Assert.Null(sampler.CapturedAt);
        time.Milliseconds = 9000;
        Assert.Equal(25, sampler.Read());
        Assert.Equal(1, sampler.WindowSeconds);
    }
    [Fact]
    public void NativeFallbackUsesKernelIncludingIdle_WithoutDoubleCountingIdle()
    {
        Assert.Equal(50, CpuUsageSampler.BusyPercent(100, 200, 100, 200, 350, 150));
        Assert.Equal(0, CpuUsageSampler.BusyPercent(100, 200, 100, 300, 400, 100));
        Assert.Equal(100, CpuUsageSampler.BusyPercent(100, 200, 100, 100, 300, 200));
        Assert.Null(CpuUsageSampler.BusyPercent(100, 200, 100, 100, 200, 100));
        Assert.Null(CpuUsageSampler.BusyPercent(100, 200, 100, 0, 300, 200));
        Assert.Null(CpuUsageSampler.BusyPercent(100, 200, 100, 400, 300, 200));
    }
    [Fact]
    public void ObservationKeepsWarmupZeroAndFailureProvenanceTogether()
    {
        var clock = new Clock(); var fail = false;
        var sampler = new CpuUsageSampler(() => fail ? throw new IOException("unavailable") : 0, clock);
        var warming = sampler.ReadObservation(); Assert.Null(warming.Value); Assert.True(warming.Primed); Assert.Null(warming.CapturedAt);
        clock.Milliseconds = 1000;
        var measured = sampler.ReadObservation(); Assert.Equal(0, measured.Value); Assert.Equal(1, measured.WindowSeconds); Assert.Equal(clock.GetUtcNow(), measured.CapturedAt);
        fail = true; clock.Milliseconds = 2000;
        var unavailable = sampler.ReadObservation(); Assert.False(unavailable.Primed); Assert.Null(unavailable.Value); Assert.Null(unavailable.CapturedAt); Assert.Null(unavailable.WindowSeconds);
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Milliseconds);
    }

    [Fact]
    public void WarmupIsUnavailable_AndShortRepeatedCallsDoNotCreateNewReadings()
    {
        var time = new Clock();
        var calls = 0;
        var sampler = new CpuUsageSampler(() => ++calls == 1 ? 100 : 53, time);
        Assert.Null(sampler.Read());
        Assert.Null(sampler.Read());
        Assert.Null(sampler.CapturedAt);
        Assert.Equal(1, calls);
        time.Milliseconds = 1000;
        Assert.Equal(53, sampler.Read());
        Assert.Equal(time.GetUtcNow(), sampler.CapturedAt);
        Assert.Equal(53, sampler.Read());
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(0, 0d)]
    [InlineData(100, 100d)]
    [InlineData(125, null)]
    [InlineData(-1, null)]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    public void RealValuesArePreserved_AndInvalidValuesNeverBecomeZero(double counter, double? expected)
    {
        var time = new Clock();
        var sampler = new CpuUsageSampler(() => counter, time);
        Assert.Null(sampler.Read());
        time.Milliseconds = 1000;
        Assert.Equal(expected, sampler.Read());
        Assert.Equal(expected.HasValue, sampler.CapturedAt.HasValue);
    }

    [Fact]
    public void CounterFailureClearsOldReading_AndRequiresFreshWarmup()
    {
        var time = new Clock();
        var fail = false;
        var sampler = new CpuUsageSampler(() => fail ? throw new InvalidOperationException() : 25, time);
        sampler.Read();
        time.Milliseconds = 1000;
        Assert.Equal(25, sampler.Read());
        fail = true;
        time.Milliseconds = 2000;
        Assert.Null(sampler.Read());
        Assert.Null(sampler.CapturedAt);
        fail = false;
        Assert.Null(sampler.Read());
        time.Milliseconds = 3000;
        Assert.Equal(25, sampler.Read());
    }

    [Theory]
    [InlineData(0UL, 0UL, false, 0d)]
    [InlineData(1024UL, 2048UL, false, 0d)]
    [InlineData(17179869184UL, 4294967296UL, true, 75d)]
    [InlineData(17179869184UL, 17179869184UL, true, 0d)]
    public void PhysicalMemoryUsesAvailableBytes_NotInstalledCapacity(ulong total, ulong available, bool valid, double percent)
    {
        var sample = WmiMemoryProvider.FromPhysicalBytes(total, available);
        Assert.Equal(valid, sample.UsageAvailable);
        if (valid) Assert.Equal(percent, sample.UsagePercent);
    }

    [Fact]
    public void SustainedBurst_SmoothsTransientCpuSpike_AndRetainsSustainedLoad()
    {
        // Step sequence producing busy percents of 95%, 10%, 10% (kernel includes idle in Windows GetSystemTimes).
        var spikeTimeline = new Queue<(ulong Idle, ulong Kernel, ulong User)>(
        [
            (0, 0, 0),
            (5, 80, 20),
            (95, 175, 25),
            (185, 270, 30)
        ]);
        var ramSamples = new Queue<MemoryStatsDto>(
        [
            new() { UsageAvailable = true, TotalGb = 16, UsedGb = 14.4, UsagePercent = 90 },
            new() { UsageAvailable = true, TotalGb = 16, UsedGb = 6.4, UsagePercent = 40 },
            new() { UsageAvailable = true, TotalGb = 16, UsedGb = 6.72, UsagePercent = 42 }
        ]);

        var spikeResult = WmiCpuProvider.SampleSustainedBurst(
            () => spikeTimeline.Dequeue(),
            () => ramSamples.Dequeue(),
            _ => { });

        Assert.Equal(3, spikeResult.SampleCount);
        Assert.Equal(10, spikeResult.CpuPercent!.Value, 1);
        Assert.NotNull(spikeResult.RamSample);
        Assert.Equal(42, spikeResult.RamSample!.UsagePercent);
        Assert.Equal(6.72, spikeResult.RamSample.UsedGb);

        // Sustained overload across all 3 windows (90%, 88%, 92% -> median = 90%).
        var sustainedTimeline = new Queue<(ulong Idle, ulong Kernel, ulong User)>(
        [
            (0, 0, 0),
            (10, 80, 20),
            (22, 162, 38),
            (30, 240, 60)
        ]);

        var sustainedResult = WmiCpuProvider.SampleSustainedBurst(
            () => sustainedTimeline.Dequeue(),
            null,
            _ => { });

        Assert.Equal(3, sustainedResult.SampleCount);
        Assert.Equal(90, sustainedResult.CpuPercent!.Value, 1);
    }

    [Theory]
    [InlineData("LENOVO", "21NS0001US", "LENOVO 21NS0001US")]
    [InlineData("LENOVO", "LENOVO ThinkPad X1 Carbon", "LENOVO ThinkPad X1 Carbon")]
    [InlineData("System manufacturer", "Default string", null)]
    [InlineData("To be filled by O.E.M.", "System Product Name", null)]
    [InlineData(null, "Standard/Auto-Managed", null)]
    public void HardwareIdentitySanitizer_FiltersPlaceholders_AndAvoidsDuplicateVendor(
        string? manufacturer,
        string? model,
        string? expected)
    {
        Assert.Equal(expected, HardwareIdentitySanitizer.CombineVendorAndModel(manufacturer, model));
    }

    [Fact]
    public void SelectBusiestDiskIo_IgnoresTotal_ClampsPercent_AndPicksHighestQueue()
    {
        var io = WmiStorageProvider.SelectBusiestDiskIo(
        [
            ("_Total", 99.0, 5.0),
            ("1 D:", 12.0, 0.2),
            ("0 C:", 108.5, 3.45)
        ]);

        Assert.True(io.QuerySucceeded);
        Assert.Equal("0 C:", io.BusiestDiskName);
        Assert.Equal(100.0, io.ActiveTimePercent);
        Assert.Equal(3.45, io.AvgQueueLength);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void HasPendingRebootFlags_CombinesCbsAndWindowsUpdateFlags(bool cbs, bool wu, bool expected)
    {
        Assert.Equal(expected, WmiOperatingSystemProvider.HasPendingRebootFlags(cbs, wu));
    }
}
