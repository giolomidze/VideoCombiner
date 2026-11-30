namespace VideoCombinerGUI;

/// <summary>One list entry's place in the sequence: source range [From, To) shown at [Start, End).</summary>
public sealed record SequencePiece(ClipEntry Entry, SourceInfo Source, TimeSpan From, TimeSpan To, TimeSpan Start)
{
    public TimeSpan Length => To - From;
    public TimeSpan End => Start + Length;

    /// <summary>Source time for a sequence time inside this piece.</summary>
    public TimeSpan ToSource(TimeSpan sequenceTime) => From + (sequenceTime - Start);

    public TimeSpan ToSequence(TimeSpan sourceTime) => Start + (sourceTime - From);
}

/// <summary>
/// The clip list laid end to end, exactly as Combine will join it (each piece's length is
/// <see cref="CutPlanner.Length"/>). Maps between sequence time (the timeline/playhead) and each piece's source
/// time, and steps between real frames, so the playhead always sits on a frame that exists.
/// </summary>
public sealed class Sequence
{
    public Sequence(IReadOnlyList<SequencePiece> pieces)
    {
        Pieces = pieces;
    }

    public IReadOnlyList<SequencePiece> Pieces { get; }

    public TimeSpan Length => Pieces.Count == 0 ? TimeSpan.Zero : Pieces[^1].End;

    public static Sequence Build(IEnumerable<(ClipEntry Entry, SourceInfo Source)> entries)
    {
        var pieces = new List<SequencePiece>();
        var start = TimeSpan.Zero;
        foreach (var (entry, source) in entries)
        {
            var from = entry.Start ?? source.StartTime;
            var to = entry.End ?? source.End;
            var piece = new SequencePiece(entry, source, from, to, start);
            pieces.Add(piece);
            start = piece.End;
        }
        return new Sequence(pieces);
    }

    /// <summary>
    /// The piece showing at <paramref name="time"/>: a time on a boundary belongs to the piece that starts there,
    /// and the very end belongs to the last piece. -1 when empty.
    /// </summary>
    public int IndexAt(TimeSpan time)
    {
        if (Pieces.Count == 0) return -1;
        for (var i = 0; i < Pieces.Count; i++)
        {
            if (time < Pieces[i].End) return i;
        }
        return Pieces.Count - 1;
    }

    /// <summary>
    /// The sequence time of the frame shown at <paramref name="time"/> (its presentation time, mapped into the
    /// sequence). At the very end, the last piece's last frame.
    /// </summary>
    public TimeSpan SnapToFrame(TimeSpan time)
    {
        var i = IndexAt(time);
        if (i < 0) return TimeSpan.Zero;
        var piece = Pieces[i];
        var source = Clamp(piece.ToSource(time), piece.From, LastFrameBefore(piece, piece.To));
        return piece.ToSequence(Max(CutPlanner.FrameAt(piece.Source, source), piece.From));
    }

    /// <summary>The next frame after the one shown at <paramref name="time"/>, crossing into the next piece.</summary>
    public TimeSpan NextFrame(TimeSpan time)
    {
        var current = SnapToFrame(time);
        var i = IndexAt(current);
        if (i < 0) return TimeSpan.Zero;
        var piece = Pieces[i];
        var next = CutPlanner.FrameAfter(piece.Source, piece.ToSource(current));
        if (next < piece.To) return piece.ToSequence(next);
        return i + 1 < Pieces.Count ? Pieces[i + 1].Start : current;
    }

    /// <summary>The frame before the one shown at <paramref name="time"/>, crossing into the previous piece.</summary>
    public TimeSpan PreviousFrame(TimeSpan time)
    {
        var current = SnapToFrame(time);
        var i = IndexAt(current);
        if (i < 0) return TimeSpan.Zero;
        var piece = Pieces[i];
        var source = piece.ToSource(current);
        if (source > piece.From)
        {
            var previous = CutPlanner.FrameAt(piece.Source, source - TimeSpan.FromTicks(1));
            return piece.ToSequence(Max(previous, piece.From));
        }
        if (i == 0) return current;
        var before = Pieces[i - 1];
        return before.ToSequence(LastFrameBefore(before, before.To));
    }

    /// <summary>Keyframes inside the kept ranges, as sequence times (lossless cut points).</summary>
    public IEnumerable<TimeSpan> KeyframeTimes() =>
        Pieces.SelectMany(p => p.Source.Keyframes
            .Where(k => k.Pts >= p.From && k.Pts < p.To)
            .Select(k => p.ToSequence(k.Pts)));

    /// <summary>The next/previous keyframe in the sequence from <paramref name="time"/>.</summary>
    public TimeSpan? NextKeyframe(TimeSpan time) =>
        KeyframeTimes().Where(k => k > time + Tolerance).Cast<TimeSpan?>().FirstOrDefault();

    public TimeSpan? PreviousKeyframe(TimeSpan time) =>
        KeyframeTimes().Where(k => k < time - Tolerance).Cast<TimeSpan?>().LastOrDefault();

    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(1);

    private static TimeSpan LastFrameBefore(SequencePiece piece, TimeSpan end) =>
        CutPlanner.FrameAt(piece.Source, end - TimeSpan.FromTicks(1));

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
