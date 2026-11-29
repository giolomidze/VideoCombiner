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

        public async Task CombineVideosAsync(IEnumerable<string> videoFiles, string outputFileName)
        {
            if (videoFiles == null) throw new ArgumentNullException(nameof(videoFiles));
            if (string.IsNullOrWhiteSpace(outputFileName))
                throw new ArgumentException("Output file name cannot be empty.", nameof(outputFileName));

            _totalDuration = await CalculateTotalDurationAsync(videoFiles);

            var tempFileList = await CreateTempFileListAsync(videoFiles);

            try
            {
                await RunFfmpegProcessAsync(tempFileList, videoFiles.FirstOrDefault() ?? "", outputFileName);
                await MonitorProcessingProgressAsync(outputFileName);
            }
            finally
            {
                File.Delete(tempFileList);
            }
        }

        private Task<double> CalculateTotalDurationAsync(IEnumerable<string> videoFiles)
        {
            double totalDuration = 0;
            foreach (var file in videoFiles)
            {
                try
                {
                    using var tagFile = TagLib.File.Create(file);
                    totalDuration += tagFile.Properties.Duration.TotalSeconds;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error reading file {file}: {ex.Message}");
                }
            }

            return Task.FromResult(totalDuration);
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

        private async Task RunFfmpegProcessAsync(string tempFileList, string firstInputFile, string outputFileName)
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

            await _ffmpegProcess.WaitForExitAsync();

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

        private async Task MonitorProcessingProgressAsync(string outputFileName)
        {
            const int refreshInterval = 500; // milliseconds
            var fileInfo = new FileInfo(outputFileName);
            long previousSize = 0;

            while ((_ffmpegProcess != null && !_ffmpegProcess.HasExited) || previousSize != fileInfo.Length)
            {
                await Task.Delay(refreshInterval);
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