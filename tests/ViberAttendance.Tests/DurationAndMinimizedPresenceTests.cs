using ViberAttendance.Core.Attendance;

namespace ViberAttendance.Tests;

public sealed class DurationAndMinimizedPresenceTests
{
    [Fact]
    public void DurationKeepsTheClockAndAddsWholeMinutes()
    {
        var text = DurationText.Format(TimeSpan.FromMinutes(62) + TimeSpan.FromSeconds(5));

        Assert.Contains("01:02:05", text, StringComparison.Ordinal);
        Assert.Contains("62分钟", text, StringComparison.Ordinal);
    }
}
