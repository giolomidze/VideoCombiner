using System.Globalization;

namespace VideoCombinerGUI;

/// <summary>A video packet's presentation and decoding time, on the file's own timeline.</summary>
public readonly record struct VideoFrame(TimeSpan Pts, TimeSpan? Dts);

/// <summary>
/// A keyframe (ffprobe packet flag <c>K</c> = <c>AV_PKT_FLAG_KEY</c>, per fftools/ffprobe.c).
/// <see cref="IsClean"/> means no packet after it in decode order (before the next keyframe) is displayed before it,
/// so the GOP doesn't reference earlier pictures and a concat piece can start here losslessly. Open-GOP encodes
/// (x265's default, iPhone HEVC) have unclean keyframes: their leading pictures need the previous GOP.
/// </summary>
/// <param name="LeadingStart">Display time of the earliest leading picture, when there are any.</param>
/// <param name="TrailingDts">Decoding time of the first packet after the leading pictures.</param>
public readonly record struct Keyframe(TimeSpan Pts, TimeSpan? Dts, bool IsClean, TimeSpan? LeadingStart = null,
    TimeSpan? TrailingDts = null);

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
    public int AudioTrackCount { get; init; }

    /// <summary>Display rotation in degrees (counter-clockwise), from the container.</summary>
    public int Rotation { get; init; }
    public bool HasDolbyVision { get; init; }

    public bool IsIsoBmff => PreciseExport.IsIsoBmff(FilePath);

    /// <summary>
    /// Whether a lossless piece can start at this keyframe. Open-GOP HEVC keyframes work too, by dropping their leading
    /// pictures and marking the splice (<see cref="HevcSplice"/>), in MP4/MOV files.
    /// </summary>
    public bool CanStartAt(Keyframe keyframe) => keyframe.IsClean || (VideoCodec == "hevc" && IsIsoBmff);

    /// <summary>
    /// What clips must share to be joined without re-encoding: "All files must have the same streams (same codecs,
    /// same time base, etc.)" (ffmpeg-formats, concat). Mixing codecs gives a broken file (tested: HEVC + H.264).
    /// </summary>
    public string FormatSummary =>
        $"{VideoCodec.ToUpperInvariant()} {Width}x{Height} {PixelFormat}, " +
        (AudioCodec is null ? "no audio" : $"{AudioCodec.ToUpperInvariant()} audio") +
        (Rotation == 0 ? "" : $", rotated {Rotation}°");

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

    /// <summary>Why frame-accurate cuts aren't available for this clip, or null if they are.</summary>
    public string? PreciseUnavailableReason
    {
        get
        {
            if (VideoCodec is not ("h264" or "hevc"))
                return $"Precise needs H.264 or HEVC video; this clip is {VideoCodec.ToUpperInvariant()}.";
            if (PixelFormat is not ("yuv420p" or "yuvj420p" or "yuv420p10le"))
                return $"Precise needs 8- or 10-bit 4:2:0 video; this clip is {PixelFormat}.";
            return null;
        }
    }

    /// <summary>Why the Fast precise export isn't available for this clip, or null if it is.</summary>
    public string? FastUnavailableReason
    {
        get
        {
            if (PreciseUnavailableReason is { } reason) return reason;
            if (VideoCodec == "h264" && (PixelFormat == "yuv420p10le" || X264Profile is null))
                return $"Fast doesn't support the H.264 profile \"{Profile}\".";
            if (VideoCodec == "hevc" && !IsIsoBmff) return "Fast needs HEVC in an MP4 or MOV file.";
            if (VideoCodec == "hevc" && AudioCodec is not (null or "aac" or "mp3" or "ac3" or "eac3"))
                return $"Fast doesn't support {AudioCodec.ToUpperInvariant()} audio with HEVC.";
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

            // Leading pictures: decoded after the keyframe, shown before it.
            TimeSpan? leadingStart = null;
            TimeSpan? trailingDts = null;
            for (var j = i + 1; j < packets.Count && !packets[j].Key; j++)
            {
                if (packets[j].Pts < packets[i].Pts)
                {
                    if (leadingStart is null || packets[j].Pts < leadingStart) leadingStart = packets[j].Pts;
                    trailingDts = null;
                }
                else
                {
                    trailingDts ??= packets[j].Dts;
                }
            }

            keyframes.Add(new Keyframe(packets[i].Pts, packets[i].Dts, leadingStart is null, leadingStart, trailingDts));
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
