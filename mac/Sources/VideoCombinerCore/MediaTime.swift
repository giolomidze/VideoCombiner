import Foundation

/// A time on a media timeline, in 100 ns ticks (the Windows app's `TimeSpan` resolution). Integer ticks keep
/// equality exact: cut planning compares probed frame times with `==`.
public struct MediaTime: Comparable, Hashable, Sendable, CustomStringConvertible {
    public static let ticksPerSecond: Int64 = 10_000_000
    public static let zero = MediaTime(ticks: 0)

    public var ticks: Int64

    public init(ticks: Int64) {
        self.ticks = ticks
    }

    /// Rounded to the nearest tick.
    public static func seconds(_ seconds: Double) -> MediaTime {
        MediaTime(ticks: Int64((seconds * Double(ticksPerSecond)).rounded()))
    }

    public static func milliseconds(_ milliseconds: Double) -> MediaTime {
        .seconds(milliseconds / 1000)
    }

    public var seconds: Double { Double(ticks) / Double(Self.ticksPerSecond) }

    public var description: String { ConcatList.seconds(self) + " s" }

    public static func < (lhs: MediaTime, rhs: MediaTime) -> Bool { lhs.ticks < rhs.ticks }
    public static func + (lhs: MediaTime, rhs: MediaTime) -> MediaTime { MediaTime(ticks: lhs.ticks + rhs.ticks) }
    public static func - (lhs: MediaTime, rhs: MediaTime) -> MediaTime { MediaTime(ticks: lhs.ticks - rhs.ticks) }
    public static prefix func - (value: MediaTime) -> MediaTime { MediaTime(ticks: -value.ticks) }
    public static func += (lhs: inout MediaTime, rhs: MediaTime) { lhs = lhs + rhs }
    public static func * (lhs: MediaTime, rhs: Double) -> MediaTime { .seconds(lhs.seconds * rhs) }
    public static func / (lhs: MediaTime, rhs: MediaTime) -> Double { Double(lhs.ticks) / Double(rhs.ticks) }

    public func clamped(_ low: MediaTime, _ high: MediaTime) -> MediaTime { min(max(self, low), high) }
}
