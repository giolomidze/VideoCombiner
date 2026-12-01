using static VideoCombinerGUI.Tests.CutPlannerTests;

namespace VideoCombinerGUI.Tests;

public class SequenceTests
{
    private static TimeSpan F(int frame) => S(frame / 30.0);

    /// <summary>Equal within 10 ticks (1 µs): frame times are thirds of a millisecond.</summary>
    private static void Near(TimeSpan expected, TimeSpan actual) =>
        Assert.InRange(actual.Ticks, expected.Ticks - 10, expected.Ticks + 10);

    /// <summary>A 6 s clip split at 2 s with the middle [2, 4) removed, then a whole second clip: 2 + 2 + 6 = 10 s.</summary>
    private static Sequence SplitWithMiddleRemoved()
    {
        var source = Source();
        var other = Source();
        return Sequence.Build(
        [
            (new ClipEntry(@"C:\v\clip.mp4") { End = S(2) }, source),
            (new ClipEntry(@"C:\v\clip.mp4") { Start = S(4) }, source),
            (new ClipEntry(@"C:\v\other.mp4"), other),
        ]);
    }

    [Fact]
    public void Build_LaysPiecesEndToEnd()
    {
        var sequence = SplitWithMiddleRemoved();

        Assert.Equal([S(0), S(2), S(4)], sequence.Pieces.Select(p => p.Start));
        Assert.Equal([S(2), S(2), S(6)], sequence.Pieces.Select(p => p.Length));
        Assert.Equal(S(10), sequence.Length);
        Assert.Equal(S(4.5), sequence.Pieces[1].ToSource(S(2.5))); // 0.5 s into the second piece
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1.999, 0)]
    [InlineData(2, 1)]   // a boundary belongs to the piece that starts there
    [InlineData(4, 2)]
    [InlineData(10, 2)]  // the very end belongs to the last piece
    [InlineData(99, 2)]
    public void IndexAt_FindsThePieceShowing(double time, int expected)
    {
        Assert.Equal(expected, SplitWithMiddleRemoved().IndexAt(S(time)));
    }

    [Fact]
    public void SnapToFrame_LandsOnRealFrames_AndTheEndShowsTheLastFrame()
    {
        var sequence = SplitWithMiddleRemoved();

        Assert.Equal(F(30), sequence.SnapToFrame(S(1.01)));          // the frame shown at 1.01 s is frame 30
        Near(S(10) - S(1 / 30.0), sequence.SnapToFrame(S(10)));
    }

    [Fact]
    public void NextFrame_CrossesIntoTheNextPiece()
    {
        var sequence = SplitWithMiddleRemoved();

        Assert.Equal(F(31), sequence.NextFrame(F(30)));
        // Last frame of the first piece (1.9667 s) → first frame of the second piece (sequence 2 s, source 4 s).
        Near(S(2), sequence.NextFrame(F(59)));
    }

    [Fact]
    public void PreviousFrame_CrossesIntoThePreviousPiece()
    {
        var sequence = SplitWithMiddleRemoved();

        Near(F(59), sequence.PreviousFrame(S(2)));
        Assert.Equal(TimeSpan.Zero, sequence.PreviousFrame(TimeSpan.Zero));
    }

    [Fact]
    public void Keyframes_AreReportedInsideKeptRangesOnly()
    {
        var sequence = SplitWithMiddleRemoved();

        // Source keyframes are every second. Piece 1 keeps 0–2 s (keyframes 0, 1), piece 2 keeps 4–6 s (4, 5 → seq 2, 3),
        // piece 3 is whole (0..5 → seq 4..9).
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9],
            sequence.KeyframeTimes().Select(t => (int)Math.Round(t.TotalSeconds)));
        Assert.Equal(S(3), sequence.NextKeyframe(S(2)));
        Assert.Equal(S(2), sequence.PreviousKeyframe(S(2.5)));
    }
}
