namespace VideoCombinerGUI;

/// <summary>Placement and time formatting for the timeline.</summary>
public static class TimelineLayout
{
    /// <summary>
    /// Horizontal placement of the range [<paramref name="start"/>, start + <paramref name="length"/>) on a seek bar
    /// whose value runs from 0 to <paramref name="scale"/>. <paramref name="trackLeft"/> is the pixel position of
    /// value 0 and <paramref name="trackWidth"/> the pixel length of the whole range, so a range starts exactly where
    /// the seek bar puts that time. Parts beyond the scale are clipped.
    /// </summary>
    public static (double Left, double Width) Place(TimeSpan start, TimeSpan length, TimeSpan scale,
        double trackLeft, double trackWidth)
    {
        if (scale <= TimeSpan.Zero || trackWidth <= 0) return (trackLeft, 0);

        double ToX(TimeSpan t) => trackLeft + Math.Clamp(t / scale, 0, 1) * trackWidth;
        var left = ToX(start);
        return (left, ToX(start + length) - left);
    }

    /// <summary>The x position of a time on the seek bar.</summary>
    public static double X(TimeSpan time, TimeSpan scale, double trackLeft, double trackWidth) =>
        Place(time, TimeSpan.Zero, scale, trackLeft, trackWidth).Left;

    /// <summary><see cref="FormatTime"/> with milliseconds, e.g. "01:05.250".</summary>
    public static string FormatPreciseTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        // Round to the nearest millisecond: frame times like 7.4666… s should read 07.467, as FFmpeg prints them.
        time = TimeSpan.FromMilliseconds(Math.Round(time.TotalMilliseconds, MidpointRounding.AwayFromZero));
        return $"{FormatTime(time)}.{time.Milliseconds:000}";
    }

    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
