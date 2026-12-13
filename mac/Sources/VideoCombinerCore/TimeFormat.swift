import Foundation

/// Time formatting and timeline placement.
public enum TimeFormat {
    /// `short(_:)` with milliseconds, e.g. "01:05.250". Rounded to the nearest millisecond: frame times like
    /// 7.4666… s read 07.467, as FFmpeg prints them.
    public static func precise(_ time: MediaTime) -> String {
        let ms = Int64((max(time, .zero).seconds * 1000).rounded(.toNearestOrAwayFromZero))
        return short(.milliseconds(Double(ms))) + String(format: ".%03lld", ms % 1000)
    }

    public static func short(_ time: MediaTime) -> String {
        let total = Int(max(time, .zero).seconds)
        let (hours, minutes, seconds) = (total / 3600, total / 60 % 60, total % 60)
        return hours >= 1
            ? String(format: "%d:%02d:%02d", hours, minutes, seconds)
            : String(format: "%02d:%02d", minutes, seconds)
    }

    /// Horizontal placement of [start, start + length) on a track of `width` points showing [0, scale].
    /// Parts beyond the scale are clipped.
    public static func place(start: MediaTime, length: MediaTime, scale: MediaTime,
                             width: Double) -> (x: Double, width: Double) {
        guard scale > .zero, width > 0 else { return (0, 0) }
        let x = { (t: MediaTime) in min(max(t / scale, 0), 1) * width }
        let left = x(start)
        return (left, x(start + length) - left)
    }
}
