import Foundation

/// A piece of the output, in order.
public enum CutPiece: Hashable, Sendable {
    /// Stream-copied. `inPoint` is a keyframe's presentation time; `outPoint` is a decoding time, because the concat
    /// `outpoint` is exclusive on decoding timestamps (ffmpeg-formats, concat). Nil means the file's start or end.
    case copy(CopyPiece)
    /// Re-encoded: the frames displayed in [start, start + length).
    case encode(EncodePiece)

    public var length: MediaTime {
        switch self {
        case .copy(let piece): piece.length
        case .encode(let piece): piece.length
        }
    }

    public var isEncode: Bool {
        if case .encode = self { return true }
        return false
    }
}

public struct CopyPiece: Hashable, Sendable {
    public var filePath: String
    public var inPoint: MediaTime?
    public var outPoint: MediaTime?
    public var length: MediaTime

    public init(filePath: String, inPoint: MediaTime?, outPoint: MediaTime?, length: MediaTime) {
        self.filePath = filePath
        self.inPoint = inPoint
        self.outPoint = outPoint
        self.length = length
    }

    public var isWholeFile: Bool { inPoint == nil && outPoint == nil }
}

public struct EncodePiece: Hashable, Sendable {
    public var filePath: String
    public var start: MediaTime
    public var length: MediaTime

    public init(filePath: String, start: MediaTime, length: MediaTime) {
        self.filePath = filePath
        self.start = start
        self.length = length
    }
}

/// Cut-point rules (verified against FFmpeg by the Windows app's tests, and ported unchanged):
/// - A lossless start must be a *clean* keyframe (see `Keyframe.isClean`).
/// - A lossless end is exact on any frame when the video has no B-frames. With B-frames a mid-GOP decoding-time cut
///   keeps or drops reordered frames, so the end must be at a keyframe (the outpoint is that keyframe's DTS).
/// - Precise cuts re-encode only the frames between the cut and the nearest usable keyframe.
public enum CutPlanner {
    /// Presentation time of the frame shown at `time`.
    public static func frame(at time: MediaTime, in source: SourceInfo) -> MediaTime {
        let frames = source.frames
        guard !frames.isEmpty else { return time }
        return frames[max(lastIndex(atOrBefore: time, in: frames), 0)].pts
    }

    /// Number (in display order) of the frame shown at `time`.
    public static func frameIndex(at time: MediaTime, in source: SourceInfo) -> Int {
        max(lastIndex(atOrBefore: time, in: source.frames), 0)
    }

    /// Presentation time of the frame after the one shown at `time`, or the file's end.
    public static func frame(after time: MediaTime, in source: SourceInfo) -> MediaTime {
        let i = lastIndex(atOrBefore: time, in: source.frames)
        return i + 1 < source.frames.count ? source.frames[i + 1].pts : source.end
    }

    /// Lossless start: the last clean keyframe at or before `time`.
    public static func snapStart(_ source: SourceInfo, _ time: MediaTime) -> MediaTime {
        var best: Keyframe?
        for k in source.keyframes {
            if k.pts > time { break }
            if source.canStart(at: k) { best = k }
        }
        return best?.pts ?? source.keyframes.first?.pts ?? source.startTime
    }

    /// Lossless end (exclusive) for a requested end: exact without B-frames, otherwise the first keyframe at or after
    /// it. Nil means "to the end of the file".
    public static func snapEnd(_ source: SourceInfo, _ end: MediaTime) -> MediaTime? {
        if end >= source.end { return nil }
        if !source.hasBFrames { return end }
        for k in source.keyframes {
            guard k.dts != nil else { continue }
            if k.isClean {
                if k.pts >= end { return k.pts }
                continue
            }
            // Open GOP: the frames before the keyframe are stored after it, so keep up to and including the keyframe.
            let next = frame(after: k.pts, in: source)
            if next >= end { return k.trailingDts == nil ? nil : next }
        }
        return nil
    }

    /// The 1 ms tolerance stops a playhead parked on a keyframe from returning that same keyframe.
    static let stepTolerance = MediaTime.milliseconds(1)

    public static func previousKeyframe(_ source: SourceInfo, _ time: MediaTime) -> MediaTime? {
        source.keyframes.last { $0.pts < time - stepTolerance }?.pts
    }

    public static func nextKeyframe(_ source: SourceInfo, _ time: MediaTime) -> MediaTime? {
        source.keyframes.first { $0.pts > time + stepTolerance }?.pts
    }

    /// Whether this entry will use re-encoding (Precise requested and supported).
    public static func usesPrecise(_ entry: ClipEntry, _ source: SourceInfo) -> Bool {
        entry.mode == .precise && source.preciseUnavailableReason == nil
    }

    /// The start an entry gets when its cut point is set at `time`.
    public static func resolveStart(_ source: SourceInfo, _ mode: CutMode, _ time: MediaTime) -> MediaTime {
        mode == .precise && source.preciseUnavailableReason == nil
            ? frame(at: time, in: source)
            : snapStart(source, time)
    }

    /// The end (exclusive) an entry gets when its end is set at `time`: the frame shown at that time is the last one
    /// kept. Nil means the end of the file.
    public static func resolveEnd(_ source: SourceInfo, _ mode: CutMode, _ time: MediaTime) -> MediaTime? {
        let end = frame(after: time, in: source)
        if end >= source.end { return nil }
        return mode == .precise && source.preciseUnavailableReason == nil ? end : snapEnd(source, end)
    }

    /// Display length of an entry once planned.
    public static func length(_ entry: ClipEntry, _ source: SourceInfo) -> MediaTime {
        (entry.end ?? source.end) - (entry.start ?? source.startTime)
    }

    /// Splits the entry into the pieces that produce it.
    public static func plan(_ entry: ClipEntry, _ source: SourceInfo) -> [CutPiece] {
        let path = source.filePath
        guard entry.isTrimmed else {
            return [.copy(CopyPiece(filePath: path, inPoint: nil, outPoint: nil, length: source.duration))]
        }

        let start = entry.start
        let end: MediaTime? = if let e = entry.end, e < source.end { e } else { nil }
        let from = start ?? source.startTime
        let to = end ?? source.end

        if !usesPrecise(entry, source) {
            // Defensive: values set in Snap mode are already snapped; snapping again is a no-op.
            let snappedStart = start.map { snapStart(source, $0) }
            let snappedEnd = end.flatMap { snapEnd(source, $0) }
            return [.copy(copy(source, snappedStart, snappedEnd))]
        }

        let needsHead = start.map { st in !source.keyframes.contains { $0.pts == st && source.canStart(at: $0) } } ?? false
        let needsTail = end.map { en in source.hasBFrames && losslessEndDts(source, en) == nil } ?? false

        // The copied middle starts at the first clean keyframe after a re-encoded head, and ends at the last keyframe
        // (before its leading pictures) before a re-encoded tail.
        let copyStart: MediaTime? = needsHead
            ? source.keyframes.first { source.canStart(at: $0) && $0.pts > from }?.pts
            : start
        let copyEnd: MediaTime? = needsTail
            ? (source.keyframes.last { $0.pts <= to && $0.dts != nil }.map { $0.leadingStart ?? $0.pts } ?? from)
            : end

        // No usable keyframe between the cut points: re-encode the whole range.
        let whole = [CutPiece.encode(EncodePiece(filePath: path, start: from, length: to - from))]
        if needsHead, copyStart == nil || (copyEnd ?? source.end) <= copyStart! { return whole }
        if needsTail, copyEnd! <= (copyStart ?? source.startTime) { return whole }

        var pieces: [CutPiece] = []
        if needsHead { pieces.append(.encode(EncodePiece(filePath: path, start: from, length: copyStart! - from))) }
        pieces.append(.copy(copy(source, copyStart, copyEnd)))
        if needsTail { pieces.append(.encode(EncodePiece(filePath: path, start: copyEnd!, length: to - copyEnd!))) }
        return pieces
    }

    private static func copy(_ source: SourceInfo, _ start: MediaTime?, _ end: MediaTime?) -> CopyPiece {
        let length = (end ?? source.end) - (start ?? source.startTime)
        return CopyPiece(filePath: source.filePath, inPoint: start, outPoint: end.map { decodingTime(source, $0) },
                         length: length)
    }

    /// The decoding time to use as the outpoint for an end at presentation time `pts`: the packet's own DTS, exactly
    /// as probed (a recomputed value can land just after it, e.g. MKV's millisecond DTS).
    private static func decodingTime(_ source: SourceInfo, _ pts: MediaTime) -> MediaTime {
        if let boundary = losslessEndDts(source, pts) { return boundary }
        if let dts = source.frames.first(where: { $0.pts == pts && $0.dts != nil })?.dts { return dts }
        return pts
    }

    /// The decoding time at which everything shown before `end` has been read and nothing after it, when that's a
    /// lossless boundary: a closed GOP's keyframe, or around an open GOP's keyframe, either before its leading
    /// pictures or right after the keyframe itself.
    private static func losslessEndDts(_ source: SourceInfo, _ end: MediaTime) -> MediaTime? {
        for k in source.keyframes {
            if k.isClean ? k.pts == end : k.leadingStart == end { return k.dts }
            if !k.isClean, k.trailingDts != nil, frame(after: k.pts, in: source) == end { return k.trailingDts }
        }
        return nil
    }

    private static func lastIndex(atOrBefore time: MediaTime, in frames: [VideoFrame]) -> Int {
        var lo = 0, hi = frames.count - 1, result = -1
        while lo <= hi {
            let mid = (lo + hi) / 2
            if frames[mid].pts <= time {
                result = mid
                lo = mid + 1
            } else {
                hi = mid - 1
            }
        }
        return result
    }
}
