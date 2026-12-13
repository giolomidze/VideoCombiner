using static VideoCombinerGUI.Tests.VideoCombinerTests;

namespace VideoCombinerGUI.Tests;

public class JpegSplitterTests
{
    [Fact]
    public void Append_MarkerSplitAcrossReads_FindsEveryEnd()
    {
        var splitter = new JpegSplitter();

        Assert.Empty(splitter.Append([0xFF, 0xD8, 0x01, 0xFF, 0x00, 0xD9, 0xFF])); // FF 00 D9 is image data
        Assert.Equal([8L], splitter.Append([0xD9, 0xFF, 0xD8, 0x02]));
        Assert.Equal([13L], splitter.Append([0xFF, 0xD9]));
    }
}

public class ScrubProxyTests
{
    [Theory]
    [InlineData(100, 100, 1)]
    [InlineData(101, 100, 2)]
    [InlineData(250, 100, 3)]
    [InlineData(0, 100, 1)]
    public void StrideFor_LongClip_KeepsAtMostTheMaximum(int frames, int max, int expected)
    {
        Assert.Equal(expected, ScrubProxy.StrideFor(frames, max));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TryGet_OpenGopHevc_ReturnsTheRequestedFrame(int stride)
    {
        // Arrange: each frame is a different, uniform brightness.
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) Assert.Skip("external/ffmpeg.exe not found.");
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("videocombiner-scrub-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mov");
            await RunFfmpegAsync(ffmpeg, "-y -v error -f lavfi -i color=black:size=320x180:rate=30:duration=3 -vf " +
                "\"geq=lum='20+N*2':cb=128:cr=128\" -c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=1:crf=4 " +
                $"-pix_fmt yuv420p -tag:v hvc1 \"{clip}\"");
            var info = await new VideoCombiner(ffmpeg).Probe.GetSourceInfoAsync(clip, ct);
            using var proxy = new ScrubProxy(ffmpeg, info, maxFrames: (90 + stride - 1) / stride);
            Assert.Equal(stride, proxy.Stride);
            Assert.Null(proxy.TryGet(0)); // not built yet

            // Act
            await proxy.BuildAsync();

            // Assert
            foreach (var frame in new[] { 0, 1, 27, 28, 29, 30, 31, 59, 60, 89 })
            {
                var brightness = await BrightnessAsync(ffmpeg, proxy.TryGet(frame)!.Value.Jpeg, dir);
                var expected = (20 + frame / stride * stride * 2 - 16) * 255 / 219.0; // video to full range
                Assert.InRange(brightness, expected - 1.1, expected + 1.1); // one frame is 2.3 levels
            }
            Assert.Null(proxy.TryGet(90));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryGet_OnlyKeyframesReady_ReturnsTheKeyframeBeforeAndSaysItIsNotExact()
    {
        // Arrange
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) Assert.Skip("external/ffmpeg.exe not found.");
        var dir = Directory.CreateTempSubdirectory("videocombiner-scrub-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mov");
            await RunFfmpegAsync(ffmpeg, "-y -v error -f lavfi -i color=black:size=320x180:rate=30:duration=3 -vf " +
                "\"geq=lum='20+N*2':cb=128:cr=128\" -c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=1:crf=4 " +
                $"-pix_fmt yuv420p -tag:v hvc1 \"{clip}\"");
            var info = await new VideoCombiner(ffmpeg).Probe.GetSourceInfoAsync(clip, TestContext.Current.CancellationToken);
            using var proxy = new ScrubProxy(ffmpeg, info);

            // Act
            await proxy.BuildKeyframesAsync();

            // Assert
            foreach (var (frame, shown) in new[] { (0, 0), (29, 0), (30, 30), (45, 30), (60, 60), (89, 60) })
            {
                var result = proxy.TryGet(frame)!.Value;
                Assert.Equal(frame == shown, result.IsExact);
                var expected = (20 + shown * 2 - 16) * 255 / 219.0;
                Assert.InRange(await BrightnessAsync(ffmpeg, result.Jpeg, dir), expected - 1.1, expected + 1.1);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(-90, "transpose=clock")]
    [InlineData(90, "transpose=cclock")]
    [InlineData(180, "hflip,vflip")]
    public void Filters_RotatedClip_RotatesAfterScaling(int rotation, string expected)
    {
        var source = new SourceInfo
        {
            FilePath = "a.mov", StartTime = default, Duration = default, VideoCodec = "hevc", Width = 3840, Height = 2160,
            Rotation = rotation, Frames = [], Keyframes = [],
        };

        Assert.EndsWith("," + expected, ScrubProxy.Filters(source, 1, useGpu: false));
        Assert.EndsWith("," + expected, ScrubProxy.Filters(source, 1, useGpu: true));
    }

    [Theory]
    [InlineData(3840, 2160, true)]
    [InlineData(1280, 720, true)]
    [InlineData(1279, 720, false)] // halving would leave fewer pixels than a proxy frame has
    public void Filters_Gpu_HalvesOnlyVideoLargeEnough(int width, int height, bool halves)
    {
        var source = new SourceInfo
        {
            FilePath = "a.mov", StartTime = default, Duration = default, VideoCodec = "hevc", Width = width, Height = height,
            Frames = [], Keyframes = [],
        };

        Assert.Equal(halves, ScrubProxy.Filters(source, 1, useGpu: true).Contains("iw/2"));
    }

    /// <summary>Guards against a scaler so rough that a proxy frame looks more like its neighbours (it happened).</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryGet_DetailedLargeVideo_LooksLikeTheSharpFrameAndNotItsNeighbours()
    {
        // Arrange
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) Assert.Skip("external/ffmpeg.exe not found.");
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("videocombiner-scrub-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mov");
            await RunFfmpegAsync(ffmpeg, "-y -v error -f lavfi -i mandelbrot=size=1920x1080:rate=30 -t 1 -c:v libx265 " +
                $"-x265-params log-level=error -pix_fmt yuv420p -tag:v hvc1 \"{clip}\"");
            var info = await new VideoCombiner(ffmpeg).Probe.GetSourceInfoAsync(clip, ct);
            using var proxy = new ScrubProxy(ffmpeg, info);
            var grabber = new FrameGrabber(ffmpeg);

            // Act
            await proxy.BuildAsync();

            // Assert
            var shown = await PixelsAsync(ffmpeg, proxy.TryGet(20)!.Value.Jpeg, dir);
            async Task<double> DifferenceFrom(int frame)
            {
                var sharp = await PixelsAsync(ffmpeg, await grabber.GrabAsync(info, info.Frames[frame].Pts, 720, ct), dir);
                return shown.Zip(sharp, (a, b) => Math.Abs(a - b)).Average();
            }
            var same = await DifferenceFrom(20);
            Assert.InRange(same, 0, 10);
            Assert.True(same < await DifferenceFrom(19) && same < await DifferenceFrom(21));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Dispose_DeletesTheTempFile()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) Assert.Skip("external/ffmpeg.exe not found.");
        var dir = Directory.CreateTempSubdirectory("videocombiner-scrub-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mp4");
            await GenerateClipAsync(ffmpeg, clip);
            var info = await new VideoCombiner(ffmpeg).Probe.GetSourceInfoAsync(clip, TestContext.Current.CancellationToken);
            var before = TempFiles();
            var proxy = new ScrubProxy(ffmpeg, info);
            await proxy.BuildAsync();
            Assert.NotNull(proxy.TryGet(0));
            var created = TempFiles().Except(before).ToList();

            proxy.Dispose();

            Assert.NotEmpty(created);
            Assert.Null(proxy.TryGet(0));
            Assert.All(created, f => Assert.False(File.Exists(f)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static List<string> TempFiles() => Directory.GetFiles(Path.GetTempPath(), "videocombiner-scrub-*.tmp").ToList();

    private static async Task<byte[]> PixelsAsync(string ffmpeg, byte[] image, string dir)
    {
        var file = Path.Combine(dir, "image");
        var raw = Path.Combine(dir, "image.raw");
        await File.WriteAllBytesAsync(file, image, TestContext.Current.CancellationToken);
        await RunFfmpegAsync(ffmpeg, $"-y -v error -i \"{file}\" -vf scale=640:360:flags=bicubic,format=rgb24 -f rawvideo \"{raw}\"");
        return await File.ReadAllBytesAsync(raw, TestContext.Current.CancellationToken);
    }

    private static async Task<double> BrightnessAsync(string ffmpeg, byte[] jpeg, string dir)
    {
        var file = Path.Combine(dir, "frame.jpg");
        var raw = Path.Combine(dir, "frame.raw");
        await File.WriteAllBytesAsync(file, jpeg, TestContext.Current.CancellationToken);
        await RunFfmpegAsync(ffmpeg, $"-y -v error -i \"{file}\" -vf format=yuvj420p,extractplanes=y -f rawvideo \"{raw}\"");
        return (await File.ReadAllBytesAsync(raw, TestContext.Current.CancellationToken)).Average(b => (double)b);
    }
}
