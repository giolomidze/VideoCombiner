using System.Diagnostics;
using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// Decodes one exact frame with FFmpeg, for showing the playhead's frame while paused. LibVLC can't do this: a
/// paused seek shows the nearest keyframe instead of the requested frame (tested).
/// <para/>
/// The input <c>-ss</c> (with <c>-seek_timestamp 1</c>, so it's a timestamp on the file's own timeline) jumps to the
/// keyframe before the frame; the output <c>-ss</c> "decodes but discards input until the timestamps reach
/// position" (ffmpeg docs), so the first frame written is the requested one.
/// </summary>
public sealed class FrameGrabber
{
    private readonly string _ffmpegPath;

    public FrameGrabber(string ffmpegPath)
    {
        _ffmpegPath = ffmpegPath;
    }

    /// <summary>The frame displayed at <paramref name="time"/> (a frame's presentation time), as BMP bytes.</summary>
    public async Task<byte[]> GrabAsync(SourceInfo source, TimeSpan time, int maxHeight,
        CancellationToken cancellationToken = default)
    {
        var seekTo = source.StartTime;
        foreach (var k in source.Keyframes)
        {
            if (k.Pts > time) break;
            seekTo = k.Pts;
        }

        // Discard up to 1 ms before the frame, so rounding can't skip past it (frames are at least ~8 ms apart).
        var skip = time - seekTo - TimeSpan.FromMilliseconds(1);
        if (skip < TimeSpan.Zero) skip = TimeSpan.Zero;

        var startInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
                 {
                     "-v", "error", "-seek_timestamp", "1", "-ss", ConcatList.Seconds(seekTo), "-i", source.FilePath,
                     "-ss", ConcatList.Seconds(skip), "-frames:v", "1", "-an",
                     "-vf", $"scale=-2:'min({maxHeight},ih)'", "-f", "image2pipe", "-c:v", "bmp", "-",
                 })
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)!;
        await using var _ = cancellationToken.Register(() => ProcessRunner.Kill(process));
        using var image = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(image, cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await copy;
        var stderr = await errors;

        if (process.ExitCode != 0 || image.Length == 0)
            throw new InvalidOperationException($"FFmpeg couldn't decode the frame at {time}: {stderr.Trim()}");
        return image.ToArray();
    }
}
