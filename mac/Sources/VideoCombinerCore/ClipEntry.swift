import Foundation

/// How a clip's cut points are made.
public enum CutMode: String, Sendable, CaseIterable {
    /// Lossless: cut points sit on keyframes (start moves back, end moves forward).
    case snap
    /// Frame-accurate: the frames between a cut point and the nearest keyframe are re-encoded.
    case precise
}

/// One entry in the clip list: a source file, optionally trimmed. Splitting a clip makes two entries for the same
/// file. `start` (inclusive) and `end` (exclusive) are on the file's own timeline; nil means the file's start or end.
public struct ClipEntry: Identifiable, Hashable, Sendable {
    public let id: UUID
    public let filePath: String
    public var start: MediaTime?
    public var end: MediaTime?
    public var mode: CutMode

    public init(filePath: String, start: MediaTime? = nil, end: MediaTime? = nil, mode: CutMode = .snap,
                id: UUID = UUID()) {
        self.id = id
        self.filePath = filePath
        self.start = start
        self.end = end
        self.mode = mode
    }

    public var name: String { (filePath as NSString).lastPathComponent }

    public var isTrimmed: Bool { start != nil || end != nil }

    /// The cut range, e.g. "00:01.000 – end (precise)", or nil when untrimmed.
    public var rangeText: String? {
        guard isTrimmed else { return nil }
        let format = { (time: MediaTime?, fallback: String) in time.map(TimeFormat.precise) ?? fallback }
        return "\(format(start, "start")) – \(format(end, "end"))" + (mode == .precise ? "  (precise)" : "")
    }

    /// A new entry (new identity) for the same file and mode.
    public func cloned(start: MediaTime?, end: MediaTime?) -> ClipEntry {
        ClipEntry(filePath: filePath, start: start, end: end, mode: mode)
    }
}
