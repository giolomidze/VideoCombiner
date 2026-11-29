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

        public VideoCombiner(string ffmpegPath)
        {
            _ffmpegPath = ffmpegPath ?? throw new ArgumentNullException(nameof(ffmpegPath));
        }

        public async Task CombineVideosAsync(IEnumerable<string> videoFiles, string outputFileName,
            CancellationToken cancellationToken = default)
        {
            if (videoFiles == null) throw new ArgumentNullException(nameof(videoFiles));
            if (string.IsNullOrWhiteSpace(outputFileName))
                throw new ArgumentException("Output file name cannot be empty.", nameof(outputFileName));

            var files = videoFiles.ToList();
            if (!File.Exists(_ffmpegPath))
                throw new FileNotFoundException("FFmpeg executable not found.", _ffmpegPath);
            _totalDuration = (await GetClipDurationsAsync(files, cancellationToken)).Sum(d => d.TotalSeconds);

            var tempFileList = await CreateTempFileListAsync(files);

            try
            {
                await RunFfmpegProcessAsync(tempFileList, files.FirstOrDefault() ?? "", outputFileName, cancellationToken);
                await MonitorProcessingProgressAsync(outputFileName, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                TryDelete(outputFileName);
                throw;
            }
            finally
            {
                File.Delete(tempFileList);
            }
        }

        /// <summary>
        /// ffprobe.exe from the same FFmpeg build, expected next to ffmpeg.exe.
        /// </summary>
        public string FfprobePath => Path.Combine(Path.GetDirectoryName(_ffmpegPath) ?? "", "ffprobe.exe");

        /// <summary>
        /// Duration of each file, in order, as FFmpeg reads it. A file whose duration can't be read counts as zero.
        /// <para/>
        /// The concat demuxer uses each file's duration to place the next one ("each next file starts where the
        /// previous one finishes", ffmpeg-formats docs). Reading the duration with ffprobe, which uses the same
        /// libavformat build, gives exactly those clip boundaries.
        /// </summary>
        public async Task<IReadOnlyList<TimeSpan>> GetClipDurationsAsync(IEnumerable<string> videoFiles,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(FfprobePath))
                throw new FileNotFoundException("FFprobe executable not found.", FfprobePath);

            return await Task.WhenAll(videoFiles.Select(f => ProbeDurationAsync(f, cancellationToken)));
        }

        private async Task<TimeSpan> ProbeDurationAsync(string file, CancellationToken cancellationToken)
        {
            // -unit appends the unit ("12.345000 s"), so the parser doesn't have to assume seconds.
            var startInfo = new ProcessStartInfo(FfprobePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[]
                     {
                         "-v", "error", "-unit", "-show_entries", "format=duration",
                         "-of", "default=noprint_wrappers=1:nokey=1", file
                     })
                startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo)!;
            await using var _ = cancellationToken.Register(() => KillProcess(process));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var output = await stdoutTask;
            await stderrTask;

            if (process.ExitCode != 0) return TimeSpan.Zero;
            return ParseProbeDuration(output);
        }

        /// <summary>
        /// Parses ffprobe's <c>format=duration</c> printed with <c>-unit</c>, e.g. "12.345000 s".
        /// Returns zero for "N/A" or anything unexpected.
        /// </summary>
        public static TimeSpan ParseProbeDuration(string output)
        {
            var parts = output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1] == "s" &&
                double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
                seconds > 0 && double.IsFinite(seconds))
            {
                return TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
            }

            return TimeSpan.Zero;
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

        private async Task<string> CreateTempFileListAsync(IEnumerable<string> videoFiles)
        {
            var tempFileList = Path.GetTempFileName();
            await using var writer = new StreamWriter(tempFileList);
            foreach (var file in videoFiles)
            {
                await writer.WriteLineAsync($"file '{file}'");
            }

            return tempFileList;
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
            await using (cancellationToken.Register(() => KillProcess(process)))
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

        private static void KillProcess(Process process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }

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