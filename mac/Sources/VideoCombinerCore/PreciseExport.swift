import Foundation

/// How frame-accurate cuts are exported.
public enum PreciseMethod: String, Sendable, CaseIterable {
    /// Re-encode everything into one uniform stream (the concat filter).
    case full
    /// Re-encode only the frames between a cut and the nearest keyframe and copy the rest. Decoder settings then
    /// change inside the stream, which not every player supports.
    case fast
}

/// One kept range of a source, [from, to) on the file's own timeline.
public struct ExportRange: Sendable {
    public var source: SourceInfo
    public var from: MediaTime
    public var to: MediaTime

    public init(source: SourceInfo, from: MediaTime, to: MediaTime) {
        self.source = source
        self.from = from
        self.to = to
    }
}

/// FFmpeg arguments for precise exports. Pure, so they can be tested.
public enum PreciseExport {
    /// Boundaries are moved this far before a frame's timestamp, so rounding can't move them past it (frames are at
    /// least ~8 ms apart).
    private static let margin = MediaTime.milliseconds(3)

    private static func s(_ time: MediaTime) -> String { ConcatList.seconds(time) }

    /// Re-encodes all ranges into one file. `trim` keeps frames from `start` up to, not including, `end`; each
    /// segment is reset to 0, as the concat filter requires.
    public static func fullArguments(_ ranges: [ExportRange], output: String) -> [String] {
        let first = ranges[0].source
        let audioTracks = ranges.map(\.source.audioTrackCount).min() ?? 0
        var args = ["-y", "-loglevel", "error", "-progress", "pipe:1", "-copyts"]
        var graph = ""
        var labels = ""

        for (i, range) in ranges.enumerated() {
            args += ["-seek_timestamp", "1", "-ss", s(keyframe(before: range.from, in: range.source)), "-i",
                     range.source.filePath]
            graph += "[\(i):v:0]\(trim(range.from, range.to)),setpts=PTS-STARTPTS[v\(i)];"
            labels += "[v\(i)]"
            for a in 0..<audioTracks {
                graph += "[\(i):a:\(a)]atrim=start=\(s(range.from)):end=\(s(range.to)),asetpts=PTS-STARTPTS[a\(i)_\(a)];"
                labels += "[a\(i)_\(a)]"
            }
        }

        graph += "\(labels)concat=n=\(ranges.count):v=1:a=\(audioTracks)[v]"
        for a in 0..<audioTracks { graph += "[a\(a)]" }
        args += ["-filter_complex", graph, "-map", "[v]"]
        for a in 0..<audioTracks { args += ["-map", "[a\(a)]"] }

        args += ["-fps_mode", "passthrough"]
        args += videoEncoder(first, inBandHeaders: false, crf: 18)
        if audioTracks > 0 { args += ["-c:a", "aac", "-b:a", "192k"] }
        if isIsoBmff(output) {
            if first.videoCodec == "hevc" { args += ["-tag:v", "hvc1"] } // Apple: hvc1 rather than hev1
            if first.timeBaseDenominator > 0 { args += ["-video_track_timescale", String(first.timeBaseDenominator)] }
        }
        if (output as NSString).pathExtension.lowercased() == "mov" {
            args += ["-map_metadata", "0", "-movflags", "use_metadata_tags"]
        }
        args.append(output)
        return args
    }

    /// Re-encodes the frames displayed in [from, to) so they can be joined with copied pieces. Audio is copied, and
    /// everything is shifted to start at 0.
    public static func encodePieceArguments(_ source: SourceInfo, from: MediaTime, to: MediaTime,
                                            output: String) -> [String] {
        var args = [
            "-y", "-v", "error", "-noautorotate", "-copyts",
            "-seek_timestamp", "1", "-ss", s(keyframe(before: from, in: source)), "-i", source.filePath,
            "-filter_complex", "[0:v:0]\(trim(from, to))[v]",
            "-map", "[v]", "-map", "0:a?", "-fps_mode", "passthrough",
        ]
        args += videoEncoder(source, inBandHeaders: true, crf: 14)
        args += ["-c:a", "copy"]
        if source.audioTrackCount > 0 {
            args += ["-bsf:a", "noise=drop='lt(pts*tb\\,\(s(from)))+gte(pts*tb\\,\(s(to)))'"]
        }
        args += pieceOutput(source, from: from, output: output)
        return args
    }

    /// Copies [piece.inPoint, …) without re-encoding by dropping packets on their timestamps (the `noise` filter's
    /// `drop` expression). Video before the start includes an open GOP's leading pictures, which can't be decoded
    /// without the previous GOP. The concat demuxer's own in/out points aren't used: on iPhone files they seek one
    /// keyframe early, and printed times are rounded past 1/600 s ticks.
    public static func copyPieceArguments(_ source: SourceInfo, piece: CopyPiece, output: String) -> [String] {
        let half = MediaTime(ticks: 8000) // 0.8 ms: less than the gap between any two packets
        let from = piece.inPoint ?? source.startTime
        let to = from + piece.length
        let seek = max(from - .seconds(1), source.startTime)

        var video: [String] = []
        var audio: [String] = []
        if piece.inPoint != nil {
            video.append("lt(pts*tb\\,\(s(from - half)))")
            audio.append("lt(pts*tb\\,\(s(from - half)))")
        }

        var args = ["-y", "-v", "error", "-copyts", "-seek_timestamp", "1", "-ss", s(seek)]
        if let outDts = piece.outPoint {
            video.append("gte(dts*tb\\,\(s(outDts - half)))")
            audio.append("gte(pts*tb\\,\(s(to)))")
            args += ["-to", s(to + .seconds(1))] // stop reading soon after
        }
        args += ["-i", source.filePath, "-map", "0:v:0", "-map", "0:a?", "-c", "copy"]
        if !video.isEmpty { args += ["-bsf:v", "noise=drop='\(video.joined(separator: "+"))'"] }
        if !audio.isEmpty && source.audioTrackCount > 0 {
            args += ["-bsf:a", "noise=drop='\(audio.joined(separator: "+"))'"]
        }
        args += pieceOutput(source, from: from, output: output)
        return args
    }

    /// Remuxes a piece to MPEG-TS, which carries decoder settings inside the stream. Audio before 0 (AAC's encoder
    /// delay, hidden by MP4's edit list) is dropped, because concat would otherwise line the piece up on it.
    public static func toTransportStreamArguments(input: String, hasAudio: Bool, output: String) -> [String] {
        var args = ["-y", "-v", "error", "-i", input, "-map", "0:v:0", "-map", "0:a?", "-c", "copy"]
        if hasAudio { args += ["-bsf:a", #"noise=drop='lt(pts*tb\,-0.001)'"#] }
        args += ["-f", "mpegts", "-muxdelay", "0", "-muxpreload", "0", output]
        return args
    }

    public static func isIsoBmff(_ path: String) -> Bool {
        ["mp4", "mov", "m4v"].contains((path as NSString).pathExtension.lowercased())
    }

    private static func pieceOutput(_ source: SourceInfo, from: MediaTime, output: String) -> [String] {
        var args = ["-output_ts_offset", s(-from), "-avoid_negative_ts", "disabled"]
        if isIsoBmff(output) {
            if source.videoCodec == "hevc" { args += ["-tag:v", "hvc1"] }
            if source.timeBaseDenominator > 0 { args += ["-video_track_timescale", String(source.timeBaseDenominator)] }
        }
        args.append(output)
        return args
    }

    private static func videoEncoder(_ source: SourceInfo, inBandHeaders: Bool, crf: Int) -> [String] {
        var args: [String]
        if source.videoCodec == "hevc" {
            let x265 = "log-level=error:open-gop=0" + (inBandHeaders ? ":repeat-headers=1" : "")
            // Dolby Vision metadata only survives in part, so it's left out rather than half-written.
            args = ["-c:v", "libx265", "-preset", "fast", "-crf", String(crf), "-x265-params", x265, "-dolbyvision", "0"]
        } else {
            args = ["-c:v", "libx264", "-preset", "medium", "-crf", String(crf)]
            if let profile = source.x264Profile { args += ["-profile:v", profile] }
        }
        args += ["-pix_fmt", source.pixelFormat ?? "yuv420p"]
        if let space = source.colorSpace { args += ["-colorspace", space] }
        if let transfer = source.colorTransfer { args += ["-color_trc", transfer] }
        if let primaries = source.colorPrimaries { args += ["-color_primaries", primaries] }
        return args
    }

    private static func trim(_ from: MediaTime, _ to: MediaTime) -> String {
        "trim=start=\(s(from - margin)):end=\(s(to - margin))"
    }

    /// Two keyframes back: an open GOP's first frames need the GOP before it.
    private static func keyframe(before time: MediaTime, in source: SourceInfo) -> MediaTime {
        let before = source.keyframes.filter { $0.pts <= time }.map(\.pts)
        switch before.count {
        case 0: return source.startTime
        case 1: return before[0]
        default: return before[before.count - 2]
        }
    }
}
