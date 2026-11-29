using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// One source clip's place in the combined video.
/// </summary>
public record ClipSegment(string Path, string Name, TimeSpan Start, TimeSpan Duration)
{
    public TimeSpan End => Start + Duration;
    public string DurationText => PreviewTimeline.FormatTime(Duration);
}

/// <summary>
/// Maps the clip list onto the combined video's timeline.
/// </summary>
public static class PreviewTimeline
{
    public static IReadOnlyList<ClipSegment> Build(IReadOnlyList<string> files, IReadOnlyList<TimeSpan> durations)
    {
        if (files.Count != durations.Count)
            throw new ArgumentException("Each file needs exactly one duration.", nameof(durations));

        var segments = new List<ClipSegment>(files.Count);
        var start = TimeSpan.Zero;

        for (var i = 0; i < files.Count; i++)
        {
            segments.Add(new ClipSegment(files[i], Path.GetFileName(files[i]), start, durations[i]));
            start += durations[i];
        }

        return segments;
    }

    /// <summary>
    /// Horizontal placement of a clip on a seek bar whose value runs from 0 to <paramref name="scale"/>
    /// (both in the same time unit as the clip). <paramref name="trackLeft"/> and <paramref name="trackWidth"/>
    /// are the pixel positions of value 0 and of the whole range, so a clip starts exactly where the seek bar
    /// puts that time. Parts beyond the scale are clipped.
    /// </summary>
    public static (double Left, double Width) Place(ClipSegment segment, TimeSpan scale, double trackLeft,
        double trackWidth)
    {
        if (scale <= TimeSpan.Zero || trackWidth <= 0) return (trackLeft, 0);

        double ToX(TimeSpan t) => trackLeft + Math.Clamp(t / scale, 0, 1) * trackWidth;
        var left = ToX(segment.Start);
        return (left, ToX(segment.End) - left);
    }

    /// <summary>
    /// Index of the clip playing at <paramref name="time"/>: the last clip whose start is at or before it.
    /// Returns -1 for an empty list.
    /// </summary>
    public static int IndexAt(IReadOnlyList<ClipSegment> segments, TimeSpan time)
    {
        var index = -1;
        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i].Start > time) break;
            index = i;
        }

        return index;
    }

    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
