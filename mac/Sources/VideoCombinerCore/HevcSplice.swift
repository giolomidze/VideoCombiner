import Foundation

/// Marks the first keyframe of a cut HEVC piece as a splice point. An open-GOP keyframe (CRA) continues the previous
/// frame numbering, so joining pieces out of order makes decoders output frames out of order. HEVC's broken-link-access
/// type (BLA) starts a new sequence. The piece's leading pictures are already gone, so the type is BLA_N_LP. Only the
/// 6-bit type in the NAL header changes; the file's size and layout stay the same.
public enum HevcSplice {
    private static let cra: UInt8 = 21
    private static let blaNoLeadingPictures: UInt8 = 18

    public struct LayoutError: Error, CustomStringConvertible {
        public var description: String { "Unexpected HEVC packet layout." }
    }

    /// Patches the packet at `position` of a file this app created.
    public static func markSplicePoint(path: String, position: UInt64, size: Int) throws {
        let handle = try FileHandle(forUpdating: URL(fileURLWithPath: path))
        defer { try? handle.close() }
        try handle.seek(toOffset: position)
        guard var packet = try handle.read(upToCount: size), packet.count == size else { throw LayoutError() }
        guard try patch(&packet) else { return }
        try handle.seek(toOffset: position)
        try handle.write(contentsOf: packet)
    }

    /// Changes CRA slices in a packet of 4-byte length-prefixed NAL units to BLA_N_LP. Returns whether any changed;
    /// throws if the packet isn't laid out as expected, rather than writing to the wrong place.
    public static func patch(_ packet: inout Data) throws -> Bool {
        var changed = false
        let base = packet.startIndex
        var i = 0
        while i < packet.count {
            guard packet.count - i >= 6 else { throw LayoutError() }
            let length = (0..<4).reduce(UInt32(0)) { $0 << 8 | UInt32(packet[base + i + $1]) }
            guard length >= 2, Int(length) <= packet.count - i - 4 else { throw LayoutError() }
            let header = packet[base + i + 4]
            if (header >> 1) & 0x3F == cra {
                packet[base + i + 4] = (header & 0x81) | (blaNoLeadingPictures << 1)
                changed = true
            }
            i += 4 + Int(length)
        }
        return changed
    }
}
