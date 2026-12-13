using System.Diagnostics;
using static VideoCombinerGUI.Tests.VideoCombinerTests;

namespace VideoCombinerGUI.Tests;

public class HevcSpliceTests
{
    [Fact]
    public void Patch_ChangesOnlyTheCraTypeBits()
    {
        // SEI (39), then a CRA slice (21), each with a 4-byte length prefix.
        byte[] packet = [0, 0, 0, 3, 39 << 1, 1, 0xAA, 0, 0, 0, 3, 21 << 1, 1, 0xBB];
        byte[] expected = [0, 0, 0, 3, 39 << 1, 1, 0xAA, 0, 0, 0, 3, 18 << 1, 1, 0xBB];

        Assert.True(HevcSplice.Patch(packet));
        Assert.Equal(expected, packet);
    }

    [Fact]
    public void Patch_LeavesIdrAlone_AndRejectsUnexpectedLayouts()
    {
        byte[] idr = [0, 0, 0, 3, 20 << 1, 1, 0xBB];
        Assert.False(HevcSplice.Patch(idr));
        Assert.Throws<InvalidDataException>(() => HevcSplice.Patch(new byte[] { 0, 0, 0, 99, 42, 1, 0xBB }));
    }
}

/// <summary>
/// Checks which source frame every output frame is. Sources are 6 s, 30 fps, a keyframe every second.
/// </summary>
[Trait("Category", "Integration")]
public class PreciseExportTests : IDisposable
{
    private const string H264 = "-c:v libx264 -g 30 -keyint_min 30 -sc_threshold 0 -pix_fmt yuv420p -video_track_timescale 600";
    private const string HevcClosed = "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=0 -tag:v hvc1 -pix_fmt yuv420p -video_track_timescale 600";
    /// <summary>Like iPhone footage: 10-bit, open GOP, HLG, 1/600 s time base.</summary>
    private const string HevcOpen10 = "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=1 -tag:v hvc1 -pix_fmt yuv420p10le -color_primaries bt2020 -color_trc arib-std-b67 -colorspace bt2020nc -video_track_timescale 600";

    private readonly string _dir = Directory.CreateTempSubdirectory("videocombiner-precise-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static TimeSpan Frame(int index) => TimeSpan.FromTicks((long)Math.Round(index / 30.0 * TimeSpan.TicksPerSecond));

    [Theory]
    [InlineData("a.mp4", H264)]
    [InlineData("a.MOV", HevcClosed)]
    [InlineData("a.MOV", HevcOpen10)]
    public async Task Snap_AnyOrder_CopiesExactlyThePlannedFrames(string name, string codec)
    {
        var (combiner, clip, info) = await SetUpAsync(name, codec);
        var start1 = CutPlanner.ResolveStart(info, CutMode.Snap, Frame(100));
        var end1 = CutPlanner.ResolveEnd(info, CutMode.Snap, Frame(125));
        var start2 = CutPlanner.ResolveStart(info, CutMode.Snap, Frame(40));
        var end2 = CutPlanner.ResolveEnd(info, CutMode.Snap, Frame(55));
        Assert.Equal((Frame(90), Frame(30)), (Near(start1), Near(start2))); // really cut, not moved back to 0

        // Forward, then backward, then the whole file: the order that breaks open-GOP frame numbering.
        var output = Path.Combine(_dir, "out" + Path.GetExtension(name));
        await combiner.CombineAsync(
        [
            new(clip) { Start = start1, End = end1 }, new(clip) { Start = start2, End = end2 }, new(clip),
        ], output, Ct);

        var expected = Range(info, start1, end1).Concat(Range(info, start2, end2)).Concat(Enumerable.Range(0, 180)).ToList();
        Assert.Equal(expected.Select((await HashesAsync(clip)).ElementAt), await HashesAsync(output));
        Assert.Equal("", await DecodeErrorsAsync(output));
        await AssertTimingAsync(output, expected.Count);
    }

    [Theory]
    [InlineData("a.mp4", H264, PreciseMethod.Full)]
    [InlineData("a.MOV", HevcClosed, PreciseMethod.Full)]
    [InlineData("a.MOV", HevcOpen10, PreciseMethod.Full)]
    [InlineData("a.mp4", H264, PreciseMethod.Fast)]
    [InlineData("a.MOV", HevcClosed, PreciseMethod.Fast)]
    [InlineData("a.MOV", HevcOpen10, PreciseMethod.Fast)]
    public async Task Precise_KeepsExactlyTheChosenFrames(string name, string codec, PreciseMethod method)
    {
        var (combiner, clip, _) = await SetUpAsync(name, codec);
        var output = Path.Combine(_dir, "out" + Path.GetExtension(name));

        var lengths = await combiner.CombineAsync(
        [
            new(clip) { Start = Frame(72), End = Frame(135), Mode = CutMode.Precise },  // head, copy, tail
            new(clip) { Start = Frame(40), End = Frame(47), Mode = CutMode.Precise },   // inside one GOP
            new(clip),
            new(clip) { End = Frame(95), Mode = CutMode.Precise },
        ], output, Ct, method);

        var expected = Enumerable.Range(72, 63).Concat(Enumerable.Range(40, 7)).Concat(Enumerable.Range(0, 180))
            .Concat(Enumerable.Range(0, 95)).ToList();
        Assert.Equal([63 / 30.0, 7 / 30.0], lengths.Take(2).Select(l => l.TotalSeconds), (a, b) => Math.Abs(a - b) < 1e-5);
        await AssertShowsFramesAsync(clip, output, expected);
        Assert.Equal("", await DecodeErrorsAsync(output));
        await AssertTimingAsync(output, expected.Count);
        var tag = await ProbeAsync($"-select_streams v:0 -show_entries stream=codec_tag_string -of csv=p=0 \"{output}\"");
        if (codec != H264) Assert.Equal(method == PreciseMethod.Full ? "hvc1" : "hev1", tag);
    }

    [Theory]
    [InlineData(PreciseMethod.Full)]
    [InlineData(PreciseMethod.Fast)]
    public async Task Precise_RotatedClip_StaysUpright(PreciseMethod method)
    {
        var (combiner, clip, _) = await SetUpAsync("a.MOV", HevcOpen10);
        var rotated = Path.Combine(_dir, "rotated.MOV");
        await RunFfmpegAsync(FindFfmpeg()!, $"-y -v error -display_rotation:v:0 -90 -i \"{clip}\" -c copy -tag:v hvc1 -video_track_timescale 600 \"{rotated}\"");
        var info = await combiner.Probe.GetSourceInfoAsync(rotated, Ct);
        Assert.Equal(-90, info.Rotation);
        var output = Path.Combine(_dir, "out.mov");

        await combiner.CombineAsync([new(rotated) { Start = Frame(72), End = Frame(100), Mode = CutMode.Precise }], output, Ct, method);

        var result = await combiner.Probe.GetSourceInfoAsync(output, Ct);
        if (method == PreciseMethod.Fast) Assert.Equal(-90, result.Rotation);
        else Assert.Equal((info.Height, info.Width, 0), (result.Width, result.Height, result.Rotation));
        await AssertShowsFramesAsync(rotated, output, Enumerable.Range(72, 28).ToList());
    }

    [Fact]
    public async Task Cancelled_LeavesAnExistingOutputUntouched()
    {
        var (combiner, clip, _) = await SetUpAsync("a.mp4", H264);
        var output = Path.Combine(_dir, "existing.mp4");
        await File.WriteAllTextAsync(output, "keep me", Ct);
        using var cts = new CancellationTokenSource();
        combiner.ProcessingProgressReceived += _ => cts.Cancel(); // mid-encode

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => combiner.CombineAsync(
            [new(clip) { Start = Frame(72), Mode = CutMode.Precise }, new(clip)], output, cts.Token));

        Assert.Equal("keep me", await File.ReadAllTextAsync(output, Ct));
        Assert.Equal(2, Directory.GetFiles(_dir).Length); // the clip and the untouched output: no partial file
    }

    [Fact]
    public async Task OutputOverASource_IsRefused()
    {
        var (combiner, clip, _) = await SetUpAsync("a.mp4", H264);

        await Assert.ThrowsAsync<InvalidOperationException>(() => combiner.CombineAsync([new(clip), new(clip) { Start = Frame(30) }], clip, Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Near(TimeSpan t) => Frame((int)Math.Round(t.TotalSeconds * 30));

    private static IEnumerable<int> Range(SourceInfo info, TimeSpan start, TimeSpan? end) =>
        info.Frames.Select((f, i) => (f, i)).Where(x => x.f.Pts >= start && (end is null || x.f.Pts < end)).Select(x => x.i);

    private async Task<(VideoCombiner, string, SourceInfo)> SetUpAsync(string name, string codec)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) Assert.Skip("external/ffmpeg.exe not found.");
        var clip = Path.Combine(_dir, name);
        await RunFfmpegAsync(ffmpeg, "-y -v error -f lavfi -i testsrc2=duration=6:size=320x180:rate=30 -f lavfi -i sine=duration=6 " +
                                     $"{codec} -c:a aac \"{clip}\"");
        var combiner = new VideoCombiner(ffmpeg);
        return (combiner, clip, await combiner.Probe.GetSourceInfoAsync(clip, Ct));
    }

    private async Task<List<string>> HashesAsync(string file)
    {
        var list = Path.Combine(_dir, $"{Guid.NewGuid():N}.md5");
        await RunFfmpegAsync(FindFfmpeg()!, $"-y -v error -i \"{file}\" -map 0:v:0 -fps_mode passthrough -f framemd5 \"{list}\"");
        var hashes = (await File.ReadAllLinesAsync(list, Ct)).Where(l => !l.StartsWith('#')).Select(l => l.Split(',')[^1].Trim()).ToList();
        File.Delete(list);
        return hashes;
    }

    /// <summary>Every output frame looks more like its expected source frame than like the ones next to it.</summary>
    private async Task AssertShowsFramesAsync(string source, string output, IReadOnlyList<int> expected)
    {
        var src = await ThumbnailsAsync(source);
        var outFrames = await ThumbnailsAsync(output);
        Assert.Equal(expected.Count, outFrames.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var best = Enumerable.Range(expected[i] - 2, 5).Where(n => n >= 0 && n < src.Count)
                .MinBy(n => Difference(src[n], outFrames[i]));
            Assert.True(best == expected[i], $"Output frame {i} shows source frame {best}, expected {expected[i]}.");
        }
    }

    private static long Difference(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum;
    }

    private async Task<List<byte[]>> ThumbnailsAsync(string file)
    {
        const int size = 160 * 160;
        var raw = Path.Combine(_dir, $"{Guid.NewGuid():N}.raw");
        await RunFfmpegAsync(FindFfmpeg()!, $"-y -v error -i \"{file}\" -map 0:v:0 -fps_mode passthrough -vf scale=160:160,format=gray -f rawvideo \"{raw}\"");
        var bytes = await File.ReadAllBytesAsync(raw, Ct);
        File.Delete(raw);
        return bytes.Chunk(size).ToList();
    }

    /// <summary>Frames are evenly spaced (30 fps, within a couple of 1/600 s ticks) and audio has no gaps or overlaps.</summary>
    private async Task AssertTimingAsync(string file, int frames)
    {
        var video = Numbers(await ProbeAsync($"-select_streams v:0 -show_entries frame=pts_time -of csv=p=0 \"{file}\""));
        Assert.Equal(frames, video.Count);
        for (var i = 1; i < video.Count; i++)
            Assert.True(video[i] - video[i - 1] is > 0.025 and < 0.045, $"Frame {i} comes {video[i] - video[i - 1]:F4} s after the previous one.");

        var audio = Numbers(await ProbeAsync($"-select_streams a:0 -show_entries packet=pts_time -of csv=p=0 \"{file}\""));
        for (var i = 1; i < audio.Count; i++)
            Assert.True(audio[i] - audio[i - 1] is > 0 and < 0.07, $"Audio packet {i} comes {audio[i] - audio[i - 1]:F4} s after the previous one.");
        Assert.InRange(audio[^1] - video[^1], -0.15, 0.15);
    }

    private static List<double> Numbers(string csv) => csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => double.Parse(l.Trim().TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).ToList();

    private static async Task<string> DecodeErrorsAsync(string file)
    {
        var result = await RunAsync($"-v error -count_frames -show_entries stream=nb_read_frames -of csv=p=0 \"{file}\"");
        return result.Errors.Trim();
    }

    private static async Task<string> ProbeAsync(string arguments) => (await RunAsync("-v error " + arguments)).Output.Trim();

    private static async Task<(string Output, string Errors)> RunAsync(string arguments)
    {
        var ffprobe = Path.Combine(Path.GetDirectoryName(FindFfmpeg()!)!, "ffprobe.exe");
        var psi = new ProcessStartInfo(ffprobe, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (await output, await errors);
    }
}
