using System.Diagnostics;

namespace VideoCombinerGUI.Tests;

public class VideoCombinerTests
{
    [Fact]
    public void Constructor_NullPath_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new VideoCombiner(null!));
    }

    [Fact]
    public async Task CombineVideosAsync_NullFiles_Throws()
    {
        using var combiner = new VideoCombiner("ffmpeg.exe");

        await Assert.ThrowsAsync<ArgumentNullException>(() => combiner.CombineVideosAsync(null!, "out.mp4", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CombineVideosAsync_EmptyOutputName_Throws(string output)
    {
        using var combiner = new VideoCombiner("ffmpeg.exe");

        await Assert.ThrowsAsync<ArgumentException>(() => combiner.CombineVideosAsync(["a.mp4"], output, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CombineVideosAsync_MissingFfmpeg_ThrowsFileNotFound()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-ffmpeg-{Guid.NewGuid():N}.exe");
        using var combiner = new VideoCombiner(missing);

        var ex = await Assert.ThrowsAsync<FileNotFoundException>(
            () => combiner.CombineVideosAsync(["a.mp4", "b.mp4"], "out.mp4", TestContext.Current.CancellationToken));
        Assert.Equal(missing, ex.FileName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CombineVideosAsync_TwoClips_ProducesOutputAndReportsCompletion()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            Assert.Skip("external/ffmpeg.exe not found.");

        var dir = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            var clipA = Path.Combine(dir, "a.mp4");
            var clipB = Path.Combine(dir, "b.mp4");
            await GenerateClipAsync(ffmpeg, clipA);
            await GenerateClipAsync(ffmpeg, clipB);

            var output = Path.Combine(dir, "combined.mp4");
            var progress = new List<double>();
            using var combiner = new VideoCombiner(ffmpeg);
            combiner.ProcessingProgressChanged += p => { lock (progress) progress.Add(p); };

            await combiner.CombineVideosAsync([clipA, clipB], output, TestContext.Current.CancellationToken);

            var info = new FileInfo(output);
            Assert.True(info.Exists, "Combined output file was not created.");
            Assert.True(info.Length > 0, "Combined output file is empty.");
            Assert.NotEmpty(progress);
            Assert.Equal(100, progress[^1]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("out.mov")]
    [InlineData("OUT.MOV")]
    public void BuildArguments_MovOutput_KeepsAllTracksAndFirstClipMetadata(string output)
    {
        var args = VideoCombiner.BuildArguments("list.txt", "first.MOV", output);

        Assert.Contains("-i \"first.MOV\"", args);
        Assert.Contains("-map 0:v -map 0:a?", args);
        Assert.Contains("-map_metadata 1", args);
        Assert.Contains("-movflags use_metadata_tags", args);
    }

    [Theory]
    [InlineData("out.mp4")]
    [InlineData("out.mkv")]
    [InlineData("out.webm")]
    [InlineData("out.avi")]
    public void BuildArguments_OtherOutput_UsesDefaultStreamSelection(string output)
    {
        var args = VideoCombiner.BuildArguments("list.txt", "first.mov", output);

        Assert.DoesNotContain("-map", args);
        Assert.DoesNotContain("first.mov", args);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CombineVideosAsync_MovClips_ToMov_KeepsTracksTimecodeAndMetadata()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            Assert.Skip("external/ffmpeg.exe not found.");

        var dir = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            // Clips shaped like camera footage: two audio tracks, a timecode track and Apple metadata.
            const string movExtras =
                "-f lavfi -i sine=duration=1 -f lavfi -i sine=duration=1:frequency=880 -map 0 -map 1 -map 2 " +
                "-shortest -timecode 01:00:00:00 -movflags use_metadata_tags " +
                "-metadata com.apple.quicktime.make=Apple -metadata creation_time=2026-11-01T10:00:00Z";
            var clipA = Path.Combine(dir, "a.MOV");
            var clipB = Path.Combine(dir, "b.MOV");
            await GenerateClipAsync(ffmpeg, clipA, movExtras);
            await GenerateClipAsync(ffmpeg, clipB, movExtras);

            var output = Path.Combine(dir, "combined.mov");
            using var combiner = new VideoCombiner(ffmpeg);

            await combiner.CombineVideosAsync([clipA, clipB], output, TestContext.Current.CancellationToken);

            var info = new FileInfo(output);
            Assert.True(info.Exists, "Combined output file was not created.");
            Assert.True(info.Length > 0, "Combined output file is empty.");

            // ffmpeg exits non-zero when given an input and no output; the stream listing is still printed.
            var probe = await RunFfmpegAsync(ffmpeg, $"-hide_banner -i \"{output}\"", expectSuccess: false);
            Assert.Equal(2, probe.Split("Audio:").Length - 1);
            Assert.Contains("tmcd", probe);
            Assert.Contains("timecode        : 01:00:00", probe);
            Assert.Contains("com.apple.quicktime.make: Apple", probe);
            Assert.Contains("creation_time   : 2026-11-01T10:00:00", probe);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CombineVideosAsync_Cancelled_ThrowsAndLeavesNoOutput()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            Assert.Skip("external/ffmpeg.exe not found.");

        var dir = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            var clipA = Path.Combine(dir, "a.mp4");
            var clipB = Path.Combine(dir, "b.mp4");
            await GenerateClipAsync(ffmpeg, clipA);
            await GenerateClipAsync(ffmpeg, clipB);

            var output = Path.Combine(dir, "combined.mp4");
            using var combiner = new VideoCombiner(ffmpeg);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => combiner.CombineVideosAsync([clipA, clipB], output, cts.Token));
            Assert.False(File.Exists(output), "Cancelled combine left a partial output file.");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetClipDurations_ReturnsEachClipsDuration_AndZeroForUnreadable()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            Assert.Skip("external/ffmpeg.exe not found.");

        var dir = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mp4");
            await GenerateClipAsync(ffmpeg, clip);
            var missing = Path.Combine(dir, "missing.mp4");

            var durations = VideoCombiner.GetClipDurations([clip, missing]);

            Assert.Equal(2, durations.Count);
            Assert.InRange(durations[0].TotalSeconds, 0.9, 1.1);
            Assert.Equal(TimeSpan.Zero, durations[1]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    internal static string? FindFfmpeg()
    {
        // Walk up from the test output folder to the repo root, which holds external/ffmpeg.exe.
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "external", "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static Task GenerateClipAsync(string ffmpeg, string path, string extraArgs = "")
    {
        return RunFfmpegAsync(ffmpeg,
            $"-y -loglevel error -f lavfi -i testsrc=duration=1:size=160x120:rate=10 {extraArgs} -pix_fmt yuv420p \"{path}\"");
    }

    private static async Task<string> RunFfmpegAsync(string ffmpeg, string arguments, bool expectSuccess = true)
    {
        var psi = new ProcessStartInfo(ffmpeg, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (expectSuccess)
            Assert.True(proc.ExitCode == 0, $"ffmpeg failed: {stderr}");
        return stderr;
    }
}
