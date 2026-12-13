import Foundation
@testable import VideoCombinerCore

func S(_ seconds: Double) -> MediaTime { .seconds(seconds) }
func F(_ frame: Int) -> MediaTime { .seconds(Double(frame) / 30) }

/// A 6 s, 30 fps clip with a keyframe every second. With B-frames, each keyframe is decoded 2 frames before it's shown.
func makeSource(bFrames: Bool = true, codec: String = "h264", profile: String = "High", path: String = "/v/clip.mp4",
                cleanKeyframe: ((Int) -> Bool)? = nil) -> SourceInfo {
    let delay = bFrames ? 2.0 / 30 : 0
    let frames = (0..<180).map { VideoFrame(pts: S(Double($0) / 30), dts: S(Double($0) / 30 - delay)) }
    let keyframes = (0..<6).map { Keyframe(pts: S(Double($0)), dts: S(Double($0) - delay), isClean: cleanKeyframe?($0) ?? true) }
    return SourceInfo(filePath: path, startTime: .zero, duration: S(6), videoCodec: codec, profile: profile,
                      pixelFormat: "yuv420p", hasBFrames: bFrames, frames: frames, keyframes: keyframes)
}

/// Open GOP like iPhone HEVC: the 3 frames shown before each keyframe (after the first) are stored after it.
func makeOpenGop(codec: String = "hevc") -> SourceInfo {
    var source = makeSource(codec: codec, profile: "Main", path: "/v/clip.mov")
    source.keyframes = source.keyframes.enumerated().map { i, k in
        guard i > 0 else { return k }
        var k = k
        k.isClean = false
        k.leadingStart = k.pts - S(3.0 / 30)
        k.trailingDts = k.pts - S(1.0 / 30)
        return k
    }
    return source
}

func entry(_ start: Double?, _ end: Double?, _ mode: CutMode = .snap, path: String = "/v/clip.mp4") -> ClipEntry {
    ClipEntry(filePath: path, start: start.map(S), end: end.map(S), mode: mode)
}

extension CutPiece {
    var copyPiece: CopyPiece? { if case .copy(let p) = self { p } else { nil } }
    var encodePiece: EncodePiece? { if case .encode(let p) = self { p } else { nil } }
}
