import Foundation

/// Joins clips with FFmpeg, applying their cuts. (The Windows app's `VideoCombiner`.)
public final class Combiner: Sendable {
    public let tools: FFmpegTools
    public let probe: MediaProbe

    /// - Parameter probe: a probe to share (and its cache); by default, one for the tools' ffprobe.
    public init(tools: FFmpegTools, probe: MediaProbe? = nil) {
        self.tools = tools
        self.probe = probe ?? MediaProbe(ffprobe: tools.ffprobe)
    }

    public struct CombineError: LocalizedError {
        public var message: String
        public var errorDescription: String? { message }
    }

    /// Joins whole files (no cuts).
    @discardableResult
    public func combine(files: [String], output: String,
                        progress: (@Sendable (Double) -> Void)? = nil) async throws -> [MediaTime] {
        try await combine(files.map { ClipEntry(filePath: $0) }, output: output, progress: progress)
    }

    /// Joins the entries, applying their cuts: without re-encoding when every cut is lossless, otherwise with
    /// `method`. The file is written next to `output` and moved into place only when complete, so a failed or
    /// cancelled combine never damages an existing file. Returns each entry's length in the output.
    @discardableResult
    public func combine(_ entries: [ClipEntry], output: String, method: PreciseMethod = .full,
                        progress: (@Sendable (Double) -> Void)? = nil) async throws -> [MediaTime] {
        guard !output.trimmingCharacters(in: .whitespaces).isEmpty else {
            throw CombineError(message: "Output file name cannot be empty.")
        }
        try tools.require(tools.ffmpeg)

        let outputURL = URL(fileURLWithPath: output).standardizedFileURL
        if entries.contains(where: { Self.samePath($0.filePath, outputURL.path) }) {
            throw CombineError(message: "The output can't replace one of the clips being combined.")
        }
        let partial = outputURL.deletingLastPathComponent().appendingPathComponent(
            ".\(outputURL.deletingPathExtension().lastPathComponent)-\(UUID().uuidString).\(outputURL.pathExtension)")
        let work = FileManager.default.temporaryDirectory.appendingPathComponent("videocombiner-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
        defer {
            try? FileManager.default.removeItem(at: partial)
            try? FileManager.default.removeItem(at: work)
        }

        // A stream-copy join of mismatched clips "succeeds" but writes a broken file, so refuse up front.
        var sources: [String: SourceInfo] = [:]
        if entries.count > 1 || entries.contains(where: \.isTrimmed) {
            for path in Self.distinctPaths(entries) { sources[path] = try await probe.sourceInfo(of: path) }
            if let reason = SourceInfo.incompatibility(entries.map { sources[$0.filePath]! }) {
                throw CombineError(message: reason)
            }
        }

        let lengths = try await entryLengths(entries)
        let total = lengths.reduce(MediaTime.zero, +).seconds
        let report: @Sendable (String) -> Void = { line in
            if let value = Self.parseProgress(line, totalSeconds: total) { progress?(value) }
        }

        if Self.needsReencoding(entries, sources), method == .full {
            let ranges = entries.map { entry in
                let source = sources[entry.filePath]!
                return ExportRange(source: source, from: entry.start ?? source.startTime, to: entry.end ?? source.end)
            }
            try await runMain(PreciseExport.fullArguments(ranges, output: partial.path), report: report)
        } else {
            try await joinPieces(entries, sources, lengths, work: work, output: partial.path, report: report)
        }

        try Task.checkCancellation()
        if FileManager.default.fileExists(atPath: outputURL.path) {
            _ = try FileManager.default.replaceItemAt(outputURL, withItemAt: partial)
        } else {
            try FileManager.default.moveItem(at: partial, to: outputURL)
        }
        progress?(100)
        return lengths
    }

    /// Whether combining these entries re-encodes anything.
    public static func needsReencoding(_ entries: [ClipEntry], _ sources: [String: SourceInfo]) -> Bool {
        entries.contains { entry in
            guard entry.isTrimmed, let source = sources[entry.filePath] else { return false }
            return CutPlanner.plan(entry, source).contains(where: \.isEncode)
        }
    }

    /// Joins whole files, copied pieces and re-encoded pieces with the concat demuxer (`-c copy`). HEVC with
    /// re-encoded pieces goes through MPEG-TS, so each piece carries its own decoder settings (`hev1`).
    private func joinPieces(_ entries: [ClipEntry], _ sources: [String: SourceInfo], _ lengths: [MediaTime],
                            work: URL, output: String, report: @escaping @Sendable (String) -> Void) async throws {
        let reencoded = Self.needsReencoding(entries, sources)
        if reencoded, let reason = entries.lazy.compactMap({ sources[$0.filePath]?.fastUnavailableReason }).first {
            throw CombineError(message: reason)
        }
        let first = entries.first.flatMap { sources[$0.filePath] }
        let inBand = reencoded && first?.videoCodec == "hevc"

        var items: [ConcatItem] = []
        var number = 0
        func nextPath(_ ext: String) -> String {
            number += 1
            return work.appendingPathComponent("piece-\(number)\(ext.isEmpty ? "" : ".\(ext)")").path
        }
        func add(_ path: String, _ duration: MediaTime?) async throws {
            var path = path
            if inBand {
                let stream = nextPath("ts")
                try await runTool(PreciseExport.toTransportStreamArguments(
                    input: path, hasAudio: (first?.audioTrackCount ?? 0) > 0, output: stream))
                path = stream
            }
            items.append(ConcatItem(filePath: path, duration: duration))
        }

        for (i, entry) in entries.enumerated() {
            guard entry.isTrimmed, let source = sources[entry.filePath] else {
                try await add(entry.filePath, inBand ? lengths[i] : nil)
                continue
            }
            let ext = (entry.filePath as NSString).pathExtension
            for piece in CutPlanner.plan(entry, source) {
                switch piece {
                case .copy(let copy) where copy.isWholeFile:
                    try await add(entry.filePath, copy.length)
                case .copy(let copy) where !source.isIsoBmff:
                    items.append(ConcatList.item(from: copy)) // MKV etc.: in/out points work there
                case .copy(let copy):
                    let copied = nextPath(ext)
                    try await runTool(PreciseExport.copyPieceArguments(source, piece: copy, output: copied))
                    if source.videoCodec == "hevc",
                       source.keyframes.contains(where: { $0.pts == copy.inPoint && !$0.isClean }) {
                        let packet = try await probe.firstVideoPacket(of: copied)
                        try HevcSplice.markSplicePoint(path: copied, position: packet.position, size: packet.size)
                    }
                    try await add(copied, copy.length)
                case .encode(let encode):
                    let rendered = nextPath(ext)
                    try await runTool(PreciseExport.encodePieceArguments(
                        source, from: encode.start, to: encode.start + encode.length, output: rendered))
                    try await add(rendered, encode.length)
                }
            }
        }

        let list = work.appendingPathComponent("list.txt")
        try ConcatList.build(items).write(to: list, atomically: true, encoding: .utf8)
        let arguments = Self.buildArguments(
            fileList: list.path, firstInput: entries.first?.filePath ?? "", output: output,
            inBandHevc: inBand && PreciseExport.isIsoBmff(output),
            rotation: inBand ? first?.rotation ?? 0 : 0, // MPEG-TS doesn't carry it
            timeScale: first?.timeBaseDenominator ?? 0)
        try await runMain(arguments, report: report)
    }

    /// The length each entry will have in the output, without combining anything.
    public func entryLengths(_ entries: [ClipEntry]) async throws -> [MediaTime] {
        var lengths: [MediaTime] = []
        for entry in entries {
            lengths.append(entry.isTrimmed
                ? CutPlanner.length(entry, try await probe.sourceInfo(of: entry.filePath))
                : try await probe.duration(of: entry.filePath))
        }
        return lengths
    }

    /// Duration of each whole file, in order, as FFmpeg reads it (zero for a file that can't be read).
    public func clipDurations(_ files: [String]) async throws -> [MediaTime] {
        var durations: [MediaTime] = []
        for file in files { durations.append(try await probe.duration(of: file)) }
        return durations
    }

    /// Builds the final FFmpeg command line. Other containers use FFmpeg's default stream selection (one video, one
    /// audio). MOV output keeps as much of the source as possible:
    /// - every video and audio track (`-map 0:v -map 0:a?`);
    /// - container metadata such as creation time, camera make/model and location, read from the first clip (the
    ///   concat demuxer doesn't pass it through) and written with `use_metadata_tags`, so keys like
    ///   `com.apple.quicktime.*` survive;
    /// - the timecode track, which the MOV muxer rebuilds from the video stream's timecode tag.
    public static func buildArguments(fileList: String, firstInput: String, output: String, inBandHevc: Bool = false,
                                      rotation: Int = 0, timeScale: Int = 0) -> [String] {
        var args = ["-y"]
        if rotation != 0 { args += ["-display_rotation:v:0", String(rotation)] }
        args += ["-f", "concat", "-safe", "0", "-i", fileList]
        if (output as NSString).pathExtension.lowercased() == "mov" {
            args += ["-i", firstInput, "-map", "0:v", "-map", "0:a?", "-map_metadata", "1",
                     "-movflags", "use_metadata_tags"]
        }
        args += ["-c", "copy"]
        if inBandHevc { args += ["-tag:v", "hev1"] }
        if timeScale > 0 && PreciseExport.isIsoBmff(output) { args += ["-video_track_timescale", String(timeScale)] }
        args += [output, "-progress", "pipe:1", "-loglevel", "error"]
        return args
    }

    /// Percentage for an FFmpeg progress line (`out_time=00:00:01.500000`), or nil when it has none. FFmpeg's first
    /// lines can hold a meaningless time (2562047788 hours), so those are ignored.
    public static func parseProgress(_ line: String, totalSeconds: Double) -> Double? {
        guard totalSeconds > 0,
              let match = line.firstMatch(of: /time=(\d{1,4}):(\d{2}):(\d{2}(?:\.\d+)?)(?!\d)/),
              let hours = Double(match.1), let minutes = Double(match.2), let seconds = Double(match.3) else {
            return nil
        }
        return min((hours * 3600 + minutes * 60 + seconds) / totalSeconds * 100, 100)
    }

    /// Runs FFmpeg on a short preparation step.
    private func runTool(_ arguments: [String]) async throws {
        let result = try await ProcessRunner.run(tools.ffmpeg, arguments)
        guard result.status == 0 else {
            throw CombineError(message: "FFmpeg couldn't prepare a piece.\n" + result.stderr.trimmingCharacters(in: .whitespacesAndNewlines))
        }
    }

    private static let maxErrorLines = 5

    /// Runs the step that writes the output, reporting progress from both streams.
    private func runMain(_ arguments: [String], report: @escaping @Sendable (String) -> Void) async throws {
        try tools.require(tools.ffmpeg)
        let result = try await ProcessRunner.run(tools.ffmpeg, arguments, onStdoutLine: report, onStderrLine: report)
        guard result.status == 0 else {
            let details = SourceInfoParser.lines(result.stderr).suffix(Self.maxErrorLines).joined(separator: "\n")
            throw CombineError(message: "FFmpeg encountered an error during processing."
                + (details.isEmpty ? "" : "\n" + details))
        }
    }

    /// macOS volumes are usually case-insensitive, so paths are compared that way (as on Windows).
    static func samePath(_ a: String, _ b: String) -> Bool {
        URL(fileURLWithPath: a).standardizedFileURL.path.lowercased() == URL(fileURLWithPath: b).standardizedFileURL.path.lowercased()
    }

    /// Every path as written (the probe caches, so each file is read once).
    private static func distinctPaths(_ entries: [ClipEntry]) -> [String] {
        var seen = Set<String>()
        return entries.map(\.filePath).filter { seen.insert($0).inserted }
    }
}
