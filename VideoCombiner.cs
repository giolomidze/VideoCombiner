using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using File = System.IO.File;

namespace VideoCombinerGUI
{
    public class VideoCombiner : IDisposable
    {
        private readonly string _ffmpegPath;
        private Process? _ffmpegProcess;
        private double _totalDuration;

        public event Action<double> ProcessingProgressChanged = null!;
        public event Action<string> ProcessingProgressReceived = null!;

        /// <param name="probe">A probe to share (and its cache); by default, one for ffprobe next to ffmpeg.</param>
        public VideoCombiner(string ffmpegPath, MediaProbe? probe = null)
        {
            _ffmpegPath = ffmpegPath ?? throw new ArgumentNullException(nameof(ffmpegPath));
            Probe = probe ?? new MediaProbe(Path.Combine(Path.GetDirectoryName(_ffmpegPath) ?? "", "ffprobe.exe"));
        }

        /// <summary>ffprobe from the same FFmpeg build, expected next to ffmpeg.exe.</summary>
        public MediaProbe Probe { get; }

        public string FfprobePath => Probe.FfprobePath;

        /// <summary>Joins whole files (no cuts).</summary>
        public Task CombineVideosAsync(IEnumerable<string> videoFiles, string outputFileName,
            CancellationToken cancellationToken = default)
        {
            if (videoFiles == null) throw new ArgumentNullException(nameof(videoFiles));
            return CombineAsync(videoFiles.Select(f => new ClipEntry(f)).ToList(), outputFileName, cancellationToken);
        }

        /// <summary>
        /// Joins the entries, applying their cuts, in one stream-copy concat run. Cut points become concat
        /// <c>inpoint</c>/<c>outpoint</c>/<c>duration</c> lines (see <see cref="CutPlanner"/>); frames a Precise cut
        /// can't copy are re-encoded into short pieces first. Returns each entry's length in the output.
        /// </summary>
        public async Task<IReadOnlyList<TimeSpan>> CombineAsync(IReadOnlyList<ClipEntry> entries,
            string outputFileName, CancellationToken cancellationToken = default)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            if (string.IsNullOrWhiteSpace(outputFileName))
                throw new ArgumentException("Output file name cannot be empty.", nameof(outputFileName));
            if (!File.Exists(_ffmpegPath))
                throw new FileNotFoundException("FFmpeg executable not found.", _ffmpegPath);

            var workDirectory = Directory.CreateTempSubdirectory("videocombiner-").FullName;
            try
            {
                var (items, lengths) = await PrepareAsync(entries, workDirectory, cancellationToken);
                _totalDuration = lengths.Sum(d => d.TotalSeconds);

                var listPath = Path.Combine(workDirectory, "list.txt");
                await File.WriteAllTextAsync(listPath, ConcatList.Build(items), cancellationToken);

                await RunFfmpegProcessAsync(listPath, entries.FirstOrDefault()?.FilePath ?? "", outputFileName,
                    cancellationToken);
                await MonitorProcessingProgressAsync(outputFileName, cancellationToken);
                return lengths;
            }
            catch (OperationCanceledException)
            {
                TryDelete(outputFileName);
                throw;
            }
            finally
            {
                TryDeleteDirectory(workDirectory);
            }
        }

        /// <summary>
        /// Duration of each whole file, in order, as FFmpeg reads it (zero for a file that can't be read).
        /// </summary>
        public async Task<IReadOnlyList<TimeSpan>> GetClipDurationsAsync(IEnumerable<string> videoFiles,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(FfprobePath))
                throw new FileNotFoundException("FFprobe executable not found.", FfprobePath);
            return await Task.WhenAll(videoFiles.Select(f => Probe.GetDurationAsync(f, cancellationToken)));
        }

        /// <summary>The length each entry will have in the output, without combining anything.</summary>
        public async Task<IReadOnlyList<TimeSpan>> GetEntryLengthsAsync(IReadOnlyList<ClipEntry> entries,
            CancellationToken cancellationToken = default)
        {
            var lengths = new List<TimeSpan>(entries.Count);
            foreach (var entry in entries)
            {
                lengths.Add(entry.IsTrimmed
                    ? CutPlanner.Length(entry, await Probe.GetSourceInfoAsync(entry.FilePath, cancellationToken))
                    : await Probe.GetDurationAsync(entry.FilePath, cancellationToken));
            }
            return lengths;
        }

        private async Task<(List<ConcatItem> Items, List<TimeSpan> Lengths)> PrepareAsync(
            IReadOnlyList<ClipEntry> entries, string workDirectory, CancellationToken cancellationToken)
        {
            // A stream-copy join of mismatched clips "succeeds" but writes a broken file, so refuse up front.
            if (entries.Count > 1)
            {
                var sources = await Task.WhenAll(entries.Select(e => e.FilePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(path => Probe.GetSourceInfoAsync(path, cancellationToken)));
                if (SourceInfo.Incompatibility(sources) is { } reason) throw new InvalidOperationException(reason);
            }

            var items = new List<ConcatItem>();
            var lengths = new List<TimeSpan>(entries.Count);
            var pieceNumber = 0;

            foreach (var entry in entries)
            {
                if (!entry.IsTrimmed)
                {
                    items.Add(new ConcatItem(entry.FilePath));
                    lengths.Add(await Probe.GetDurationAsync(entry.FilePath, cancellationToken));
                    continue;
                }

                var source = await Probe.GetSourceInfoAsync(entry.FilePath, cancellationToken);
                foreach (var piece in CutPlanner.Plan(entry, source))
                {
                    switch (piece)
                    {
                        case CopyPiece copy:
                            items.Add(ConcatList.FromPiece(copy));
                            break;
                        case EncodePiece encode:
                            var rendered = Path.Combine(workDirectory,
                                $"piece-{++pieceNumber}{Path.GetExtension(entry.FilePath)}");
                            await RenderPieceAsync(source, encode, rendered, cancellationToken);
                            items.Add(new ConcatItem(rendered, Duration: encode.Length));
                            break;
                    }
                }
                lengths.Add(CutPlanner.Length(entry, source));
            }

            return (items, lengths);
        }

        /// <summary>
        /// Re-encodes the frames displayed in [Start, Start + Length) so they can be joined with stream-copied
        /// pieces.
        /// <list type="bullet">
        /// <item>Video: libx264 with the source's profile, pixel format, color tags and (MP4/MOV) time base, because
        /// "All files must have the same streams (same codecs, same time base, etc.)" (ffmpeg-formats, concat).</item>
        /// <item>Seeking: <c>-seek_timestamp 1</c> makes the input <c>-ss</c> "an actual timestamp, ... not offset by
        /// the start time of the file" (ffmpeg docs), matching the file-timeline times used everywhere else. The
        /// input <c>-ss</c> goes to the keyframe at or before Start; the output <c>-ss</c> then "decodes but discards
        /// input until the timestamps reach position", which also trims the stream-copied audio (an input
        /// <c>-ss</c> alone keeps copied audio from the keyframe on: tested).</item>
        /// </list>
        /// </summary>
        private async Task RenderPieceAsync(SourceInfo source, EncodePiece piece, string outputPath,
            CancellationToken cancellationToken)
        {
            var seekTo = source.StartTime;
            foreach (var k in source.Keyframes)
            {
                if (k.Pts > piece.Start) break;
                seekTo = k.Pts;
            }

            var args = new List<string>
            {
                "-v", "error", "-y",
                "-seek_timestamp", "1", "-ss", ConcatList.Seconds(seekTo), "-i", source.FilePath,
                "-ss", ConcatList.Seconds(piece.Start - seekTo), "-t", ConcatList.Seconds(piece.Length),
                "-map", "0:v:0", "-map", "0:a?",
                "-c:v", "libx264", "-preset", "medium", "-crf", "16",
                "-profile:v", source.X264Profile!, "-pix_fmt", source.PixelFormat!,
                "-c:a", "copy",
            };
            if (source.ColorSpace is { } colorSpace) args.AddRange(["-colorspace", colorSpace]);
            if (source.ColorTransfer is { } transfer) args.AddRange(["-color_trc", transfer]);
            if (source.ColorPrimaries is { } primaries) args.AddRange(["-color_primaries", primaries]);
            if (source.TimeBaseDenominator > 0 &&
                Path.GetExtension(outputPath).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v")
                args.AddRange(["-video_track_timescale", source.TimeBaseDenominator.ToString()]);
            args.Add(outputPath);

            var startInfo = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo)!;
            string stderr;
            await using (cancellationToken.Register(() => ProcessRunner.Kill(process)))
            {
                stderr = await process.StandardError.ReadToEndAsync(CancellationToken.None);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new Exception($"FFmpeg couldn't re-encode part of {Path.GetFileName(source.FilePath)}." +
                                    Environment.NewLine + stderr.Trim());
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private async Task RunFfmpegProcessAsync(string tempFileList, string firstInputFile, string outputFileName,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(_ffmpegPath))
            {
                throw new FileNotFoundException("FFmpeg executable not found.", _ffmpegPath);
            }

            _ffmpegProcess = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    Arguments = BuildArguments(tempFileList, firstInputFile, outputFileName),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                }
            };

            var errorLines = new Queue<string>();
            _ffmpegProcess.OutputDataReceived += (_, e) => { if (e.Data != null) OnProcessingProgressReceived(e.Data); };
            _ffmpegProcess.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (errorLines)
                {
                    errorLines.Enqueue(e.Data);
                    while (errorLines.Count > MaxErrorLines) errorLines.Dequeue();
                }
                OnProcessingProgressReceived(e.Data);
            };

            _ffmpegProcess.Start();
            _ffmpegProcess.BeginOutputReadLine();
            _ffmpegProcess.BeginErrorReadLine();

            // Kill FFmpeg from the cancellation callback itself, so it stops even if nothing awaits this method
            // any more (for example, when the window closes mid-build).
            var process = _ffmpegProcess;
            await using (cancellationToken.Register(() => ProcessRunner.Kill(process)))
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    await process.WaitForExitAsync(CancellationToken.None);
                    throw;
                }
            }

            // If the kill won the race, the wait completes normally; report a cancel, not an FFmpeg error.
            cancellationToken.ThrowIfCancellationRequested();

            if (_ffmpegProcess.ExitCode != 0)
            {
                string details;
                lock (errorLines) details = string.Join(Environment.NewLine, errorLines);
                var message = "FFmpeg encountered an error during processing.";
                if (!string.IsNullOrWhiteSpace(details)) message += Environment.NewLine + details;
                throw new Exception(message);
            }
        }

        private const int MaxErrorLines = 5;

        /// <summary>
        /// Builds the FFmpeg command line. Other containers use FFmpeg's default stream selection (one video,
        /// one audio). MOV output keeps as much of the source as possible:
        /// - every video and audio track (<c>-map 0:v -map 0:a?</c>);
        /// - container metadata such as creation time, camera make/model and location, read from the first clip
        ///   (the concat demuxer doesn't pass it through) and written with <c>use_metadata_tags</c> so
        ///   non-standard keys like <c>com.apple.quicktime.*</c> survive;
        /// - the timecode track, which the MOV muxer rebuilds from the video stream's timecode tag.
        /// </summary>
        public static string BuildArguments(string fileListPath, string firstInputFile, string outputFileName)
        {
            var concatInput = $"-y -f concat -safe 0 -i \"{fileListPath}\"";
            var output = $"-c copy \"{outputFileName}\" -progress pipe:1 -loglevel error";

            if (!string.Equals(Path.GetExtension(outputFileName), ".mov", StringComparison.OrdinalIgnoreCase))
                return $"{concatInput} {output}";

            return $"{concatInput} -i \"{firstInputFile}\" -map 0:v -map 0:a? -map_metadata 1 " +
                   $"-movflags use_metadata_tags {output}";
        }

        private void OnProcessingProgressReceived(string data)
        {
            if (string.IsNullOrEmpty(data)) return;

            ProcessingProgressReceived?.Invoke(data);

            var timeMatch = Regex.Match(data, @"time=(\d+:\d+:\d+.\d+)");
            if (timeMatch.Success)
            {
                var time = TimeSpan.Parse(timeMatch.Groups[1].Value);
                var progress = (_totalDuration > 0) ? (time.TotalSeconds / _totalDuration) * 100 : 0;
                ProcessingProgressChanged?.Invoke(progress);
            }
        }

        private async Task MonitorProcessingProgressAsync(string outputFileName, CancellationToken cancellationToken)
        {
            const int refreshInterval = 500; // milliseconds
            var fileInfo = new FileInfo(outputFileName);
            long previousSize = 0;

            while ((_ffmpegProcess != null && !_ffmpegProcess.HasExited) || previousSize != fileInfo.Length)
            {
                await Task.Delay(refreshInterval, cancellationToken);
                fileInfo.Refresh();

                if (previousSize != fileInfo.Length)
                {
                    double progress = (double)fileInfo.Length / (fileInfo.Length + 1) * 100;
                    previousSize = fileInfo.Length;
                    ProcessingProgressChanged?.Invoke(Math.Min(progress, 100));
                }
            }

            ProcessingProgressChanged?.Invoke(100);
        }

        public void Dispose()
        {
            _ffmpegProcess?.Dispose();
        }
    }
}