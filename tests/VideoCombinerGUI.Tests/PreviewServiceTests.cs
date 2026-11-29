using static VideoCombinerGUI.Tests.VideoCombinerTests;

namespace VideoCombinerGUI.Tests;

[Trait("Category", "Integration")]
public class PreviewServiceTests
{
    [Fact]
    public async Task BuildAsync_WritesPreviewAndSegments_CleanupDeletesIt()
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
            var previewDir = Path.Combine(dir, "preview");

            using var service = new PreviewService(ffmpeg, previewDir);
            var (path, segments) = await service.BuildAsync([clipA, clipB], TestContext.Current.CancellationToken);

            Assert.True(File.Exists(path));
            Assert.Equal(".mp4", Path.GetExtension(path));
            Assert.Equal(path, service.CurrentFile);
            Assert.Equal(2, segments.Count);
            Assert.InRange(segments[1].Start.TotalSeconds, 0.9, 1.1);

            // Rebuilding replaces the previous preview file.
            var (secondPath, _) = await service.BuildAsync([clipB, clipA], TestContext.Current.CancellationToken);
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(secondPath));

            service.Cleanup();
            Assert.Empty(Directory.GetFiles(previewDir));
            Assert.Null(service.CurrentFile);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task BuildAsync_Cancelled_LeavesNoFile()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            Assert.Skip("external/ffmpeg.exe not found.");

        var dir = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mp4");
            await GenerateClipAsync(ffmpeg, clip);
            var previewDir = Path.Combine(dir, "preview");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            using var service = new PreviewService(ffmpeg, previewDir);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BuildAsync([clip], cts.Token));

            Assert.Empty(Directory.GetFiles(previewDir));
            Assert.Null(service.CurrentFile);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
