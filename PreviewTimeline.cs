using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// One source clip's place in the combined video.
/// </summary>
/// <param name="Fraction">Share of the total duration (0–1), used as the clip's width in the clip strip.</param>
public record ClipSegment(string Path, string Name, TimeSpan Start, TimeSpan Duration, double Fraction)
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

        var total = durations.Aggregate(TimeSpan.Zero, (sum, d) => sum + d);
        var segments = new List<ClipSegment>(files.Count);
        var start = TimeSpan.Zero;

        for (var i = 0; i < files.Count; i++)
        {
            var fraction = total > TimeSpan.Zero ? durations[i] / total : 1.0 / files.Count;
            segments.Add(new ClipSegment(files[i], Path.GetFileName(files[i]), start, durations[i], fraction));
            start += durations[i];
        }

        return segments;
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
