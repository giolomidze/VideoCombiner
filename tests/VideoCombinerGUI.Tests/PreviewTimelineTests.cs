namespace VideoCombinerGUI.Tests;

public class PreviewTimelineTests
{
    private static readonly string[] Files = [@"C:\v\a.mp4", @"C:\v\b.mp4", @"C:\v\c.mp4"];

    private static IReadOnlyList<ClipSegment> ThreeClips() =>
        PreviewTimeline.Build(Files, [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)]);

    [Fact]
    public void Build_ComputesCumulativeStartsAndFractions()
    {
        var segments = ThreeClips();

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40)], segments.Select(s => s.Start));
        Assert.Equal([0.1, 0.3, 0.6], segments.Select(s => Math.Round(s.Fraction, 6)));
        Assert.Equal(["a.mp4", "b.mp4", "c.mp4"], segments.Select(s => s.Name));
        Assert.Equal(TimeSpan.FromSeconds(100), segments[^1].End);
    }

    [Fact]
    public void Build_UnreadableClip_GetsZeroWidth()
    {
        var segments = PreviewTimeline.Build(Files,
            [TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(10)]);

        Assert.Equal(0, segments[1].Fraction);
        Assert.Equal(TimeSpan.FromSeconds(10), segments[2].Start);
    }

    [Fact]
    public void Build_AllDurationsUnknown_SplitsEvenly()
    {
        var segments = PreviewTimeline.Build(Files, [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]);

        Assert.All(segments, s => Assert.Equal(1.0 / 3, s.Fraction, 6));
    }

    [Fact]
    public void Build_MismatchedCounts_Throws()
    {
        Assert.Throws<ArgumentException>(() => PreviewTimeline.Build(Files, [TimeSpan.FromSeconds(1)]));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(9.999, 0)]
    [InlineData(10, 1)]
    [InlineData(39, 1)]
    [InlineData(40, 2)]
    [InlineData(100, 2)]
    [InlineData(500, 2)]
    public void IndexAt_ReturnsClipPlayingAtTime(double seconds, int expected)
    {
        Assert.Equal(expected, PreviewTimeline.IndexAt(ThreeClips(), TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void IndexAt_Empty_ReturnsMinusOne()
    {
        Assert.Equal(-1, PreviewTimeline.IndexAt([], TimeSpan.Zero));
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
        Assert.Equal(expected, PreviewTimeline.FormatTime(TimeSpan.FromSeconds(seconds)));
    }
}
