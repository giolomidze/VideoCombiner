using System.Diagnostics;
using System.Globalization;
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
        /// Joins the entries, applying their cuts. Without re-encoding when every cut is lossless; otherwise with
        /// <paramref name="preciseMethod"/>. The file is written next to <paramref name="outputFileName"/> and moved
        /// into place only when it's complete, so a failed or cancelled combine never damages an existing file.
        /// Returns each entry's length in the output.
        /// </summary>
        public async Task<IReadOnlyList<TimeSpan>> CombineAsync(IReadOnlyList<ClipEntry> entries,
            string outputFileName, CancellationToken cancellationToken = default,
            PreciseMethod preciseMethod = PreciseMethod.Full)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            if (string.IsNullOrWhiteSpace(outputFileName))
                throw new ArgumentException("Output file name cannot be empty.", nameof(outputFileName));
            if (!File.Exists(_ffmpegPath))
                throw new FileNotFoundException("FFmpeg executable not found.", _ffmpegPath);

            var fullOutput = Path.GetFullPath(outputFileName);
            if (entries.Any(e => string.Equals(Path.GetFullPath(e.FilePath), fullOutput, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The output can't replace one of the clips being combined.");
            var partial = Path.Combine(Path.GetDirectoryName(fullOutput)!,
                $".{Path.GetFileNameWithoutExtension(fullOutput)}-{Guid.NewGuid():N}{Path.GetExtension(fullOutput)}");

            var workDirectory = Directory.CreateTempSubdirectory("videocombiner-").FullName;
            try
            {
                // A stream-copy join of mismatched clips "succeeds" but writes a broken file, so refuse up front.
                var sources = new Dictionary<string, SourceInfo>(StringComparer.OrdinalIgnoreCase);
                if (entries.Count > 1 || entries.Any(e => e.IsTrimmed))
                {
                    foreach (var path in entries.Select(e => e.FilePath).Distinct(StringComparer.OrdinalIgnoreCase))
                        sources[path] = await Probe.GetSourceInfoAsync(path, cancellationToken);
                    if (SourceInfo.Incompatibility(entries.Select(e => sources[e.FilePath]).ToList()) is { } reason)
                        throw new InvalidOperationException(reason);
                }

                var lengths = await GetEntryLengthsAsync(entries, cancellationToken);
                _totalDuration = lengths.Sum(d => d.TotalSeconds);

                if (NeedsReencoding(entries, sources) && preciseMethod == PreciseMethod.Full)
                {
                    var ranges = entries.Select(e => new ExportRange(sources[e.FilePath],
                        e.Start ?? sources[e.FilePath].StartTime, e.End ?? sources[e.FilePath].End)).ToList();
                    await RunFfmpegProcessAsync(info =>
                    {
                        foreach (var arg in PreciseExport.FullArguments(ranges, partial)) info.ArgumentList.Add(arg);
                    }, cancellationToken);
                }
                else
                {
                    await JoinPiecesAsync(entries, sources, lengths, workDirectory, partial, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partial, fullOutput, overwrite: true);
                ProcessingProgressChanged?.Invoke(100);
                return lengths;
            }
            finally
            {
                TryDelete(partial);
                TryDeleteDirectory(workDirectory);
            }
        }

        /// <summary>Whether combining these entries re-encodes anything.</summary>
        public static bool NeedsReencoding(IReadOnlyList<ClipEntry> entries, IReadOnlyDictionary<string, SourceInfo> sources) =>
            entries.Any(e => e.IsTrimmed && CutPlanner.Plan(e, sources[e.FilePath]).Any(p => p is EncodePiece));

        /// <summary>
        /// Joins whole files, copied pieces and re-encoded pieces with the concat demuxer (<c>-c copy</c>). HEVC with
        /// re-encoded pieces goes through MPEG-TS, so each piece carries its own decoder settings (<c>hev1</c>).
        /// </summary>
        private async Task JoinPiecesAsync(IReadOnlyList<ClipEntry> entries, IReadOnlyDictionary<string, SourceInfo> sources,
            IReadOnlyList<TimeSpan> lengths, string workDirectory, string output, CancellationToken cancellationToken)
        {
            var reencoded = NeedsReencoding(entries, sources);
            if (reencoded && entries.Select(e => sources[e.FilePath].FastUnavailableReason).FirstOrDefault(r => r != null) is { } reason)
                throw new InvalidOperationException(reason);
            var inBand = reencoded && sources[entries[0].FilePath].VideoCodec == "hevc";

            var items = new List<ConcatItem>();
            var number = 0;
            string NextPath(string extension) => Path.Combine(workDirectory, $"piece-{++number}{extension}");
            async Task Add(string path, TimeSpan? duration)
            {
                if (inBand)
                {
                    var stream = NextPath(".ts");
                    await RunToolAsync(PreciseExport.ToTransportStreamArguments(path, sources[entries[0].FilePath].AudioTrackCount > 0, stream), cancellationToken);
                    path = stream;
                }
                items.Add(new ConcatItem(path, Duration: duration));
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!entry.IsTrimmed)
                {
                    await Add(entry.FilePath, inBand ? lengths[i] : null);
                    continue;
                }

                var source = sources[entry.FilePath];
                foreach (var piece in CutPlanner.Plan(entry, source))
                {
                    switch (piece)
                    {
                        case CopyPiece { IsWholeFile: true }:
                            await Add(entry.FilePath, piece.Length);
                            break;
                        case CopyPiece copy when !source.IsIsoBmff:
                            items.Add(ConcatList.FromPiece(copy)); // MKV etc.: in/out points work there (tested)
                            break;
                        case CopyPiece copy:
                            var copied = NextPath(Path.GetExtension(entry.FilePath));
                            await RunToolAsync(PreciseExport.CopyPieceArguments(source, copy, copied), cancellationToken);
                            if (source.VideoCodec == "hevc" &&
                                source.Keyframes.Any(k => k.Pts == copy.InPoint && !k.IsClean))
                            {
                                var (position, size) = await Probe.GetFirstVideoPacketAsync(copied, cancellationToken);
                                HevcSplice.MarkSplicePoint(copied, position, size);
                            }
                            await Add(copied, copy.Length);
                            break;
                        case EncodePiece encode:
                            var rendered = NextPath(Path.GetExtension(entry.FilePath));
                            await RunToolAsync(PreciseExport.EncodePieceArguments(source, encode.Start,
                                encode.Start + encode.Length, rendered), cancellationToken);
                            await Add(rendered, encode.Length);
                            break;
                    }
                }
            }

            var listPath = Path.Combine(workDirectory, "list.txt");
            await File.WriteAllTextAsync(listPath, ConcatList.Build(items), cancellationToken);
            var rotation = inBand ? sources[entries[0].FilePath].Rotation : 0; // MPEG-TS doesn't carry it
            var arguments = BuildArguments(listPath, entries.FirstOrDefault()?.FilePath ?? "", output,
                inBand && PreciseExport.IsIsoBmff(output), rotation,
                sources.Count > 0 ? sources[entries[0].FilePath].TimeBaseDenominator : 0);
            await RunFfmpegProcessAsync(info => info.Arguments = arguments, cancellationToken);
        }

        /// <summary>Runs FFmpeg on a short preparation step.</summary>
        private async Task RunToolAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            foreach (var arg in arguments) startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo)!;
            string stderr;
            await using (cancellationToken.Register(() => ProcessRunner.Kill(process)))
            {
                stderr = await process.StandardError.ReadToEndAsync(CancellationToken.None);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new Exception("FFmpeg couldn't prepare a piece." + Environment.NewLine + stderr.Trim());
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

        private async Task RunFfmpegProcessAsync(Action<ProcessStartInfo> configure, CancellationToken cancellationToken)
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
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                }
            };

            configure(_ffmpegProcess.StartInfo);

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
        public static string BuildArguments(string fileListPath, string firstInputFile, string outputFileName,
            bool inBandHevc = false, int rotation = 0, int timeScale = 0)
        {
            var rotate = rotation == 0 ? "" : $"-display_rotation:v:0 {rotation} ";
            var concatInput = $"-y {rotate}-f concat -safe 0 -i \"{fileListPath}\"";
            var tag = inBandHevc ? "-tag:v hev1 " : "";
            var scale = timeScale > 0 && PreciseExport.IsIsoBmff(outputFileName) ? $"-video_track_timescale {timeScale} " : "";
            var output = $"-c copy {tag}{scale}\"{outputFileName}\" -progress pipe:1 -loglevel error";

            if (!string.Equals(Path.GetExtension(outputFileName), ".mov", StringComparison.OrdinalIgnoreCase))
                return $"{concatInput} {output}";

            return $"{concatInput} -i \"{firstInputFile}\" -map 0:v -map 0:a? -map_metadata 1 " +
                   $"-movflags use_metadata_tags {output}";
        }

        private void OnProcessingProgressReceived(string data)
        {
            if (string.IsNullOrEmpty(data)) return;

            ProcessingProgressReceived?.Invoke(data);

            if (ParseProgress(data, _totalDuration) is { } progress) ProcessingProgressChanged?.Invoke(progress);
        }

        /// <summary>
        /// Percentage for an FFmpeg progress line (<c>out_time=00:00:01.500000</c>), or null when it has none. FFmpeg's
        /// first lines can hold a meaningless time (tested: 2562047788 hours), so those are ignored.
        /// </summary>
        public static double? ParseProgress(string line, double totalSeconds)
        {
            var match = Regex.Match(line, @"time=(\d{1,4}):(\d{2}):(\d{2}(?:\.\d+)?)(?!\d)");
            if (!match.Success || totalSeconds <= 0) return null;
            var seconds = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 3600 +
                          int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60 +
                          double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            return Math.Min(seconds / totalSeconds * 100, 100);
        }

        public void Dispose()
        {
            _ffmpegProcess?.Dispose();
        }
    }
}