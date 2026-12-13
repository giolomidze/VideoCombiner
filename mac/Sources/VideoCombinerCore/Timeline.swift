import Foundation

/// One list entry's place in the timeline: source range [from, to) shown at [start, end).
public struct TimelinePiece: Sendable {
    public var entry: ClipEntry
    public var source: SourceInfo
    public var from: MediaTime
    public var to: MediaTime
    public var start: MediaTime

    public var length: MediaTime { to - from }
    public var end: MediaTime { start + length }

    /// Source time for a timeline time inside this piece.
    public func toSource(_ time: MediaTime) -> MediaTime { from + (time - start) }

    public func toTimeline(_ sourceTime: MediaTime) -> MediaTime { start + (sourceTime - from) }
}

/// The clip list laid end to end, exactly as Combine will join it (each piece's length is `CutPlanner.length`).
/// Maps between timeline time (the playhead) and each piece's source time, and steps between real frames, so the
/// playhead always sits on a frame that exists. (The Windows app's `Sequence`.)
public struct Timeline: Sendable {
    public let pieces: [TimelinePiece]

    public init(pieces: [TimelinePiece]) {
        self.pieces = pieces
    }

    public var length: MediaTime { pieces.last?.end ?? .zero }

    public static func build(_ entries: [(ClipEntry, SourceInfo)]) -> Timeline {
        var pieces: [TimelinePiece] = []
        var start = MediaTime.zero
        for (entry, source) in entries {
            let piece = TimelinePiece(entry: entry, source: source, from: entry.start ?? source.startTime,
                                      to: entry.end ?? source.end, start: start)
            pieces.append(piece)
            start = piece.end
        }
        return Timeline(pieces: pieces)
    }

    /// The piece showing at `time`: a time on a boundary belongs to the piece that starts there, and the very end
    /// belongs to the last piece. -1 when empty.
    public func index(at time: MediaTime) -> Int {
        guard !pieces.isEmpty else { return -1 }
        return pieces.firstIndex { time < $0.end } ?? pieces.count - 1
    }

    /// The timeline time of the frame shown at `time`. At the very end, the last piece's last frame.
    public func snapToFrame(_ time: MediaTime) -> MediaTime {
        let i = index(at: time)
        guard i >= 0 else { return .zero }
        let piece = pieces[i]
        let source = piece.toSource(time).clamped(piece.from, Self.lastFrame(before: piece.to, in: piece))
        return piece.toTimeline(max(CutPlanner.frame(at: source, in: piece.source), piece.from))
    }

    /// The next frame after the one shown at `time`, crossing into the next piece.
    public func nextFrame(_ time: MediaTime) -> MediaTime {
        let current = snapToFrame(time)
        let i = index(at: current)
        guard i >= 0 else { return .zero }
        let piece = pieces[i]
        let next = CutPlanner.frame(after: piece.toSource(current), in: piece.source)
        if next < piece.to { return piece.toTimeline(next) }
        return i + 1 < pieces.count ? pieces[i + 1].start : current
    }

    /// The frame before the one shown at `time`, crossing into the previous piece.
    public func previousFrame(_ time: MediaTime) -> MediaTime {
        let current = snapToFrame(time)
        let i = index(at: current)
        guard i >= 0 else { return .zero }
        let piece = pieces[i]
        let source = piece.toSource(current)
        if source > piece.from {
            let previous = CutPlanner.frame(at: source - MediaTime(ticks: 1), in: piece.source)
            return piece.toTimeline(max(previous, piece.from))
        }
        guard i > 0 else { return current }
        let before = pieces[i - 1]
        return before.toTimeline(Self.lastFrame(before: before.to, in: before))
    }

    /// Keyframes inside the kept ranges, as timeline times (lossless cut points).
    public func keyframeTimes() -> [MediaTime] {
        pieces.flatMap { piece in
            piece.source.keyframes
                .filter { $0.pts >= piece.from && $0.pts < piece.to }
                .map { piece.toTimeline($0.pts) }
        }
    }

    public func nextKeyframe(_ time: MediaTime) -> MediaTime? {
        keyframeTimes().first { $0 > time + CutPlanner.stepTolerance }
    }

    public func previousKeyframe(_ time: MediaTime) -> MediaTime? {
        keyframeTimes().last { $0 < time - CutPlanner.stepTolerance }
    }

    private static func lastFrame(before end: MediaTime, in piece: TimelinePiece) -> MediaTime {
        CutPlanner.frame(at: end - MediaTime(ticks: 1), in: piece.source)
    }
}
