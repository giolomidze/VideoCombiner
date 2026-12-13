import Foundation
import Testing
@testable import VideoCombinerCore

/// FFmpeg for integration tests: `VIDEOCOMBINER_FFMPEG_DIR` (a folder with ffmpeg and ffprobe), else the bundled
/// copies in mac/external. Tests that need it are skipped when neither exists.
enum TestTools {
    static let tools: FFmpegTools? = {
        var candidates: [URL] = []
        if let dir = ProcessInfo.processInfo.environment["VIDEOCOMBINER_FFMPEG_DIR"] {
            candidates.append(URL(fileURLWithPath: dir))
        }
        // mac/Tests/VideoCombinerCoreTests/<this file> → mac/external
        candidates.append(URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("external"))
        return candidates.map { FFmpegTools(directory: $0) }.first {
            FileManager.default.isExecutableFile(atPath: $0.ffmpeg.path)
                && FileManager.default.isExecutableFile(atPath: $0.ffprobe.path)
        }
    }()

    static var available: Bool { tools != nil }
}

/// A temporary folder per test.
final class Scratch {
    let url: URL

    init() throws {
        url = FileManager.default.temporaryDirectory.appendingPathComponent("videocombiner-tests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
    }

    deinit { try? FileManager.default.removeItem(at: url) }

    func path(_ name: String) -> String { url.appendingPathComponent(name).path }

    var files: [String] { (try? FileManager.default.contentsOfDirectory(atPath: url.path)) ?? [] }
}

struct ToolFailure: Error, CustomStringConvertible {
    var description: String
}

@discardableResult
func ffmpeg(_ args: [String], expectSuccess: Bool = true) async throws -> ProcessRunner.Result {
    let result = try await ProcessRunner.run(TestTools.tools!.ffmpeg, args)
    if expectSuccess && result.status != 0 { throw ToolFailure(description: "ffmpeg failed: \(result.stderr)") }
    return result
}

func ffprobe(_ args: [String]) async throws -> ProcessRunner.Result {
    try await ProcessRunner.run(TestTools.tools!.ffprobe, args)
}

/// Splits a space-separated argument string (none of these contain quoted spaces).
func words(_ text: String) -> [String] { text.split(separator: " ").map(String.init) }

/// A 6 s, 30 fps clip (keyframe every second when the codec args say so) with a sine audio track.
func makeClip(_ scratch: Scratch, _ name: String, _ codecArgs: String) async throws -> String {
    let path = scratch.path(name)
    try await ffmpeg(["-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=duration=6:size=320x180:rate=30",
                      "-f", "lavfi", "-i", "sine=duration=6"] + words(codecArgs) + ["-c:a", "aac", path])
    return path
}

func countVideoFrames(_ file: String) async throws -> Int {
    let result = try await ffprobe(["-v", "error", "-count_frames", "-select_streams", "v:0",
                                    "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", file])
    return Int(result.stdout.trimmingCharacters(in: .whitespacesAndNewlines)) ?? -1
}

/// Decodes the first video and audio streams and returns the decoders' error output (empty when clean).
func decodeErrors(_ file: String) async throws -> String {
    var errors = ""
    for stream in ["v:0", "a:0"] {
        errors += try await ffprobe(["-v", "error", "-count_frames", "-select_streams", stream,
                                     "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", file]).stderr
    }
    return errors.trimmingCharacters(in: .whitespacesAndNewlines)
}

func probeText(_ args: [String]) async throws -> String {
    try await ffprobe(["-v", "error"] + args).stdout.trimmingCharacters(in: .whitespacesAndNewlines)
}

let x264 = "-c:v libx264 -g 30 -keyint_min 30 -sc_threshold 0 -pix_fmt yuv420p"
let x265Closed = "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=0 -tag:v hvc1 -pix_fmt yuv420p"
let x265Open = "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0 -tag:v hvc1 -pix_fmt yuv420p"
let h264Timescale = x264 + " -video_track_timescale 600"
let hevcClosedTimescale = x265Closed + " -video_track_timescale 600"
/// Like iPhone footage: 10-bit, open GOP, HLG, 1/600 s time base.
let hevcOpen10 = "-c:v libx265 -x265-params log-level=error:keyint=30:min-keyint=30:scenecut=0:open-gop=1 -tag:v hvc1 -pix_fmt yuv420p10le -color_primaries bt2020 -color_trc arib-std-b67 -colorspace bt2020nc -video_track_timescale 600"
