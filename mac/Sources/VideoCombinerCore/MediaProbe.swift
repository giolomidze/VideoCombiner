import Foundation

/// Reads durations and cutting info with ffprobe. Values are printed with `-unit`, so the parser doesn't have to
/// assume seconds. Source info is cached per file version.
public actor MediaProbe {
    public nonisolated let ffprobe: URL
    private var cache: [CacheKey: Task<SourceInfo, Error>] = [:]

    private struct CacheKey: Hashable {
        var path: String
        var modified: Date?
    }

    public init(ffprobe: URL) {
        self.ffprobe = ffprobe
    }

    public struct ProbeError: LocalizedError {
        public var message: String
        public var errorDescription: String? { message }
    }

    /// The file's duration as FFmpeg reads it, or zero if it can't be read. The concat demuxer uses this duration to
    /// place the next file.
    public func duration(of file: String) async throws -> MediaTime {
        let result = try await run(["-v", "error", "-unit", "-show_entries", "format=duration",
                                    "-of", "default=noprint_wrappers=1:nokey=1", file])
        return result.status == 0 ? Self.parseProbeDuration(result.stdout) : .zero
    }

    /// Stream details and every video packet's timing, for cutting. Reads all packets (no decoding), so it takes about
    /// as long as reading the file once.
    public func sourceInfo(of file: String) async throws -> SourceInfo {
        let url = URL(fileURLWithPath: file)
        let key = CacheKey(path: url.standardizedFileURL.path,
                           modified: try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate)
        let task: Task<SourceInfo, Error>
        if let cached = cache[key] {
            task = cached
        } else {
            // Not cancelled with the caller: another caller may share it.
            task = Task { try await self.load(file) }
            cache[key] = task
        }
        do {
            return try await task.value
        } catch {
            cache[key] = nil // don't cache failures
            throw error
        }
    }

    private func load(_ file: String) async throws -> SourceInfo {
        let name = (file as NSString).lastPathComponent
        async let streamRun = run([
            "-v", "error", "-unit", "-select_streams", "v:0", "-show_entries",
            "stream=codec_name,profile,pix_fmt,has_b_frames,time_base,color_space,color_transfer,color_primaries,width,height"
                + ":format=duration,start_time",
            "-of", "default=nw=1", file,
        ])
        async let packetRun = run([
            "-v", "error", "-unit", "-select_streams", "v:0",
            "-show_entries", "packet=pts_time,dts_time,flags", "-of", "csv=p=0", file,
        ])
        async let audioRun = run([
            "-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_name",
            "-of", "default=noprint_wrappers=1:nokey=1", file,
        ])
        async let sideRun = run([
            "-v", "error", "-select_streams", "v:0", "-show_entries", "stream_side_data=side_data_type,rotation",
            "-of", "default=nw=1", file,
        ])
        let (stream, packets, audio, side) = try await (streamRun, packetRun, audioRun, sideRun)

        let values = SourceInfoParser.parseKeyValues(stream.stdout)
        guard stream.status == 0, let codec = values["codec_name"] else {
            throw ProbeError(message: "Couldn't read the video stream of \(name).")
        }
        guard packets.status == 0 else { throw ProbeError(message: "Couldn't read the video packets of \(name).") }
        let audioCodecs = SourceInfoParser.lines(audio.stdout)
        let sideValues = SourceInfoParser.parseKeyValues(side.stdout)
        let (frames, keyframes) = SourceInfoParser.parsePackets(packets.stdout)

        return SourceInfo(
            filePath: file,
            startTime: values["start_time"].flatMap(SourceInfoParser.parseSeconds) ?? .zero,
            duration: values["duration"].map(Self.parseProbeDuration) ?? .zero,
            videoCodec: codec,
            profile: values["profile"],
            pixelFormat: values["pix_fmt"],
            hasBFrames: values["has_b_frames"].map { $0 != "0" } ?? false,
            timeBaseDenominator: SourceInfoParser.parseTimeBaseDenominator(values["time_base"]),
            colorSpace: SourceInfoParser.knownColorValue(values, "color_space"),
            colorTransfer: SourceInfoParser.knownColorValue(values, "color_transfer"),
            colorPrimaries: SourceInfoParser.knownColorValue(values, "color_primaries"),
            width: values["width"].flatMap { Int($0) } ?? 0,
            height: values["height"].flatMap { Int($0) } ?? 0,
            audioCodec: audioCodecs.first,
            audioTrackCount: audioCodecs.count,
            rotation: sideValues["rotation"].flatMap { Int($0) } ?? 0,
            hasDolbyVision: side.stdout.contains("DOVI configuration record"),
            frames: frames,
            keyframes: keyframes)
    }

    /// File position and size of the first video packet.
    public func firstVideoPacket(of file: String) async throws -> (position: UInt64, size: Int) {
        let result = try await run(["-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#1",
                                    "-show_entries", "packet=pos,size", "-of", "default=nw=1", file])
        let values = SourceInfoParser.parseKeyValues(result.stdout)
        guard result.status == 0, let position = values["pos"].flatMap({ UInt64($0) }),
              let size = values["size"].flatMap({ Int($0) }) else {
            throw ProbeError(message: "Couldn't read the first frame of \((file as NSString).lastPathComponent).")
        }
        return (position, size)
    }

    /// Presentation times of the first `count` video packets, in display order.
    public func firstVideoFrameTimes(of file: String, count: Int = 16) async throws -> [MediaTime] {
        let result = try await run(["-v", "error", "-unit", "-select_streams", "v:0", "-read_intervals", "%+#\(count)",
                                    "-show_entries", "packet=pts_time", "-of", "csv=p=0", file])
        return SourceInfoParser.lines(result.stdout).compactMap(SourceInfoParser.parseSeconds).sorted()
    }

    /// Parses `format=duration` printed with `-unit`, e.g. "12.345000 s". Zero for "N/A", a missing unit, or a
    /// non-positive value.
    public static func parseProbeDuration(_ output: String) -> MediaTime {
        guard let d = SourceInfoParser.parseSeconds(output), d > .zero else { return .zero }
        return d
    }

    private nonisolated func run(_ arguments: [String]) async throws -> ProcessRunner.Result {
        guard FileManager.default.isExecutableFile(atPath: ffprobe.path) else {
            throw FFmpegTools.MissingToolError(url: ffprobe)
        }
        return try await ProcessRunner.run(ffprobe, arguments)
    }
}
