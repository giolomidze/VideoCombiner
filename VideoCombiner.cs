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
            _totalDuration = GetClipDurations(files).Sum(d => d.TotalSeconds);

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
        /// Duration of each file, in order. A file whose duration can't be read counts as zero.
        /// </summary>
        public static IReadOnlyList<TimeSpan> GetClipDurations(IEnumerable<string> videoFiles)
        {
            var durations = new List<TimeSpan>();
            foreach (var file in videoFiles)
            {
                try
                {
                    using var tagFile = TagLib.File.Create(file);
                    durations.Add(tagFile.Properties.Duration);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error reading file {file}: {ex.Message}");
                    durations.Add(TimeSpan.Zero);
                }
            }

            return durations;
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