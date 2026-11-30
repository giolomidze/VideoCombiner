namespace VideoCombinerGUI.Tests;

public class TimelineLayoutTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Place_MapsRangesOntoTrackProportionallyToTime()
    {
        // Track starts 5px in and is 400px wide, like a slider with a 10px thumb in a 410px control.
        Assert.Equal((5.0, 40.0), TimelineLayout.Place(S(0), S(10), S(100), 5, 400));
        Assert.Equal((45.0, 120.0), TimelineLayout.Place(S(10), S(30), S(100), 5, 400));
        Assert.Equal((165.0, 240.0), TimelineLayout.Place(S(40), S(60), S(100), 5, 400));
    }

    [Fact]
    public void Place_ClipsPartsBeyondScale()
    {
        var (left, width) = TimelineLayout.Place(S(40), S(60), S(90), 0, 900);

        Assert.Equal(400, left, 6);
        Assert.Equal(500, width, 6);
    }

    [Fact]
    public void Place_NoScaleOrWidth_ReturnsZeroWidth()
    {
        Assert.Equal(0, TimelineLayout.Place(S(10), S(30), TimeSpan.Zero, 0, 400).Width);
        Assert.Equal(0, TimelineLayout.Place(S(10), S(30), S(100), 0, 0).Width);
    }

    [Fact]
    public void X_IsTheStartOfAZeroLengthRange()
    {
        Assert.Equal(205, TimelineLayout.X(S(50), S(100), 5, 400));
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(65.7, "01:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(37230, "10:20:30")]
    [InlineData(-5, "00:00")]
    public void FormatTime_FormatsMinutesOrHours(double seconds, string expected)
    {
        Assert.Equal(expected, TimelineLayout.FormatTime(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void FormatPreciseTime_AddsMilliseconds()
    {
        Assert.Equal("01:05.250", TimelineLayout.FormatPreciseTime(TimeSpan.FromSeconds(65.25)));
    }
}
