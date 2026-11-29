using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// Builds the combined preview: the same stream-copy concat as the final output, written to a temp file.
/// Owns that file and deletes it when the preview is rebuilt or discarded. Not safe for overlapping builds:
/// await (or cancel and await) one build before starting the next.
/// </summary>
public sealed class PreviewService : IDisposable
{
    private readonly VideoCombiner _combiner;
    private readonly string _tempDirectory;
    private string? _buildingPath;

    public event Action<double>? ProgressChanged;

    public string? CurrentFile { get; private set; }

    public PreviewService(string ffmpegPath, string? tempDirectory = null)
    {
        _combiner = new VideoCombiner(ffmpegPath);
        _combiner.ProcessingProgressChanged += p => ProgressChanged?.Invoke(p);
        _tempDirectory = tempDirectory ?? Path.Combine(Path.GetTempPath(), "VideoCombiner");
    }

    public async Task<(string Path, IReadOnlyList<ClipSegment> Segments)> BuildAsync(
        IReadOnlyList<string> files, CancellationToken cancellationToken = default)
    {
        if (files.Count == 0) throw new ArgumentException("No videos to preview.", nameof(files));

        Cleanup();
        Directory.CreateDirectory(_tempDirectory);

        // Same container as the default output, so the preview matches what Combine produces.
        var extension = OutputFormat.GetDefaultExtension(files);
        var path = Path.Combine(_tempDirectory, $"preview-{Guid.NewGuid():N}{extension}");

        _buildingPath = path;
        try
        {
            var durations = await Task.Run(() => VideoCombiner.GetClipDurations(files), cancellationToken);
            await _combiner.CombineVideosAsync(files, path, cancellationToken);
            CurrentFile = path;
            return (path, PreviewTimeline.Build(files, durations));
        }
        catch
        {
            TryDelete(path); // remove a partial file left by a failed or cancelled build
            throw;
        }
        finally
        {
            _buildingPath = null;
        }
    }

    /// <summary>
    /// Deletes the current preview file. The player must have released it first.
    /// </summary>
    public void Cleanup()
    {
        if (CurrentFile is null) return;
        TryDelete(CurrentFile);
        CurrentFile = null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Still locked by the player. It's in %TEMP%, so a leftover file is harmless.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        Cleanup();
        // A build cancelled during shutdown may never resume to delete its own file.
        if (_buildingPath is not null) TryDelete(_buildingPath);
        _combiner.Dispose();
    }
}
