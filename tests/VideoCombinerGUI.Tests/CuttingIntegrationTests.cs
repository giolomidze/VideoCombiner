using System.Diagnostics;
using static VideoCombinerGUI.Tests.VideoCombinerTests;

namespace VideoCombinerGUI.Tests;

/// <summary>
/// End-to-end cut checks with the bundled FFmpeg: exact frame counts and a full decode with no errors.
/// Sources are 6 s, 30 fps, with a keyframe every second.
/// </summary>
[Trait("Category", "Integration")]
public class CuttingIntegrationTests : IDisposable
{
    private const string X264 = "-c:v libx264 -g 30 -keyint_min 30 -sc_threshold 0 -pix_fmt yuv420p";
    private const string X265Closed =
        "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=0 -tag:v hvc1 -pix_fmt yuv420p";
    private const string X265Open = // x265's default is open GOP
        "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0 -tag:v hvc1 -pix_fmt yuv420p";

    private readonly string _dir = Directory.CreateTempSubdirectory("videocombiner-cut-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static TimeSpan Frame(int index) => TimeSpan.FromTicks((long)Math.Round(index / 30.0 * TimeSpan.TicksPerSecond));

    [Fact]
    public async Task GetSourceInfoAsync_ReadsKeyframesAndBFrames()
    {
        var ffmpeg = RequireFfmpeg();
        var clip = await MakeClipAsync(ffmpeg, "a.mp4", X264);
        var combiner = new VideoCombiner(ffmpeg);

        var info = await combiner.Probe.GetSourceInfoAsync(clip, TestContext.Current.CancellationToken);

        Assert.Equal("h264", info.VideoCodec);
        Assert.True(info.HasBFrames);
        Assert.Null(info.PreciseUnavailableReason);
        Assert.Equal(180, info.Frames.Count);
        Assert.Equal(Enumerable.Range(0, 6).Select(i => TimeSpan.FromSeconds(i)), info.Keyframes.Select(k => k.Pts));
        Assert.All(info.Keyframes, k => Assert.True(k.IsClean));
    }

    [Fact]
    public async Task GetSourceInfoAsync_OpenGopHevc_HasUncleanKeyframes()
    {
        var ffmpeg = RequireFfmpeg();
        var clip = await MakeClipAsync(ffmpeg, "open.MOV", X265Open);
        var combiner = new VideoCombiner(ffmpeg);

        var info = await combiner.Probe.GetSourceInfoAsync(clip, TestContext.Current.CancellationToken);

        Assert.Contains(info.Keyframes.Skip(1), k => !k.IsClean);
        Assert.NotNull(info.PreciseUnavailableReason);
    }

    [Theory]
    [InlineData("a.mp4", X264)]
    [InlineData("a.MOV", X265Closed)]
    [InlineData("a.mkv", X264)]
    public async Task CombineAsync_SnapTrimAndSplit_ExactFramesAndNoDecodeErrors(string name, string codecArgs)
    {
        var ffmpeg = RequireFfmpeg();
        var clip = await MakeClipAsync(ffmpeg, name, codecArgs);
        var combiner = new VideoCombiner(ffmpeg);
        var info = await combiner.Probe.GetSourceInfoAsync(clip, TestContext.Current.CancellationToken);

        // Whole clip, then [2.4 → 2 s, 3.5 → 4 s) and [5 s, end): a split with the middle removed.
        var entries = new List<ClipEntry>
        {
            new(clip),
            new(clip)
            {
                Start = CutPlanner.ResolveStart(info, CutMode.Snap, TimeSpan.FromSeconds(2.4)),
                End = CutPlanner.ResolveEnd(info, CutMode.Snap, TimeSpan.FromSeconds(3.5)),
            },
            new(clip) { Start = CutPlanner.ResolveStart(info, CutMode.Snap, TimeSpan.FromSeconds(5)) },
        };
        Assert.Equal(TimeSpan.FromSeconds(2), entries[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(4), entries[1].End);

        var output = Path.Combine(_dir, "out" + Path.GetExtension(name));
        var lengths = await combiner.CombineAsync(entries, output, TestContext.Current.CancellationToken);

        // A whole file is placed by its container duration, which can include the audio's encoder delay (MKV:
        // 6.023 s); cut pieces are placed by their exact `duration` lines.
        Assert.Equal(6.0, lengths[0].TotalSeconds, 0.05);
        Assert.Equal([2.0, 1.0], lengths.Skip(1).Select(l => Math.Round(l.TotalSeconds, 6)));
        Assert.Equal(180 + 60 + 30, await CountVideoFramesAsync(ffmpeg, output));
        Assert.Equal("", await DecodeErrorsAsync(ffmpeg, output));
    }

    [Fact]
    public async Task CombineAsync_SnapOnOpenGop_UsesACleanKeyframe_NoDecodeErrors()
    {
        var ffmpeg = RequireFfmpeg();
        var clip = await MakeClipAsync(ffmpeg, "open.MOV", X265Open);
        var combiner = new VideoCombiner(ffmpeg);
        var info = await combiner.Probe.GetSourceInfoAsync(clip, TestContext.Current.CancellationToken);
        var start = CutPlanner.ResolveStart(info, CutMode.Snap, TimeSpan.FromSeconds(3.5));
        Assert.Contains(info.Keyframes, k => k.Pts == start && k.IsClean);

        var entries = new List<ClipEntry> { new(clip), new(clip) { Start = start } };
        var output = Path.Combine(_dir, "out.mov");
        await combiner.CombineAsync(entries, output, TestContext.Current.CancellationToken);

        var expected = 180 + (int)Math.Round((TimeSpan.FromSeconds(6) - start).TotalSeconds * 30);
        Assert.Equal(expected, await CountVideoFramesAsync(ffmpeg, output));
        Assert.Equal("", await DecodeErrorsAsync(ffmpeg, output));
    }

    [Fact]
    public async Task CombineAsync_PreciseH264_ExactFramesAndNoDecodeErrors()
    {
        var ffmpeg = RequireFfmpeg();
        var clip = await MakeClipAsync(ffmpeg, "a.mp4", X264);
        var combiner = new VideoCombiner(ffmpeg);

        // Frames 72 (2.4 s) to 134 (4.4667 s) inclusive: re-encoded head [2.4, 3), copied [3, 4), re-encoded
        // tail [4, 4.5). Placed after a whole clip, so the re-encoded head is mid-stream.
        var entries = new List<ClipEntry>
        {
            new(clip),
            new(clip) { Start = Frame(72), End = Frame(135), Mode = CutMode.Precise },
        };
        var output = Path.Combine(_dir, "out.mp4");
        var lengths = await combiner.CombineAsync(entries, output, TestContext.Current.CancellationToken);

        Assert.Equal(2.1, lengths[1].TotalSeconds, 3);
        Assert.Equal(180 + 63, await CountVideoFramesAsync(ffmpeg, output));
        Assert.Equal("", await DecodeErrorsAsync(ffmpeg, output));
    }

    [Fact]
    public async Task CombineAsync_PreciseCameraMov_ToMov_KeepsTracksTimecodeAndMetadata()
    {
        var ffmpeg = RequireFfmpeg();
        const string movExtras =
            "-f lavfi -i sine=duration=6:frequency=880 -map 0 -map 1 -map 2 -timecode 01:00:00:00 " +
            "-movflags use_metadata_tags -metadata com.apple.quicktime.make=Apple";
        var clip = await MakeClipAsync(ffmpeg, "cam.MOV", $"{movExtras} {X264}");
        var combiner = new VideoCombiner(ffmpeg);

        // The precise entry comes first, so its re-encoded head is the concat list's first file.
        var entries = new List<ClipEntry>
        {
            new(clip) { Start = Frame(72), End = Frame(135), Mode = CutMode.Precise },
            new(clip),
        };
        var output = Path.Combine(_dir, "out.mov");
        await combiner.CombineAsync(entries, output, TestContext.Current.CancellationToken);

        Assert.Equal(63 + 180, await CountVideoFramesAsync(ffmpeg, output));
        Assert.Equal("", await DecodeErrorsAsync(ffmpeg, output));
        var probe = await RunFfmpegAsync(ffmpeg, $"-hide_banner -i \"{output}\"", expectSuccess: false);
        Assert.Equal(2, probe.Split("Audio:").Length - 1);
        Assert.Contains("timecode", probe);
        Assert.Contains("com.apple.quicktime.make: Apple", probe);
    }

    [Fact]
    public async Task CombineAsync_MixedCodecs_RefusesInsteadOfWritingABrokenFile()
    {
        var ffmpeg = RequireFfmpeg();
        var hevc = await MakeClipAsync(ffmpeg, "a.MOV", X265Closed);
        var h264 = await MakeClipAsync(ffmpeg, "b.MOV", X264);
        var combiner = new VideoCombiner(ffmpeg);
        var output = Path.Combine(_dir, "out.mov");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            combiner.CombineAsync([new ClipEntry(hevc), new ClipEntry(h264)], output, TestContext.Current.CancellationToken));

        Assert.Contains("b.MOV", ex.Message);
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59)] // last frame before a keyframe
    [InlineData(60)] // a keyframe
    [InlineData(88)] // mid-GOP
    [InlineData(179)] // last frame
    public async Task GrabAsync_ReturnsExactlyTheRequestedFrame(int frame)
    {
        var ffmpeg = RequireFfmpeg();
        var clip = await MakeClipAsync(ffmpeg, "a.MOV", X265Closed);
        var ct = TestContext.Current.CancellationToken;
        var info = await new VideoCombiner(ffmpeg).Probe.GetSourceInfoAsync(clip, ct);

        var grabbed = await new FrameGrabber(ffmpeg).GrabAsync(info, info.Frames[frame].Pts, 720, ct);

        // Reference: the same frame picked by its number while decoding from the start.
        var reference = Path.Combine(_dir, "reference.bmp");
        await RunFfmpegAsync(ffmpeg, $"-y -v error -i \"{clip}\" -vf \"select=eq(n\\,{frame})\" -frames:v 1 -update 1 \"{reference}\"");
        Assert.Equal(await File.ReadAllBytesAsync(reference, ct), grabbed);
    }

    private static string RequireFfmpeg()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) Assert.Skip("external/ffmpeg.exe not found.");
        return ffmpeg;
    }

    private async Task<string> MakeClipAsync(string ffmpeg, string name, string codecArgs)
    {
        var path = Path.Combine(_dir, name);
        await RunFfmpegAsync(ffmpeg,
            "-y -loglevel error -f lavfi -i testsrc2=duration=6:size=320x180:rate=30 -f lavfi -i sine=duration=6 " +
            $"{codecArgs} -c:a aac \"{path}\"");
        return path;
    }

    /// <summary>
    /// Decodes the first video and audio streams with ffprobe and returns the decoders' error output (empty when
    /// clean). Decoder-only on purpose: an <c>-f null</c> muxer also warns when MKV's millisecond timestamps round
    /// to the same 1/30 s tick at a join, which isn't a decoding problem (all frames are present).
    /// </summary>
    private static async Task<string> DecodeErrorsAsync(string ffmpeg, string file)
    {
        var video = await RunFfprobeAsync(ffmpeg, $"-v error -count_frames -select_streams v:0 -show_entries stream=nb_read_frames -of csv=p=0 \"{file}\"");
        var audio = await RunFfprobeAsync(ffmpeg, $"-v error -count_frames -select_streams a:0 -show_entries stream=nb_read_frames -of csv=p=0 \"{file}\"");
        return (video.Errors + audio.Errors).Trim();
    }

    private static async Task<int> CountVideoFramesAsync(string ffmpeg, string file)
    {
        var result = await RunFfprobeAsync(ffmpeg,
            $"-v error -count_frames -select_streams v:0 -show_entries stream=nb_read_frames -of csv=p=0 \"{file}\"");
        return int.Parse(result.Output.Trim());
    }

    private static async Task<(string Output, string Errors)> RunFfprobeAsync(string ffmpeg, string arguments)
    {
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        var psi = new ProcessStartInfo(ffprobe, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        var output = proc.StandardOutput.ReadToEndAsync();
        var errors = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (await output, await errors);
    }
}
