using System.Globalization;
using System.Text;

namespace VideoCombinerGUI;

/// <summary>One <c>file</c> entry of a concat list.</summary>
/// <param name="Duration">Written for cut pieces: it overrides the duration used to place the next file
/// ("The duration directive can be used to override the duration stored in each file"). Without it, a piece that
/// ends on a B-frame stream's keyframe DTS would place the next piece a few frames early.</param>
public sealed record ConcatItem(string FilePath, TimeSpan? InPoint = null, TimeSpan? OutPoint = null,
    TimeSpan? Duration = null);

/// <summary>Writes the concat demuxer's file list (ffmpeg-formats, "concat").</summary>
public static class ConcatList
{
    public static string Build(IEnumerable<ConcatItem> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.Append("file ").Append(Quote(item.FilePath)).Append('\n');
            if (item.InPoint is { } inPoint) sb.Append("inpoint ").Append(Seconds(inPoint)).Append('\n');
            if (item.OutPoint is { } outPoint) sb.Append("outpoint ").Append(Seconds(outPoint)).Append('\n');
            if (item.Duration is { } duration) sb.Append("duration ").Append(Seconds(duration)).Append('\n');
        }
        return sb.ToString();
    }

    public static ConcatItem FromPiece(CopyPiece piece) => piece.IsWholeFile
        ? new ConcatItem(piece.FilePath)
        : new ConcatItem(piece.FilePath, piece.InPoint, piece.OutPoint, piece.Length);

    /// <summary>
    /// Single-quotes a path. Inside quotes everything is literal (backslashes included); a quote itself can't be
    /// quoted, so it's closed, escaped and reopened: <c>'Crime d'\''Amour'</c> (ffmpeg-utils, "Quoting and escaping").
    /// </summary>
    public static string Quote(string value) => "'" + value.Replace("'", @"'\''") + "'";

    /// <summary>Seconds with 6 decimals (what ffprobe prints), in the invariant culture.</summary>
    public static string Seconds(TimeSpan time) =>
        (time.Ticks / (decimal)TimeSpan.TicksPerSecond).ToString("0.000000", CultureInfo.InvariantCulture);
}
