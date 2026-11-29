namespace VideoCombinerGUI.Tests;

public class PreviewTimelineTests
{
    private static readonly string[] Files = [@"C:\v\a.mp4", @"C:\v\b.mp4", @"C:\v\c.mp4"];

    private static IReadOnlyList<ClipSegment> ThreeClips() =>
        PreviewTimeline.Build(Files, [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)]);

    [Fact]
    public void Build_ComputesCumulativeStarts()
    {
        var segments = ThreeClips();

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40)], segments.Select(s => s.Start));
        Assert.Equal(["a.mp4", "b.mp4", "c.mp4"], segments.Select(s => s.Name));
        Assert.Equal(TimeSpan.FromSeconds(100), segments[^1].End);
    }

    [Fact]
    public void Build_UnreadableClip_TakesNoTime()
    {
        var segments = PreviewTimeline.Build(Files,
            [TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(10)]);

        Assert.Equal(TimeSpan.FromSeconds(10), segments[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(10), segments[2].Start);
    }

    [Fact]
    public void Build_MismatchedCounts_Throws()
    {
        Assert.Throws<ArgumentException>(() => PreviewTimeline.Build(Files, [TimeSpan.FromSeconds(1)]));
    }

    [Fact]
    public void Place_MapsClipsOntoTrackProportionallyToTime()
    {
        var segments = ThreeClips();
        var scale = TimeSpan.FromSeconds(100);

        // Track starts 5px in and is 400px wide, like a slider with a 10px thumb in a 410px control.
        Assert.Equal((5.0, 40.0), PreviewTimeline.Place(segments[0], scale, 5, 400));
        Assert.Equal((45.0, 120.0), PreviewTimeline.Place(segments[1], scale, 5, 400));
        Assert.Equal((165.0, 240.0), PreviewTimeline.Place(segments[2], scale, 5, 400));
    }

    [Fact]
    public void Place_ClipsPartsBeyondScale()
    {
        var segments = ThreeClips();

        // The player reports 90s for a 100s timeline: the last clip is cut at the track's end.
        var (left, width) = PreviewTimeline.Place(segments[2], TimeSpan.FromSeconds(90), 0, 900);

        Assert.Equal(400, left, 6);
        Assert.Equal(500, width, 6);
    }

    [Fact]
    public void Place_NoScaleOrWidth_ReturnsZeroWidth()
    {
        var segment = ThreeClips()[1];

        Assert.Equal(0, PreviewTimeline.Place(segment, TimeSpan.Zero, 0, 400).Width);
        Assert.Equal(0, PreviewTimeline.Place(segment, TimeSpan.FromSeconds(100), 0, 0).Width);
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
