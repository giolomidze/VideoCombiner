using System.Diagnostics;
using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// Builds the combined preview: the same stream-copy concat as the final output, written to a temp file.
/// Owns that file and deletes it when the preview is rebuilt or discarded. Not safe for overlapping builds:
/// await (or cancel and await) one build before starting the next.
/// <para/>
/// Files live in a per-process folder (<c>%TEMP%\VideoCombiner\session-&lt;pid&gt;</c>), deleted on
/// <see cref="Dispose"/>. If the app is killed (or stopped from the debugger), Dispose never runs, so a
/// new instance deletes folders whose process is no longer running.
/// </summary>
public sealed class PreviewService : IDisposable
{
    private const string SessionPrefix = "session-";

    private readonly VideoCombiner _combiner;
    private readonly string _sessionDirectory;

    public event Action<double>? ProgressChanged;

    public string? CurrentFile { get; private set; }

    public string SessionDirectory => _sessionDirectory;

    public PreviewService(string ffmpegPath, string? rootDirectory = null)
    {
        _combiner = new VideoCombiner(ffmpegPath);
        _combiner.ProcessingProgressChanged += p => ProgressChanged?.Invoke(p);

        var root = rootDirectory ?? Path.Combine(Path.GetTempPath(), "VideoCombiner");
        DeleteAbandonedSessions(root);
        _sessionDirectory = Path.Combine(root, SessionPrefix + Environment.ProcessId);
    }

    public async Task<(string Path, IReadOnlyList<ClipSegment> Segments)> BuildAsync(
        IReadOnlyList<string> files, CancellationToken cancellationToken = default)
    {
        if (files.Count == 0) throw new ArgumentException("No videos to preview.", nameof(files));

        Cleanup();
        Directory.CreateDirectory(_sessionDirectory);

        // Same container as the default output, so the preview matches what Combine produces.
        var extension = OutputFormat.GetDefaultExtension(files);
        var path = Path.Combine(_sessionDirectory, $"preview-{Guid.NewGuid():N}{extension}");

        try
        {
            var durations = await _combiner.GetClipDurationsAsync(files, cancellationToken);
            await _combiner.CombineVideosAsync(files, path, cancellationToken);
            CurrentFile = path;
            return (path, PreviewTimeline.Build(files, durations));
        }
        catch
        {
            TryDeleteFile(path); // remove a partial file left by a failed or cancelled build
            throw;
        }
    }

    /// <summary>
    /// Deletes the current preview file. The player must have released it first.
    /// </summary>
    public void Cleanup()
    {
        if (CurrentFile is null) return;
        TryDeleteFile(CurrentFile);
        CurrentFile = null;
    }

    /// <summary>
    /// Deletes this session's folder, including any file a failed delete or a cancelled build left behind.
    /// </summary>
    public void Dispose()
    {
        CurrentFile = null;
        TryDeleteDirectory(_sessionDirectory);
        _combiner.Dispose();
    }

    private static void DeleteAbandonedSessions(string root)
    {
        if (!Directory.Exists(root)) return;

        foreach (var dir in Directory.EnumerateDirectories(root, SessionPrefix + "*"))
        {
            var suffix = Path.GetFileName(dir)[SessionPrefix.Length..];
            if (int.TryParse(suffix, out var pid) && pid != Environment.ProcessId && !IsSameAppRunning(pid))
                TryDeleteDirectory(dir);
        }

        // Files from the first version of the preview, written directly into the root folder.
        foreach (var file in Directory.EnumerateFiles(root, "preview-*"))
            TryDeleteFile(file);
    }

    /// <summary>
    /// True if <paramref name="pid"/> is a running instance of this app (and not an unrelated process that
    /// reused the id).
    /// </summary>
    private static bool IsSameAppRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            using var current = Process.GetCurrentProcess();
            return process.ProcessName.Equals(current.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // no such process
        }
        catch (InvalidOperationException)
        {
            return false; // exited meanwhile
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Still locked (by the player). Removed with the session folder on Dispose.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
