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
            Assert.Equal(1.0, segments[1].Start.TotalSeconds, 3);
            Assert.StartsWith(previewDir, path);

            // Rebuilding replaces the previous preview file.
            var (secondPath, _) = await service.BuildAsync([clipB, clipA], TestContext.Current.CancellationToken);
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(secondPath));

            service.Cleanup();
            Assert.Empty(Directory.GetFiles(service.SessionDirectory));
            Assert.Null(service.CurrentFile);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Dispose_DeletesSessionFolderWithPreview()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            Assert.Skip("external/ffmpeg.exe not found.");

        var dir = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mp4");
            await GenerateClipAsync(ffmpeg, clip);

            var service = new PreviewService(ffmpeg, Path.Combine(dir, "preview"));
            var (path, _) = await service.BuildAsync([clip], TestContext.Current.CancellationToken);
            Assert.True(File.Exists(path));

            service.Dispose();

            Assert.False(Directory.Exists(service.SessionDirectory));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Constructor_DeletesSessionsOfExitedProcesses_AndOldLooseFiles()
    {
        var root = Directory.CreateTempSubdirectory("videocombiner-tests-").FullName;
        try
        {
            // A session left by a process that was killed (Windows process ids are multiples of 4,
            // so this one can't exist) and a loose file from the first version of the preview.
            var abandoned = Directory.CreateDirectory(Path.Combine(root, "session-2147483646")).FullName;
            File.WriteAllText(Path.Combine(abandoned, "preview-x.mp4"), "");
            File.WriteAllText(Path.Combine(root, "preview-old.mov"), "");
            var unrelated = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;

            using var service = new PreviewService("ffmpeg.exe", root);

            Assert.False(Directory.Exists(abandoned));
            Assert.False(File.Exists(Path.Combine(root, "preview-old.mov")));
            Assert.True(Directory.Exists(unrelated));
            Assert.Equal(Path.Combine(root, $"session-{Environment.ProcessId}"), service.SessionDirectory);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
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

            Assert.Empty(Directory.GetFiles(service.SessionDirectory));
            Assert.Null(service.CurrentFile);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
