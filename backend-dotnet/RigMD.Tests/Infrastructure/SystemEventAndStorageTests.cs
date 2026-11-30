using RigMD.Infrastructure.Windows;

namespace RigMD.Tests.Infrastructure;

public class SystemEventAndStorageTests
{
    [Fact]
    public void ParseRenderedEventsXml_FiltersCleanPowerButtonHold_AndRetainsRealCrashTdrAndWhea()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="Microsoft-Windows-Kernel-Power" />
                <EventID>41</EventID>
                <Level>1</Level>
                <TimeCreated SystemTime="2026-11-28T10:00:00.000Z" />
              </System>
              <EventData>
                <Data Name="BugcheckCode">0</Data>
                <Data Name="PowerButtonTimestamp">133772112000000000</Data>
              </EventData>
            </Event>
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="Microsoft-Windows-Kernel-Power" />
                <EventID>41</EventID>
                <Level>1</Level>
                <TimeCreated SystemTime="2026-11-28T11:00:00.000Z" />
              </System>
              <EventData>
                <Data Name="BugcheckCode">239</Data>
                <Data Name="PowerButtonTimestamp">0</Data>
              </EventData>
            </Event>
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="Display" />
                <EventID>4101</EventID>
                <Level>3</Level>
                <TimeCreated SystemTime="2026-11-28T12:00:00.000Z" />
              </System>
              <RenderingInfo>
                <Message>Display driver nvlddmkm stopped responding and has successfully recovered.</Message>
              </RenderingInfo>
            </Event>
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="Microsoft-Windows-WHEA-Logger" />
                <EventID>18</EventID>
                <Level>2</Level>
                <TimeCreated SystemTime="2026-11-28T13:00:00.000Z" />
              </System>
              <RenderingInfo>
                <Message>A fatal hardware error has occurred.</Message>
              </RenderingInfo>
            </Event>
            """;

        var parsed = WindowsSystemProfileService.ParseRenderedEventsXml(xml);

        Assert.Equal(3, parsed.Count);
        Assert.DoesNotContain(parsed, e => e.EventId == 41 && !e.Message.Contains("0xEF"));
        Assert.Contains(parsed, e => e.EventId == 41 && e.Message.Contains("BugCheck 0xEF"));
        Assert.Contains(parsed, e => e.EventId == 4101 && e.Message.Contains("TDR Event 4101"));
        Assert.Contains(parsed, e => e.EventId == 18 && e.Message.Contains("WHEA Event 18"));
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(1, null, false)]
    [InlineData(5, null, false)]
    [InlineData(2, null, true)]
    [InlineData(0, new ushort[] { 2 }, false)]
    [InlineData(0, new ushort[] { 5 }, true)]
    [InlineData(0, new ushort[] { 6 }, true)]
    public void ReportsModernHealthWarning_DistinguishesUnhealthyFromUnknown(
        int? healthStatus,
        ushort[]? operationalStatuses,
        bool expected)
    {
        Assert.Equal(expected, WmiStorageProvider.ReportsModernHealthWarning(healthStatus, operationalStatuses));
    }
}
