import Foundation

/// A video packet's presentation and decoding time, on the file's own timeline.
public struct VideoFrame: Hashable, Sendable {
    public var pts: MediaTime
    public var dts: MediaTime?

    public init(pts: MediaTime, dts: MediaTime?) {
        self.pts = pts
        self.dts = dts
    }
}

/// A keyframe (ffprobe packet flag `K`). `isClean` means no packet after it in decode order (before the next
/// keyframe) is displayed before it, so the GOP doesn't reference earlier pictures and a concat piece can start here
/// losslessly. Open-GOP encodes (x265's default, iPhone HEVC) have unclean keyframes: their leading pictures need the
/// previous GOP.
public struct Keyframe: Hashable, Sendable {
    public var pts: MediaTime
    public var dts: MediaTime?
    public var isClean: Bool
    /// Display time of the earliest leading picture, when there are any.
    public var leadingStart: MediaTime?
    /// Decoding time of the first packet after the leading pictures.
    public var trailingDts: MediaTime?

    public init(pts: MediaTime, dts: MediaTime?, isClean: Bool, leadingStart: MediaTime? = nil,
                trailingDts: MediaTime? = nil) {
        self.pts = pts
        self.dts = dts
        self.isClean = isClean
        self.leadingStart = leadingStart
        self.trailingDts = trailingDts
    }
}

/// What cutting needs to know about a source's first video stream. All times are on the file's own timeline, which is
/// what the concat demuxer's `inpoint`/`outpoint` use.
public struct SourceInfo: Sendable {
    public var filePath: String
    public var startTime: MediaTime
    public var duration: MediaTime
    public var videoCodec: String
    public var profile: String?
    public var pixelFormat: String?
    public var hasBFrames = false
    public var timeBaseDenominator = 0
    public var colorSpace: String?
    public var colorTransfer: String?
    public var colorPrimaries: String?
    public var width = 0
    public var height = 0
    /// First audio stream's codec, or nil when the file has no audio.
    public var audioCodec: String?
    public var audioTrackCount = 0
    /// Display rotation in degrees (counter-clockwise), from the container.
    public var rotation = 0
    public var hasDolbyVision = false
    /// Video frames sorted by presentation time.
    public var frames: [VideoFrame]
    /// Keyframes sorted by presentation time.
    public var keyframes: [Keyframe]

    public init(filePath: String, startTime: MediaTime, duration: MediaTime, videoCodec: String,
                profile: String? = nil, pixelFormat: String? = nil, hasBFrames: Bool = false,
                timeBaseDenominator: Int = 0, colorSpace: String? = nil, colorTransfer: String? = nil,
                colorPrimaries: String? = nil, width: Int = 0, height: Int = 0, audioCodec: String? = nil,
                audioTrackCount: Int = 0, rotation: Int = 0, hasDolbyVision: Bool = false,
                frames: [VideoFrame], keyframes: [Keyframe]) {
        self.filePath = filePath
        self.startTime = startTime
        self.duration = duration
        self.videoCodec = videoCodec
        self.profile = profile
        self.pixelFormat = pixelFormat
        self.hasBFrames = hasBFrames
        self.timeBaseDenominator = timeBaseDenominator
        self.colorSpace = colorSpace
        self.colorTransfer = colorTransfer
        self.colorPrimaries = colorPrimaries
        self.width = width
        self.height = height
        self.audioCodec = audioCodec
        self.audioTrackCount = audioTrackCount
        self.rotation = rotation
        self.hasDolbyVision = hasDolbyVision
        self.frames = frames
        self.keyframes = keyframes
    }

    public var end: MediaTime { startTime + duration }

    public var fileName: String { (filePath as NSString).lastPathComponent }

    public var isIsoBmff: Bool { PreciseExport.isIsoBmff(filePath) }

    /// Whether a lossless piece can start at this keyframe. Open-GOP HEVC keyframes work too, by dropping their
    /// leading pictures and marking the splice (`HevcSplice`), in MP4/MOV files.
    public func canStart(at keyframe: Keyframe) -> Bool {
        keyframe.isClean || (videoCodec == "hevc" && isIsoBmff)
    }

    /// What clips must share to be joined without re-encoding: "All files must have the same streams (same codecs,
    /// same time base, etc.)" (ffmpeg-formats, concat).
    public var formatSummary: String {
        "\(videoCodec.uppercased()) \(width)x\(height) \(pixelFormat ?? ""), "
            + (audioCodec.map { "\($0.uppercased()) audio" } ?? "no audio")
            + (rotation == 0 ? "" : ", rotated \(rotation)°")
    }

    /// Why the clips can't be joined losslessly (naming the first that differs from the first clip), or nil.
    public static func incompatibility(_ sources: [SourceInfo]) -> String? {
        guard let first = sources.first else { return nil }
        for other in sources.dropFirst() where other.formatSummary != first.formatSummary {
            return "\(other.fileName) (\(other.formatSummary)) doesn't match \(first.fileName) "
                + "(\(first.formatSummary)). Clips are joined without re-encoding, so they must share codec, "
                + "resolution and pixel format, and the audio codec."
        }
        return nil
    }

    /// Why frame-accurate cuts aren't available for this clip, or nil if they are.
    public var preciseUnavailableReason: String? {
        guard videoCodec == "h264" || videoCodec == "hevc" else {
            return "Precise needs H.264 or HEVC video; this clip is \(videoCodec.uppercased())."
        }
        guard ["yuv420p", "yuvj420p", "yuv420p10le"].contains(pixelFormat ?? "") else {
            return "Precise needs 8- or 10-bit 4:2:0 video; this clip is \(pixelFormat ?? "unknown")."
        }
        return nil
    }

    /// Why the Fast precise export isn't available for this clip, or nil if it is.
    public var fastUnavailableReason: String? {
        if let reason = preciseUnavailableReason { return reason }
        if videoCodec == "h264" && (pixelFormat == "yuv420p10le" || x264Profile == nil) {
            return "Fast doesn't support the H.264 profile \"\(profile ?? "")\"."
        }
        if videoCodec == "hevc" && !isIsoBmff { return "Fast needs HEVC in an MP4 or MOV file." }
        if videoCodec == "hevc", let audio = audioCodec, !["aac", "mp3", "ac3", "eac3"].contains(audio) {
            return "Fast doesn't support \(audio.uppercased()) audio with HEVC."
        }
        return nil
    }

    /// libx264 profile matching the source, or nil if unsupported.
    public var x264Profile: String? {
        switch profile {
        case "Baseline", "Constrained Baseline": "baseline"
        case "Main": "main"
        case "High": "high"
        default: nil
        }
    }
}

/// Parses ffprobe output (run with `-unit`, so every time value ends in " s").
public enum SourceInfoParser {
    /// Parses `-select_streams v:0 -show_entries packet=pts_time,dts_time,flags -of csv=p=0` output: one packet per
    /// line in decode order, e.g. `2.000000 s,1.933333 s,K__`.
    public static func parsePackets(_ csv: String) -> (frames: [VideoFrame], keyframes: [Keyframe]) {
        var packets: [(pts: MediaTime, dts: MediaTime?, key: Bool)] = []
        for line in lines(csv) {
            let fields = line.split(separator: ",", omittingEmptySubsequences: false).map(String.init)
            guard fields.count >= 3, let pts = parseSeconds(fields[0]) else { continue }
            packets.append((pts, parseSeconds(fields[1]), fields[2].hasPrefix("K")))
        }

        var keyframes: [Keyframe] = []
        for i in packets.indices where packets[i].key {
            // Leading pictures: decoded after the keyframe, shown before it.
            var leadingStart: MediaTime?
            var trailingDts: MediaTime?
            var j = i + 1
            while j < packets.count && !packets[j].key {
                if packets[j].pts < packets[i].pts {
                    if leadingStart == nil || packets[j].pts < leadingStart! { leadingStart = packets[j].pts }
                    trailingDts = nil
                } else if trailingDts == nil {
                    trailingDts = packets[j].dts
                }
                j += 1
            }
            keyframes.append(Keyframe(pts: packets[i].pts, dts: packets[i].dts, isClean: leadingStart == nil,
                                      leadingStart: leadingStart, trailingDts: trailingDts))
        }

        // Stable sorts, like LINQ's OrderBy.
        let frames = packets.enumerated()
            .sorted { $0.element.pts != $1.element.pts ? $0.element.pts < $1.element.pts : $0.offset < $1.offset }
            .map { VideoFrame(pts: $0.element.pts, dts: $0.element.dts) }
        let sortedKeyframes = keyframes.enumerated()
            .sorted { $0.element.pts != $1.element.pts ? $0.element.pts < $1.element.pts : $0.offset < $1.offset }
            .map(\.element)
        return (frames, sortedKeyframes)
    }

    /// Parses `key=value` lines from `-of default=nw=1`; the first value of a key wins.
    public static func parseKeyValues(_ output: String) -> [String: String] {
        var values: [String: String] = [:]
        for line in lines(output) {
            guard let eq = line.firstIndex(of: "="), eq != line.startIndex else { continue }
            let key = String(line[..<eq])
            if values[key] == nil { values[key] = String(line[line.index(after: eq)...]) }
        }
        return values
    }

    /// Parses a time printed with `-unit` ("12.345000 s"); nil for "N/A" or anything else.
    public static func parseSeconds(_ value: String) -> MediaTime? {
        let parts = value.trimmingCharacters(in: .whitespacesAndNewlines).split(separator: " ")
        guard parts.count == 2, parts[1] == "s", let seconds = Double(parts[0]), seconds.isFinite else { return nil }
        return .seconds(seconds)
    }

    /// Denominator of a time base such as "1/15360"; 0 if it can't be read.
    public static func parseTimeBaseDenominator(_ timeBase: String?) -> Int {
        guard let timeBase, let slash = timeBase.firstIndex(of: "/"), slash != timeBase.startIndex else { return 0 }
        return Int(timeBase[timeBase.index(after: slash)...]) ?? 0
    }

    /// A color tag, or nil when ffprobe reports it as unknown/unspecified.
    public static func knownColorValue(_ values: [String: String], _ key: String) -> String? {
        guard let value = values[key], !["unknown", "unspecified", "reserved", ""].contains(value) else { return nil }
        return value
    }

    static func lines(_ text: String) -> [String] {
        text.split(whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
    }
}
