using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// Reads durations and cutting info with ffprobe (from the same FFmpeg build as ffmpeg.exe). Values are printed
/// with <c>-unit</c>, so the parser doesn't have to assume seconds.
/// </summary>
public sealed class MediaProbe
{
    private readonly ConcurrentDictionary<(string Path, DateTime Modified), Task<SourceInfo>> _cache = new();

    public MediaProbe(string ffprobePath)
    {
        FfprobePath = ffprobePath;
    }

    public string FfprobePath { get; }

    /// <summary>
    /// The file's duration as FFmpeg reads it, or zero if it can't be read. The concat demuxer uses this duration
    /// to place the next file ("each next file starts where the previous one finishes", ffmpeg-formats docs).
    /// </summary>
    public async Task<TimeSpan> GetDurationAsync(string file, CancellationToken cancellationToken = default)
    {
        EnsureFfprobe();
        var (exitCode, output) = await RunAsync(
            ["-v", "error", "-unit", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", file],
            cancellationToken);
        return exitCode == 0 ? ParseProbeDuration(output) : TimeSpan.Zero;
    }

    /// <summary>
    /// Stream details and every video packet's timing, for cutting. Reads all packets (no decoding), so it takes
    /// about as long as reading the file once; results are cached per file version.
    /// </summary>
    public async Task<SourceInfo> GetSourceInfoAsync(string file, CancellationToken cancellationToken = default)
    {
        EnsureFfprobe();
        var key = (Path.GetFullPath(file), File.GetLastWriteTimeUtc(file));
        // The probe itself isn't cancelled (another caller may share it); only this caller's wait is.
        var task = _cache.GetOrAdd(key, _ => LoadSourceInfoAsync(file, CancellationToken.None));
        try
        {
            return await task.WaitAsync(cancellationToken);
        }
        catch when (task.IsFaulted)
        {
            _cache.TryRemove(key, out _); // don't cache failures
            throw;
        }
    }

    private async Task<SourceInfo> LoadSourceInfoAsync(string file, CancellationToken cancellationToken)
    {
        var (streamExit, streamOutput) = await RunAsync(
        [
            "-v", "error", "-unit", "-select_streams", "v:0",
            "-show_entries",
            "stream=codec_name,profile,pix_fmt,has_b_frames,time_base,color_space,color_transfer,color_primaries,width,height" +
            ":format=duration,start_time",
            "-of", "default=nw=1", file,
        ], cancellationToken);
        var values = SourceInfoParser.ParseKeyValues(streamOutput);
        if (streamExit != 0 || !values.TryGetValue("codec_name", out var codec))
            throw new InvalidOperationException($"Couldn't read the video stream of {Path.GetFileName(file)}.");

        var (packetExit, packetOutput) = await RunAsync(
        [
            "-v", "error", "-unit", "-select_streams", "v:0",
            "-show_entries", "packet=pts_time,dts_time,flags", "-of", "csv=p=0", file,
        ], cancellationToken);
        if (packetExit != 0)
            throw new InvalidOperationException($"Couldn't read the video packets of {Path.GetFileName(file)}.");

        var (_, audioOutput) = await RunAsync(
        [
            "-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_name",
            "-of", "default=noprint_wrappers=1:nokey=1", file,
        ], cancellationToken);
        var audioCodecs = audioOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var (_, sideData) = await RunAsync(
        [
            "-v", "error", "-select_streams", "v:0", "-show_entries", "stream_side_data=side_data_type,rotation",
            "-of", "default=nw=1", file,
        ], cancellationToken);
        var sideValues = SourceInfoParser.ParseKeyValues(sideData);

        var (frames, keyframes) = SourceInfoParser.ParsePackets(packetOutput);
        return new SourceInfo
        {
            FilePath = file,
            StartTime = values.TryGetValue("start_time", out var st) && SourceInfoParser.ParseSeconds(st) is { } s
                ? s
                : TimeSpan.Zero,
            Duration = values.TryGetValue("duration", out var d) ? ParseProbeDuration(d) : TimeSpan.Zero,
            VideoCodec = codec,
            Profile = values.GetValueOrDefault("profile"),
            PixelFormat = values.GetValueOrDefault("pix_fmt"),
            HasBFrames = values.TryGetValue("has_b_frames", out var b) && b != "0",
            TimeBaseDenominator = SourceInfoParser.ParseTimeBaseDenominator(values.GetValueOrDefault("time_base")),
            ColorSpace = SourceInfoParser.KnownColorValue(values, "color_space"),
            ColorTransfer = SourceInfoParser.KnownColorValue(values, "color_transfer"),
            ColorPrimaries = SourceInfoParser.KnownColorValue(values, "color_primaries"),
            Width = int.TryParse(values.GetValueOrDefault("width"), out var w) ? w : 0,
            Height = int.TryParse(values.GetValueOrDefault("height"), out var h) ? h : 0,
            AudioCodec = audioCodecs.FirstOrDefault(),
            AudioTrackCount = audioCodecs.Length,
            Rotation = int.TryParse(sideValues.GetValueOrDefault("rotation"), out var rotation) ? rotation : 0,
            HasDolbyVision = sideData.Contains("DOVI configuration record"),
            Frames = frames,
            Keyframes = keyframes,
        };
    }

    /// <summary>File position and size of the first video packet.</summary>
    public async Task<(long Position, int Size)> GetFirstVideoPacketAsync(string file, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunAsync(
        [
            "-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#1",
            "-show_entries", "packet=pos,size", "-of", "default=nw=1", file,
        ], cancellationToken);
        var values = SourceInfoParser.ParseKeyValues(output);
        if (exitCode != 0 || !long.TryParse(values.GetValueOrDefault("pos"), out var position) ||
            !int.TryParse(values.GetValueOrDefault("size"), out var size))
            throw new InvalidOperationException($"Couldn't read the first frame of {Path.GetFileName(file)}.");
        return (position, size);
    }

    /// <summary>
    /// Parses ffprobe's <c>format=duration</c> printed with <c>-unit</c>, e.g. "12.345000 s".
    /// Returns zero for "N/A", a missing unit, or a non-positive value.
    /// </summary>
    public static TimeSpan ParseProbeDuration(string output) =>
        SourceInfoParser.ParseSeconds(output) is { } d && d > TimeSpan.Zero ? d : TimeSpan.Zero;

    private void EnsureFfprobe()
    {
        if (!File.Exists(FfprobePath))
            throw new FileNotFoundException("FFprobe executable not found.", FfprobePath);
    }

    private async Task<(int ExitCode, string Output)> RunAsync(IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(FfprobePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments) startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)!;
        await using var _ = cancellationToken.Register(() => ProcessRunner.Kill(process));
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await stdoutTask;
        await stderrTask;
        return (process.ExitCode, output);
    }
}

internal static class ProcessRunner
{
    public static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }
}
