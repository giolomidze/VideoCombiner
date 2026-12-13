import Foundation

/// One `file` entry of a concat list. `duration` is written for cut pieces: it overrides the duration used to place
/// the next file, so a piece that ends on a B-frame stream's keyframe DTS doesn't place the next piece early.
public struct ConcatItem: Hashable, Sendable {
    public var filePath: String
    public var inPoint: MediaTime?
    public var outPoint: MediaTime?
    public var duration: MediaTime?

    public init(filePath: String, inPoint: MediaTime? = nil, outPoint: MediaTime? = nil, duration: MediaTime? = nil) {
        self.filePath = filePath
        self.inPoint = inPoint
        self.outPoint = outPoint
        self.duration = duration
    }
}

/// Writes the concat demuxer's file list (ffmpeg-formats, "concat").
public enum ConcatList {
    public static func build(_ items: [ConcatItem]) -> String {
        var text = ""
        for item in items {
            text += "file \(quote(item.filePath))\n"
            if let inPoint = item.inPoint { text += "inpoint \(seconds(inPoint))\n" }
            if let outPoint = item.outPoint { text += "outpoint \(seconds(outPoint))\n" }
            if let duration = item.duration { text += "duration \(seconds(duration))\n" }
        }
        return text
    }

    public static func item(from piece: CopyPiece) -> ConcatItem {
        piece.isWholeFile
            ? ConcatItem(filePath: piece.filePath)
            : ConcatItem(filePath: piece.filePath, inPoint: piece.inPoint, outPoint: piece.outPoint, duration: piece.length)
    }

    /// Single-quotes a path. Inside quotes everything is literal; a quote itself can't be quoted, so it's closed,
    /// escaped and reopened: `'Crime d'\''Amour'` (ffmpeg-utils, "Quoting and escaping").
    public static func quote(_ value: String) -> String {
        "'" + value.replacingOccurrences(of: "'", with: #"'\''"#) + "'"
    }

    /// Seconds with 6 decimals (what ffprobe prints), rounded half away from zero, independent of locale.
    public static func seconds(_ time: MediaTime) -> String {
        let magnitude = time.ticks.magnitude
        let micro = (magnitude + 5) / 10
        let sign = time.ticks < 0 && micro > 0 ? "-" : ""
        let fraction = String(micro % 1_000_000)
        return "\(sign)\(micro / 1_000_000)." + String(repeating: "0", count: 6 - fraction.count) + fraction
    }
}
