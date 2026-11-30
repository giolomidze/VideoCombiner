using System.Globalization;

namespace VideoCombinerGUI;

/// <summary>A video packet's presentation and decoding time, on the file's own timeline.</summary>
public readonly record struct VideoFrame(TimeSpan Pts, TimeSpan? Dts);

/// <summary>
/// A keyframe (ffprobe packet flag <c>K</c> = <c>AV_PKT_FLAG_KEY</c>, per fftools/ffprobe.c).
/// <see cref="IsClean"/> means no packet after it in decode order (before the next keyframe) is displayed before it,
/// so the GOP doesn't reference earlier pictures and a concat piece can start here losslessly. Open-GOP encodes
/// (x265's default) have unclean keyframes: joining at one gives "Could not find ref" errors.
/// </summary>
public readonly record struct Keyframe(TimeSpan Pts, TimeSpan? Dts, bool IsClean);

/// <summary>
/// What cutting needs to know about a source's first video stream. All times are on the file's own timeline,
/// which is what the concat demuxer's <c>inpoint</c>/<c>outpoint</c> use (verified: they're not offset by the
/// file's start time).
/// </summary>
public sealed class SourceInfo
{
    public required string FilePath { get; init; }
    public required TimeSpan StartTime { get; init; }
    public required TimeSpan Duration { get; init; }
    public required string VideoCodec { get; init; }
    public string? Profile { get; init; }
    public string? PixelFormat { get; init; }
    public bool HasBFrames { get; init; }
    public int TimeBaseDenominator { get; init; }
    public string? ColorSpace { get; init; }
    public string? ColorTransfer { get; init; }
    public string? ColorPrimaries { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>First audio stream's codec, or null when the file has no audio.</summary>
    public string? AudioCodec { get; init; }

    /// <summary>
    /// What clips must share to be joined without re-encoding: "All files must have the same streams (same codecs,
    /// same time base, etc.)" (ffmpeg-formats, concat). Mixing codecs gives a broken file (tested: HEVC + H.264).
    /// </summary>
    public string FormatSummary =>
        $"{VideoCodec.ToUpperInvariant()} {Width}x{Height} {PixelFormat}, " +
        (AudioCodec is null ? "no audio" : $"{AudioCodec.ToUpperInvariant()} audio");

    /// <summary>
    /// Why the clips can't be joined losslessly (naming the first that differs from the first clip), or null.
    /// </summary>
    public static string? Incompatibility(IReadOnlyList<SourceInfo> sources)
    {
        if (sources.Count < 2) return null;
        var first = sources[0];
        foreach (var other in sources.Skip(1))
        {
            if (other.FormatSummary != first.FormatSummary)
                return $"{System.IO.Path.GetFileName(other.FilePath)} ({other.FormatSummary}) doesn't match " +
                       $"{System.IO.Path.GetFileName(first.FilePath)} ({first.FormatSummary}). Clips are joined without " +
                       "re-encoding, so they must share codec, resolution and pixel format, and the audio codec.";
        }
        return null;
    }

    /// <summary>Video frames sorted by presentation time.</summary>
    public required IReadOnlyList<VideoFrame> Frames { get; init; }

    /// <summary>Keyframes sorted by presentation time.</summary>
    public required IReadOnlyList<Keyframe> Keyframes { get; init; }

    public TimeSpan End => StartTime + Duration;

    /// <summary>
    /// Why a frame-accurate (re-encoded) cut isn't available, or null if it is. Only 8-bit 4:2:0 H.264 is
    /// supported: a re-encoded HEVC piece carries different parameter sets than the copied rest, which a
    /// stream-copied MP4/MOV can't switch to (tested: decode errors).
    /// </summary>
    public string? PreciseUnavailableReason
    {
        get
        {
            if (VideoCodec != "h264")
                return $"Precise cuts work for H.264 only; this clip is {VideoCodec.ToUpperInvariant()}. " +
                       "Re-encoded pieces can't be joined losslessly with the rest of an HEVC clip.";
            if (PixelFormat is not ("yuv420p" or "yuvj420p"))
                return $"Precise cuts need 8-bit 4:2:0 video; this clip is {PixelFormat}.";
            if (X264Profile is null)
                return $"Precise cuts don't support the H.264 profile \"{Profile}\".";
            return null;
        }
    }

    /// <summary>libx264 profile matching the source, or null if unsupported.</summary>
    public string? X264Profile => Profile switch
    {
        "Baseline" or "Constrained Baseline" => "baseline",
        "Main" => "main",
        "High" => "high",
        _ => null,
    };
}

/// <summary>Parses ffprobe output (run with <c>-unit</c>, so every time value ends in " s").</summary>
public static class SourceInfoParser
{
    /// <summary>
    /// Parses <c>-select_streams v:0 -show_entries packet=pts_time,dts_time,flags -of csv=p=0</c> output:
    /// one packet per line in decode order, e.g. <c>2.000000 s,1.933333 s,K__</c>.
    /// </summary>
    public static (IReadOnlyList<VideoFrame> Frames, IReadOnlyList<Keyframe> Keyframes) ParsePackets(string csv)
    {
        var packets = new List<(TimeSpan Pts, TimeSpan? Dts, bool Key)>();
        foreach (var line in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(',');
            if (fields.Length < 3 || ParseSeconds(fields[0]) is not { } pts) continue;
            packets.Add((pts, ParseSeconds(fields[1]), fields[2].StartsWith('K')));
        }

        var keyframes = new List<Keyframe>();
        for (var i = 0; i < packets.Count; i++)
        {
            if (!packets[i].Key) continue;

            var clean = true;
            for (var j = i + 1; j < packets.Count && !packets[j].Key; j++)
            {
                if (packets[j].Pts < packets[i].Pts)
                {
                    clean = false; // a leading picture: decoded after the keyframe, shown before it
                    break;
                }
            }

            keyframes.Add(new Keyframe(packets[i].Pts, packets[i].Dts, clean));
        }

        var frames = packets.Select(p => new VideoFrame(p.Pts, p.Dts)).OrderBy(f => f.Pts).ToList();
        return (frames, keyframes.OrderBy(k => k.Pts).ToList());
    }

    /// <summary>Parses <c>key=value</c> lines from <c>-of default=nw=1</c>.</summary>
    public static Dictionary<string, string> ParseKeyValues(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf('=');
            if (eq > 0) values.TryAdd(line[..eq], line[(eq + 1)..]);
        }
        return values;
    }

    /// <summary>Parses a time printed with <c>-unit</c> ("12.345000 s"); null for "N/A" or anything else.</summary>
    public static TimeSpan? ParseSeconds(string value)
    {
        var parts = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[1] == "s" &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds))
        {
            return TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
        }
        return null;
    }

    /// <summary>Denominator of a time base such as "1/15360"; 0 if it can't be read.</summary>
    public static int ParseTimeBaseDenominator(string? timeBase)
    {
        var slash = timeBase?.IndexOf('/') ?? -1;
        return slash > 0 && int.TryParse(timeBase![(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var den) ? den : 0;
    }

    /// <summary>A color tag, or null when ffprobe reports it as unknown/unspecified.</summary>
    public static string? KnownColorValue(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var v) && v is not ("unknown" or "unspecified" or "reserved" or "") ? v : null;
}
