namespace VideoCombinerGUI.Tests;

public class CutPlannerTests
{
    internal static TimeSpan S(double seconds) => TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    /// <summary>
    /// A 6 s, 30 fps clip with a keyframe every second. With B-frames, each keyframe is decoded 2 frames before it's
    /// shown (like the x264/nvenc clips used to verify the rules).
    /// </summary>
    internal static SourceInfo Source(bool bFrames = true, string codec = "h264", string profile = "High",
        Func<int, bool>? cleanKeyframe = null)
    {
        var delay = bFrames ? 2 / 30.0 : 0;
        var frames = Enumerable.Range(0, 180).Select(i => new VideoFrame(S(i / 30.0), S(i / 30.0 - delay))).ToList();
        var keyframes = Enumerable.Range(0, 6)
            .Select(i => new Keyframe(S(i), S(i - delay), cleanKeyframe?.Invoke(i) ?? true)).ToList();
        return new SourceInfo
        {
            FilePath = @"C:\v\clip.mp4",
            StartTime = TimeSpan.Zero,
            Duration = S(6),
            VideoCodec = codec,
            Profile = profile,
            PixelFormat = "yuv420p",
            HasBFrames = bFrames,
            Frames = frames,
            Keyframes = keyframes,
        };
    }

    private static ClipEntry Entry(double? start, double? end, CutMode mode = CutMode.Snap) =>
        new(@"C:\v\clip.mp4")
        {
            Start = start is { } s ? S(s) : null,
            End = end is { } e ? S(e) : null,
            Mode = mode,
        };

    [Theory]
    [InlineData(2.4, 2.0)]
    [InlineData(2.0, 2.0)]
    [InlineData(0.5, 0.0)]
    [InlineData(5.9, 5.0)]
    public void SnapStart_GoesBackToKeyframe(double time, double expected)
    {
        Assert.Equal(S(expected), CutPlanner.SnapStart(Source(), S(time)));
    }

    [Fact]
    public void SnapStart_SkipsUncleanKeyframes()
    {
        // Open GOP: keyframes 2 and 3 have leading pictures that reference the previous GOP.
        var source = Source(cleanKeyframe: i => i is not (2 or 3));

        Assert.Equal(S(1), CutPlanner.SnapStart(source, S(3.5)));
    }

    [Theory]
    [InlineData(2.4, 3.0)]
    [InlineData(3.0, 3.0)]
    [InlineData(5.5, null)] // past the last keyframe: to the end of the file
    public void SnapEnd_WithBFrames_GoesForwardToKeyframe(double end, double? expected)
    {
        Assert.Equal(expected is { } e ? S(e) : null, CutPlanner.SnapEnd(Source(), S(end)));
    }

    [Fact]
    public void SnapEnd_WithoutBFrames_IsExact()
    {
        Assert.Equal(S(2.4), CutPlanner.SnapEnd(Source(bFrames: false), S(2.4)));
    }

    [Fact]
    public void ResolveEnd_KeepsTheFrameAtThePlayhead()
    {
        // The frame shown at 2.40 s is the last one kept, so the exclusive end is the next frame (2.4333 s).
        var end = CutPlanner.ResolveEnd(Source(bFrames: false), CutMode.Snap, S(2.41));

        Assert.Equal(S(73 / 30.0), end);
    }

    [Fact]
    public void ResolveStart_Precise_UsesTheFrameAtThePlayhead_ButFallsBackToSnapForHevc()
    {
        Assert.Equal(S(72 / 30.0), CutPlanner.ResolveStart(Source(), CutMode.Precise, S(2.41)));
        Assert.Equal(S(2), CutPlanner.ResolveStart(Source(codec: "hevc", profile: "Main"), CutMode.Precise, S(2.41)));
    }

    [Fact]
    public void Plan_Untrimmed_IsWholeFile()
    {
        var piece = Assert.IsType<CopyPiece>(Assert.Single(CutPlanner.Plan(Entry(null, null), Source())));

        Assert.True(piece.IsWholeFile);
        Assert.Equal(S(6), piece.Length);
    }

    [Fact]
    public void Plan_Snap_UsesKeyframePtsForInAndKeyframeDtsForOut()
    {
        var piece = Assert.IsType<CopyPiece>(Assert.Single(CutPlanner.Plan(Entry(2, 4), Source())));

        Assert.Equal(S(2), piece.InPoint);
        Assert.Equal(S(4 - 2 / 30.0), piece.OutPoint); // the keyframe at 4 s is decoded at 3.9333 s
        Assert.Equal(S(2), piece.Length);
    }

    [Fact]
    public void Plan_Snap_StartOnly_HasNoOutPoint()
    {
        var piece = Assert.IsType<CopyPiece>(Assert.Single(CutPlanner.Plan(Entry(3, null), Source())));

        Assert.Equal(S(3), piece.InPoint);
        Assert.Null(piece.OutPoint);
        Assert.Equal(S(3), piece.Length);
    }

    [Fact]
    public void Plan_Precise_ReencodesHeadAndTail_CopiesTheMiddle()
    {
        var pieces = CutPlanner.Plan(Entry(2.4, 4.5, CutMode.Precise), Source());

        Assert.Equal(3, pieces.Count);
        var head = Assert.IsType<EncodePiece>(pieces[0]);
        Assert.Equal((S(2.4), S(0.6)), (head.Start, head.Length));
        var middle = Assert.IsType<CopyPiece>(pieces[1]);
        Assert.Equal((S(3), S(4 - 2 / 30.0), S(1)), (middle.InPoint!.Value, middle.OutPoint!.Value, middle.Length));
        var tail = Assert.IsType<EncodePiece>(pieces[2]);
        Assert.Equal((S(4), S(0.5)), (tail.Start, tail.Length));
        Assert.Equal(S(2.1), TimeSpan.FromTicks(pieces.Sum(p => p.Length.Ticks)));
    }

    [Fact]
    public void Plan_Precise_OnKeyframes_IsPureCopy()
    {
        var piece = Assert.IsType<CopyPiece>(Assert.Single(CutPlanner.Plan(Entry(2, 4, CutMode.Precise), Source())));

        Assert.Equal(S(2), piece.InPoint);
    }

    [Fact]
    public void Plan_Precise_WithoutBFrames_NeedsNoTail()
    {
        var pieces = CutPlanner.Plan(Entry(2.4, 4.5, CutMode.Precise), Source(bFrames: false));

        Assert.Equal(2, pieces.Count);
        Assert.IsType<EncodePiece>(pieces[0]);
        var copy = Assert.IsType<CopyPiece>(pieces[1]);
        Assert.Equal(S(4.5), copy.OutPoint); // exact: decode order = display order
    }

    [Fact]
    public void Plan_Precise_WithinOneGop_ReencodesEverything()
    {
        var piece = Assert.IsType<EncodePiece>(Assert.Single(CutPlanner.Plan(Entry(2.2, 2.8, CutMode.Precise), Source())));

        Assert.Equal((S(2.2), S(0.6)), (piece.Start, piece.Length));
    }

    [Fact]
    public void Plan_PreciseOnHevc_FallsBackToLosslessSnap()
    {
        var source = Source(codec: "hevc", profile: "Main");

        Assert.NotNull(source.PreciseUnavailableReason);
        var piece = Assert.IsType<CopyPiece>(Assert.Single(CutPlanner.Plan(Entry(2.4, 4.5, CutMode.Precise), source)));
        Assert.Equal(S(2), piece.InPoint);
    }

    [Theory]
    [InlineData("h264", "High", "yuv420p", true)]
    [InlineData("h264", "Constrained Baseline", "yuv420p", true)]
    [InlineData("h264", "High 10", "yuv420p10le", false)]
    [InlineData("hevc", "Main", "yuv420p", false)]
    public void PreciseUnavailableReason_OnlyFor8Bit420H264(string codec, string profile, string pixFmt, bool ok)
    {
        var source = new SourceInfo
        {
            FilePath = "x", StartTime = default, Duration = default, VideoCodec = codec, Profile = profile,
            PixelFormat = pixFmt, Frames = [], Keyframes = [],
        };

        Assert.Equal(ok, source.PreciseUnavailableReason is null);
    }

    [Fact]
    public void Incompatibility_NamesTheFirstClipThatDiffers()
    {
        static SourceInfo Clip(string name, string codec, int width = 1920) => new()
        {
            FilePath = $@"C:\v\{name}", StartTime = default, Duration = default, VideoCodec = codec,
            PixelFormat = "yuv420p", Width = width, Height = 1080, AudioCodec = "aac", Frames = [], Keyframes = [],
        };

        Assert.Null(SourceInfo.Incompatibility([Clip("a.MOV", "hevc"), Clip("b.MOV", "hevc")]));
        Assert.StartsWith("c.mp4 (H264", SourceInfo.Incompatibility([Clip("a.MOV", "hevc"), Clip("b.MOV", "hevc"), Clip("c.mp4", "h264")]));
        Assert.StartsWith("b.MOV (HEVC 1280x1080", SourceInfo.Incompatibility([Clip("a.MOV", "hevc"), Clip("b.MOV", "hevc", 1280)]));
    }

    [Fact]
    public void PreviousAndNextKeyframe_StepFromThePlayhead()
    {
        var source = Source();

        Assert.Equal(S(2), CutPlanner.PreviousKeyframe(source, S(3)));
        Assert.Equal(S(3), CutPlanner.PreviousKeyframe(source, S(3.5)));
        Assert.Equal(S(4), CutPlanner.NextKeyframe(source, S(3)));
        Assert.Null(CutPlanner.PreviousKeyframe(source, S(0)));
        Assert.Null(CutPlanner.NextKeyframe(source, S(5)));
    }
}

public class SourceInfoParserTests
{
    [Fact]
    public void ParsePackets_FindsKeyframesAndMarksOpenGopOnesUnclean()
    {
        // Decode order. After the keyframe at 1.0, the packet at 0.9667 is a leading picture (shown before it).
        const string csv = """
            0.000000 s,-0.066667 s,K__
            0.100000 s,-0.033333 s,___
            0.033333 s,0.000000 s,___
            1.000000 s,0.900000 s,K__
            0.966667 s,0.933333 s,___
            1.033333 s,0.966667 s,___
            2.000000 s,N/A,K__
            """;

        var (frames, keyframes) = SourceInfoParser.ParsePackets(csv.Replace("\r", ""));

        Assert.Equal(7, frames.Count);
        Assert.Equal(TimeSpan.Zero, frames[0].Pts); // sorted by presentation time
        Assert.Equal(3, keyframes.Count);
        Assert.True(keyframes[0].IsClean);
        Assert.False(keyframes[1].IsClean);
        Assert.Equal(TimeSpan.FromSeconds(0.9), keyframes[1].Dts);
        Assert.Null(keyframes[2].Dts);
    }

    [Theory]
    [InlineData("12.345000 s", 12.345)]
    [InlineData("-0.066667 s", -0.066667)]
    public void ParseSeconds_ReadsUnitValues(string value, double expected)
    {
        Assert.Equal(expected, SourceInfoParser.ParseSeconds(value)!.Value.TotalSeconds, 6);
    }

    [Theory]
    [InlineData("N/A")]
    [InlineData("12.3")]
    public void ParseSeconds_RejectsMissingOrUnitless(string value)
    {
        Assert.Null(SourceInfoParser.ParseSeconds(value));
    }

    [Fact]
    public void ParseKeyValues_AndTimeBase()
    {
        var values = SourceInfoParser.ParseKeyValues("codec_name=h264\nprofile=Constrained Baseline\ntime_base=1/15360\ncolor_space=unknown\n");

        Assert.Equal("Constrained Baseline", values["profile"]);
        Assert.Equal(15360, SourceInfoParser.ParseTimeBaseDenominator(values["time_base"]));
        Assert.Null(SourceInfoParser.KnownColorValue(values, "color_space"));
    }
}

public class ConcatListTests
{
    [Fact]
    public void Build_WritesCutDirectivesWithInvariantSixDecimals()
    {
        var text = ConcatList.Build(
        [
            new ConcatItem(@"C:\v\a.mp4"),
            new ConcatItem(@"C:\v\b.mp4", TimeSpan.FromSeconds(2), TimeSpan.FromTicks(19_333_330), TimeSpan.FromSeconds(1.5)),
        ]);

        Assert.Equal(
            "file 'C:\\v\\a.mp4'\n" +
            "file 'C:\\v\\b.mp4'\ninpoint 2.000000\noutpoint 1.933333\nduration 1.500000\n",
            text);
    }

    [Fact]
    public void Build_DoesNotUseTheCurrentCultureDecimalSeparator()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Contains("inpoint 2.500000", ConcatList.Build([new ConcatItem("a", TimeSpan.FromSeconds(2.5))]));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(@"C:\v\a.mp4", @"'C:\v\a.mp4'")]
    [InlineData(@"C:\v\Crime d'Amour.mp4", @"'C:\v\Crime d'\''Amour.mp4'")]
    public void Quote_EscapesSingleQuotes(string path, string expected)
    {
        Assert.Equal(expected, ConcatList.Quote(path));
    }

    [Fact]
    public void FromPiece_WholeFileHasNoDirectives()
    {
        Assert.Equal(new ConcatItem("a"), ConcatList.FromPiece(new CopyPiece("a", null, null, TimeSpan.FromSeconds(3))));
    }
}
