namespace VideoCombinerGUI;

/// <summary>A piece of the output, in order. <see cref="Length"/> is its display length.</summary>
public abstract record CutPiece(string FilePath, TimeSpan Length);

/// <summary>
/// Stream-copied through the concat demuxer. <see cref="InPoint"/> is a keyframe's presentation time;
/// <see cref="OutPoint"/> is a decoding time, because the concat <c>outpoint</c> is "exclusive ... packets with a
/// decoding timestamp greater or equal to Out point" are dropped (ffmpeg-formats, concat). Null means the file's
/// start or end.
/// </summary>
public sealed record CopyPiece(string FilePath, TimeSpan? InPoint, TimeSpan? OutPoint, TimeSpan Length)
    : CutPiece(FilePath, Length)
{
    public bool IsWholeFile => InPoint is null && OutPoint is null;
}

/// <summary>Re-encoded: the frames displayed in [<see cref="Start"/>, Start + Length).</summary>
public sealed record EncodePiece(string FilePath, TimeSpan Start, TimeSpan Length) : CutPiece(FilePath, Length);

/// <summary>
/// Cut-point rules, all verified with the bundled FFmpeg (frame counts, decode errors, PSNR):
/// <list type="bullet">
/// <item>A lossless start must be a <em>clean</em> keyframe (see <see cref="Keyframe.IsClean"/>).</item>
/// <item>A lossless end is exact on any frame when the video has no B-frames. With B-frames a mid-GOP decoding-time
/// cut keeps or drops reordered frames, so the end must be at a keyframe (the outpoint is that keyframe's DTS).</item>
/// <item>Precise cuts re-encode only the frames between the cut and the nearest usable keyframe.</item>
/// </list>
/// </summary>
public static class CutPlanner
{
    /// <summary>Presentation time of the frame shown at <paramref name="time"/>.</summary>
    public static TimeSpan FrameAt(SourceInfo source, TimeSpan time)
    {
        var frames = source.Frames;
        if (frames.Count == 0) return time;
        var i = LastIndexAtOrBefore(frames, time);
        return frames[Math.Max(i, 0)].Pts;
    }

    /// <summary>Number (in display order) of the frame shown at <paramref name="time"/>.</summary>
    public static int FrameIndexAt(SourceInfo source, TimeSpan time) =>
        Math.Max(LastIndexAtOrBefore(source.Frames, time), 0);

    /// <summary>Presentation time of the frame after the one shown at <paramref name="time"/>, or the file's end.</summary>
    public static TimeSpan FrameAfter(SourceInfo source, TimeSpan time)
    {
        var frames = source.Frames;
        var i = LastIndexAtOrBefore(frames, time);
        return i + 1 < frames.Count ? frames[i + 1].Pts : source.End;
    }

    /// <summary>Lossless start: the last clean keyframe at or before <paramref name="time"/>.</summary>
    public static TimeSpan SnapStart(SourceInfo source, TimeSpan time)
    {
        Keyframe? best = null;
        foreach (var k in source.Keyframes)
        {
            if (k.Pts > time) break;
            if (source.CanStartAt(k)) best = k;
        }
        return best?.Pts ?? (source.Keyframes.Count > 0 ? source.Keyframes[0].Pts : source.StartTime);
    }

    /// <summary>
    /// Lossless end (exclusive) for a requested end: exact without B-frames, otherwise the first keyframe at or after
    /// it. Null means "to the end of the file".
    /// </summary>
    public static TimeSpan? SnapEnd(SourceInfo source, TimeSpan end)
    {
        if (end >= source.End) return null;
        if (!source.HasBFrames) return end;
        foreach (var k in source.Keyframes)
        {
            if (k.Dts is null) continue;
            if (k.IsClean)
            {
                if (k.Pts >= end) return k.Pts;
                continue;
            }
            // Open GOP: the frames before the keyframe are stored after it, so keep up to and including the keyframe.
            var next = FrameAfter(source, k.Pts);
            if (next >= end) return k.TrailingDts is null ? null : next;
        }
        return null;
    }

    /// <summary>The previous/next keyframe from <paramref name="time"/>, for stepping the playhead.</summary>
    /// <remarks>The 1 ms tolerance stops a playhead parked on a keyframe from returning that same keyframe.</remarks>
    public static TimeSpan? PreviousKeyframe(SourceInfo source, TimeSpan time) =>
        Last(source.Keyframes, k => k.Pts < time - StepTolerance)?.Pts;

    public static TimeSpan? NextKeyframe(SourceInfo source, TimeSpan time) =>
        First(source.Keyframes, k => k.Pts > time + StepTolerance)?.Pts;

    private static readonly TimeSpan StepTolerance = TimeSpan.FromMilliseconds(1);

    private static Keyframe? First(IReadOnlyList<Keyframe> keyframes, Func<Keyframe, bool> predicate)
    {
        foreach (var k in keyframes)
            if (predicate(k)) return k;
        return null;
    }

    private static Keyframe? Last(IReadOnlyList<Keyframe> keyframes, Func<Keyframe, bool> predicate)
    {
        for (var i = keyframes.Count - 1; i >= 0; i--)
            if (predicate(keyframes[i])) return keyframes[i];
        return null;
    }

    /// <summary>Whether this entry will use re-encoding (Precise requested and supported).</summary>
    public static bool UsesPrecise(ClipEntry entry, SourceInfo source) =>
        entry.Mode == CutMode.Precise && source.PreciseUnavailableReason is null;

    /// <summary>
    /// The start an entry gets when its cut point is set at <paramref name="time"/>.
    /// </summary>
    public static TimeSpan ResolveStart(SourceInfo source, CutMode mode, TimeSpan time) =>
        mode == CutMode.Precise && source.PreciseUnavailableReason is null
            ? FrameAt(source, time)
            : SnapStart(source, time);

    /// <summary>
    /// The end (exclusive) an entry gets when its end is set at <paramref name="time"/>: the frame shown at that time
    /// is the last one kept. Null means the end of the file.
    /// </summary>
    public static TimeSpan? ResolveEnd(SourceInfo source, CutMode mode, TimeSpan time)
    {
        var end = FrameAfter(source, time);
        if (end >= source.End) return null;
        return mode == CutMode.Precise && source.PreciseUnavailableReason is null ? end : SnapEnd(source, end);
    }

    /// <summary>Display length of an entry once planned.</summary>
    public static TimeSpan Length(ClipEntry entry, SourceInfo source) =>
        (entry.End ?? source.End) - (entry.Start ?? source.StartTime);

    /// <summary>Splits the entry into the pieces that produce it.</summary>
    public static IReadOnlyList<CutPiece> Plan(ClipEntry entry, SourceInfo source)
    {
        var path = source.FilePath;
        if (!entry.IsTrimmed) return [new CopyPiece(path, null, null, source.Duration)];

        var start = entry.Start;
        var end = entry.End is { } e && e < source.End ? e : (TimeSpan?)null;
        var from = start ?? source.StartTime;
        var to = end ?? source.End;

        if (!UsesPrecise(entry, source))
        {
            // Defensive: values set in Snap mode are already snapped; snapping again is a no-op.
            var snappedStart = start is { } s ? SnapStart(source, s) : (TimeSpan?)null;
            var snappedEnd = end is { } x ? SnapEnd(source, x) : null;
            return [Copy(source, snappedStart, snappedEnd)];
        }

        var needsHead = start is { } st && !source.Keyframes.Any(k => k.Pts == st && source.CanStartAt(k));
        var needsTail = end is { } en && source.HasBFrames && LosslessEndDts(source, en) is null;

        // The copied middle starts at the first clean keyframe after a re-encoded head, and ends at the last
        // keyframe (before its leading pictures) before a re-encoded tail.
        var copyStart = needsHead ? First(source.Keyframes, k => source.CanStartAt(k) && k.Pts > from)?.Pts : start;
        var copyEnd = needsTail ? (Last(source.Keyframes, k => k.Pts <= to && k.Dts is not null) is { } last ? last.LeadingStart ?? last.Pts : from) : end;

        // No usable keyframe between the cut points: re-encode the whole range.
        if (needsHead && (copyStart is null || (copyEnd ?? source.End) <= copyStart.Value))
            return [new EncodePiece(path, from, to - from)];
        if (needsTail && copyEnd!.Value <= (copyStart ?? source.StartTime))
            return [new EncodePiece(path, from, to - from)];

        var pieces = new List<CutPiece>();
        if (needsHead) pieces.Add(new EncodePiece(path, from, copyStart!.Value - from));
        pieces.Add(Copy(source, copyStart, copyEnd));
        if (needsTail) pieces.Add(new EncodePiece(path, copyEnd!.Value, to - copyEnd.Value));
        return pieces;
    }

    private static CopyPiece Copy(SourceInfo source, TimeSpan? start, TimeSpan? end)
    {
        var length = (end ?? source.End) - (start ?? source.StartTime);
        return new CopyPiece(source.FilePath, start, end is { } e ? DecodingTimeOf(source, e) : null, length);
    }

    /// <summary>
    /// The decoding time to use as the outpoint for an end at presentation time <paramref name="pts"/>: the packet's
    /// own DTS, exactly as probed (a recomputed value can land just after it, e.g. MKV's millisecond DTS).
    /// </summary>
    private static TimeSpan DecodingTimeOf(SourceInfo source, TimeSpan pts)
    {
        if (LosslessEndDts(source, pts) is { } boundary) return boundary;
        foreach (var f in source.Frames)
            if (f.Pts == pts && f.Dts is { } fd) return fd;
        return pts;
    }

    /// <summary>
    /// The decoding time at which everything shown before <paramref name="end"/> has been read and nothing after it,
    /// when that's a lossless boundary: a closed GOP's keyframe, or around an open GOP's keyframe, either before its
    /// leading pictures or right after the keyframe itself.
    /// </summary>
    private static TimeSpan? LosslessEndDts(SourceInfo source, TimeSpan end)
    {
        foreach (var k in source.Keyframes)
        {
            if (k.IsClean ? k.Pts == end : k.LeadingStart == end) return k.Dts;
            if (!k.IsClean && k.TrailingDts is not null && FrameAfter(source, k.Pts) == end) return k.TrailingDts;
        }
        return null;
    }

    private static int LastIndexAtOrBefore(IReadOnlyList<VideoFrame> frames, TimeSpan time)
    {
        int lo = 0, hi = frames.Count - 1, result = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (frames[mid].Pts <= time)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return result;
    }
}
