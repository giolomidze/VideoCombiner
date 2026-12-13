using System.Globalization;
using System.IO;
using System.Text;

namespace VideoCombinerGUI;

/// <summary>How frame-accurate cuts are exported.</summary>
public enum PreciseMethod
{
    /// <summary>Re-encode everything into one uniform stream (the concat filter, "recommended if you need to
    /// re-encode" in FFmpeg's FAQ).</summary>
    Full,

    /// <summary>Re-encode only the frames between a cut and the nearest keyframe and copy the rest. Decoder settings
    /// then change inside the stream, which not every player supports.</summary>
    Fast,
}

/// <summary>One kept range of a source, [From, To) on the file's own timeline.</summary>
public sealed record ExportRange(SourceInfo Source, TimeSpan From, TimeSpan To);

/// <summary>FFmpeg arguments for precise exports. Pure, so they can be tested.</summary>
public static class PreciseExport
{
    /// <summary>
    /// Boundaries are moved this far before a frame's timestamp, so rounding can't move them past it (frames are at
    /// least ~8 ms apart).
    /// </summary>
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(3);

    /// <summary>
    /// Re-encodes all ranges into one file. <c>trim</c> keeps frames from <c>start</c> up to, not including,
    /// <c>end</c>; each segment is reset to 0, as the concat filter requires.
    /// </summary>
    public static IReadOnlyList<string> FullArguments(IReadOnlyList<ExportRange> ranges, string output)
    {
        var first = ranges[0].Source;
        var audioTracks = ranges.Min(r => r.Source.AudioTrackCount);
        var args = new List<string> { "-y", "-loglevel", "error", "-progress", "pipe:1", "-copyts" };
        var graph = new StringBuilder();
        var labels = new StringBuilder();

        for (var i = 0; i < ranges.Count; i++)
        {
            var (source, from, to) = ranges[i];
            args.AddRange(["-seek_timestamp", "1", "-ss", ConcatList.Seconds(KeyframeBefore(source, from)), "-i", source.FilePath]);
            graph.Append($"[{i}:v:0]{Trim(from, to)},setpts=PTS-STARTPTS[v{i}];");
            labels.Append($"[v{i}]");
            for (var a = 0; a < audioTracks; a++)
            {
                graph.Append($"[{i}:a:{a}]atrim=start={ConcatList.Seconds(from)}:end={ConcatList.Seconds(to)},asetpts=PTS-STARTPTS[a{i}_{a}];");
                labels.Append($"[a{i}_{a}]");
            }
        }

        graph.Append($"{labels}concat=n={ranges.Count}:v=1:a={audioTracks}[v]");
        for (var a = 0; a < audioTracks; a++) graph.Append($"[a{a}]");
        args.AddRange(["-filter_complex", graph.ToString(), "-map", "[v]"]);
        for (var a = 0; a < audioTracks; a++) args.AddRange(["-map", $"[a{a}]"]);

        args.AddRange(["-fps_mode", "passthrough"]);
        args.AddRange(VideoEncoder(first, inBandHeaders: false, crf: 18));
        if (audioTracks > 0) args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
        if (IsIsoBmff(output))
        {
            if (first.VideoCodec == "hevc") args.AddRange(["-tag:v", "hvc1"]); // Apple: hvc1 rather than hev1
            if (first.TimeBaseDenominator > 0) args.AddRange(["-video_track_timescale", Text(first.TimeBaseDenominator)]);
        }
        if (Path.GetExtension(output).Equals(".mov", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-map_metadata", "0", "-movflags", "use_metadata_tags"]);
        args.Add(output);
        return args;
    }

    /// <summary>
    /// Re-encodes the frames displayed in [from, to) so they can be joined with copied pieces. Audio is copied, and
    /// everything is shifted to start at 0.
    /// </summary>
    public static IReadOnlyList<string> EncodePieceArguments(SourceInfo source, TimeSpan from, TimeSpan to, string output)
    {
        var args = new List<string>
        {
            "-y", "-v", "error", "-noautorotate", "-copyts",
            "-seek_timestamp", "1", "-ss", ConcatList.Seconds(KeyframeBefore(source, from)), "-i", source.FilePath,
            "-filter_complex", $"[0:v:0]{Trim(from, to)}[v]",
            "-map", "[v]", "-map", "0:a?", "-fps_mode", "passthrough",
        };
        args.AddRange(VideoEncoder(source, inBandHeaders: true, crf: 14));
        args.AddRange(["-c:a", "copy"]);
        if (source.AudioTrackCount > 0)
            args.AddRange(["-bsf:a", $"noise=drop='lt(pts*tb\\,{ConcatList.Seconds(from)})+gte(pts*tb\\,{ConcatList.Seconds(to)})'"]);
        args.AddRange(PieceOutput(source, from, output));
        return args;
    }

    /// <summary>
    /// Copies [<paramref name="piece"/>.InPoint, …) without re-encoding by dropping packets on their timestamps
    /// (the documented <c>noise</c> filter's <c>drop</c> expression). Video before the start includes an open GOP's
    /// leading pictures, which can't be decoded without the previous GOP. The concat demuxer's own in/out points
    /// aren't used: on iPhone files they seek one keyframe early, and printed times are rounded past 1/600 s ticks.
    /// </summary>
    public static IReadOnlyList<string> CopyPieceArguments(SourceInfo source, CopyPiece piece, string output)
    {
        var half = TimeSpan.FromTicks(8000); // 0.8 ms: less than the gap between any two packets
        var from = piece.InPoint ?? source.StartTime;
        var to = from + piece.Length;
        var seek = from - TimeSpan.FromSeconds(1);
        if (seek < source.StartTime) seek = source.StartTime;

        var video = new List<string>();
        var audio = new List<string>();
        if (piece.InPoint is not null)
        {
            video.Add($"lt(pts*tb\\,{ConcatList.Seconds(from - half)})");
            audio.Add($"lt(pts*tb\\,{ConcatList.Seconds(from - half)})");
        }

        var args = new List<string> { "-y", "-v", "error", "-copyts", "-seek_timestamp", "1", "-ss", ConcatList.Seconds(seek) };
        if (piece.OutPoint is { } outDts)
        {
            video.Add($"gte(dts*tb\\,{ConcatList.Seconds(outDts - half)})");
            audio.Add($"gte(pts*tb\\,{ConcatList.Seconds(to)})");
            args.AddRange(["-to", ConcatList.Seconds(to + TimeSpan.FromSeconds(1))]); // stop reading soon after
        }
        args.AddRange(["-i", source.FilePath, "-map", "0:v:0", "-map", "0:a?", "-c", "copy"]);
        if (video.Count > 0) args.AddRange(["-bsf:v", $"noise=drop='{string.Join('+', video)}'"]);
        if (audio.Count > 0 && source.AudioTrackCount > 0) args.AddRange(["-bsf:a", $"noise=drop='{string.Join('+', audio)}'"]);
        args.AddRange(PieceOutput(source, from, output));
        return args;
    }

    /// <summary>Remuxes a piece to MPEG-TS, which carries decoder settings inside the stream (FFmpeg inserts
    /// <c>hevc_mp4toannexb</c> itself for this format). Audio before 0 (AAC's encoder delay, hidden by MP4's edit
    /// list) is dropped, because concat would otherwise line the piece up on it and shift the video.</summary>
    public static IReadOnlyList<string> ToTransportStreamArguments(string input, bool hasAudio, string output)
    {
        var args = new List<string> { "-y", "-v", "error", "-i", input, "-map", "0:v:0", "-map", "0:a?", "-c", "copy" };
        if (hasAudio) args.AddRange(["-bsf:a", @"noise=drop='lt(pts*tb\,-0.001)'"]);
        args.AddRange(["-f", "mpegts", "-muxdelay", "0", "-muxpreload", "0", output]);
        return args;
    }

    public static bool IsIsoBmff(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v";

    private static IEnumerable<string> PieceOutput(SourceInfo source, TimeSpan from, string output)
    {
        yield return "-output_ts_offset";
        yield return ConcatList.Seconds(-from);
        yield return "-avoid_negative_ts";
        yield return "disabled";
        if (IsIsoBmff(output))
        {
            if (source.VideoCodec == "hevc")
            {
                yield return "-tag:v";
                yield return "hvc1";
            }
            if (source.TimeBaseDenominator > 0)
            {
                yield return "-video_track_timescale";
                yield return Text(source.TimeBaseDenominator);
            }
        }
        yield return output;
    }

    private static IEnumerable<string> VideoEncoder(SourceInfo source, bool inBandHeaders, int crf)
    {
        var args = new List<string>();
        if (source.VideoCodec == "hevc")
        {
            var x265 = "log-level=error:open-gop=0" + (inBandHeaders ? ":repeat-headers=1" : "");
            // Dolby Vision metadata only survives in part (tested), so it's left out rather than half-written.
            args.AddRange(["-c:v", "libx265", "-preset", "fast", "-crf", Text(crf), "-x265-params", x265, "-dolbyvision", "0"]);
        }
        else
        {
            args.AddRange(["-c:v", "libx264", "-preset", "medium", "-crf", Text(crf)]);
            if (source.X264Profile is { } profile) args.AddRange(["-profile:v", profile]);
        }
        args.AddRange(["-pix_fmt", source.PixelFormat ?? "yuv420p"]);
        if (source.ColorSpace is { } space) args.AddRange(["-colorspace", space]);
        if (source.ColorTransfer is { } transfer) args.AddRange(["-color_trc", transfer]);
        if (source.ColorPrimaries is { } primaries) args.AddRange(["-color_primaries", primaries]);
        return args;
    }

    private static string Trim(TimeSpan from, TimeSpan to) =>
        $"trim=start={ConcatList.Seconds(from - Margin)}:end={ConcatList.Seconds(to - Margin)}";

    private static TimeSpan KeyframeBefore(SourceInfo source, TimeSpan time)
    {
        // Two keyframes back: an open GOP's first frames need the GOP before it.
        var before = source.Keyframes.Where(k => k.Pts <= time).Select(k => k.Pts).ToList();
        return before.Count switch { 0 => source.StartTime, 1 => before[0], _ => before[^2] };
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
