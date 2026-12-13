import Foundation
import Testing
@testable import VideoCombinerCore

/// Checks which source frame every output frame is. Sources are 6 s, 30 fps, a keyframe every second.
@Suite(.enabled(if: TestTools.available, "Needs ffmpeg: set VIDEOCOMBINER_FFMPEG_DIR or add mac/external"))
struct PreciseExportIntegrationTests {
    let scratch: Scratch
    let combiner: Combiner

    init() throws {
        scratch = try Scratch()
        combiner = Combiner(tools: TestTools.tools!)
    }

    func setUp(_ name: String, _ codec: String) async throws -> (String, SourceInfo) {
        let clip = try await makeClip(scratch, name, codec)
        return (clip, try await combiner.probe.sourceInfo(of: clip))
    }

    func near(_ t: MediaTime) -> MediaTime { F(Int((t.seconds * 30).rounded())) }

    func range(_ info: SourceInfo, _ start: MediaTime, _ end: MediaTime?) -> [Int] {
        info.frames.indices.filter { info.frames[$0].pts >= start && (end == nil || info.frames[$0].pts < end!) }
    }

    @Test(arguments: [("a.mp4", h264Timescale), ("a.MOV", hevcClosedTimescale), ("a.MOV", hevcOpen10)])
    func snapAnyOrderCopiesExactlyThePlannedFrames(name: String, codec: String) async throws {
        let (clip, info) = try await setUp(name, codec)
        let start1 = CutPlanner.resolveStart(info, .snap, F(100))
        let end1 = CutPlanner.resolveEnd(info, .snap, F(125))
        let start2 = CutPlanner.resolveStart(info, .snap, F(40))
        let end2 = CutPlanner.resolveEnd(info, .snap, F(55))
        #expect((near(start1), near(start2)) == (F(90), F(30))) // really cut, not moved back to 0

        // Forward, then backward, then the whole file: the order that breaks open-GOP frame numbering.
        let output = scratch.path("out." + (name as NSString).pathExtension)
        try await combiner.combine([
            ClipEntry(filePath: clip, start: start1, end: end1),
            ClipEntry(filePath: clip, start: start2, end: end2),
            ClipEntry(filePath: clip),
        ], output: output)

        let expected = range(info, start1, end1) + range(info, start2, end2) + Array(0..<180)
        let sourceHashes = try await hashes(clip)
        #expect(try await hashes(output) == expected.map { sourceHashes[$0] })
        #expect(try await decodeErrors(output) == "")
        try await expectTiming(output, frames: expected.count)
    }

    @Test(arguments: [
        ("a.mp4", h264Timescale, PreciseMethod.full), ("a.MOV", hevcClosedTimescale, .full), ("a.MOV", hevcOpen10, .full),
        ("a.mp4", h264Timescale, .fast), ("a.MOV", hevcClosedTimescale, .fast), ("a.MOV", hevcOpen10, .fast),
    ])
    func preciseKeepsExactlyTheChosenFrames(name: String, codec: String, method: PreciseMethod) async throws {
        let (clip, _) = try await setUp(name, codec)
        let output = scratch.path("out." + (name as NSString).pathExtension)
        let lengths = try await combiner.combine([
            ClipEntry(filePath: clip, start: F(72), end: F(135), mode: .precise), // head, copy, tail
            ClipEntry(filePath: clip, start: F(40), end: F(47), mode: .precise),  // inside one GOP
            ClipEntry(filePath: clip),
            ClipEntry(filePath: clip, end: F(95), mode: .precise),
        ], output: output, method: method)

        let expected = Array(72..<135) + Array(40..<47) + Array(0..<180) + Array(0..<95)
        #expect(abs(lengths[0].seconds - 63.0 / 30) < 1e-5)
        #expect(abs(lengths[1].seconds - 7.0 / 30) < 1e-5)
        try await expectShowsFrames(source: clip, output: output, expected: expected)
        #expect(try await decodeErrors(output) == "")
        try await expectTiming(output, frames: expected.count)
        if codec != h264Timescale {
            let tag = try await probeText(["-select_streams", "v:0", "-show_entries", "stream=codec_tag_string",
                                           "-of", "csv=p=0", output])
            #expect(tag == (method == .full ? "hvc1" : "hev1"))
        }
    }

    @Test(arguments: [PreciseMethod.full, .fast])
    func preciseRotatedClipStaysUpright(method: PreciseMethod) async throws {
        let (clip, _) = try await setUp("a.MOV", hevcOpen10)
        let rotated = scratch.path("rotated.MOV")
        try await ffmpeg(["-y", "-v", "error", "-display_rotation:v:0", "-90", "-i", clip, "-c", "copy",
                          "-tag:v", "hvc1", "-video_track_timescale", "600", rotated])
        let info = try await combiner.probe.sourceInfo(of: rotated)
        #expect(info.rotation == -90)

        let output = scratch.path("out.mov")
        try await combiner.combine([ClipEntry(filePath: rotated, start: F(72), end: F(100), mode: .precise)],
                                   output: output, method: method)

        let result = try await combiner.probe.sourceInfo(of: output)
        if method == .fast {
            #expect(result.rotation == -90)
        } else {
            #expect((result.width, result.height, result.rotation) == (info.height, info.width, 0))
        }
        try await expectShowsFrames(source: rotated, output: output, expected: Array(72..<100))
    }

    @Test func cancelledLeavesAnExistingOutputUntouched() async throws {
        let (clip, _) = try await setUp("a.mp4", h264Timescale)
        let output = scratch.path("existing.mp4")
        try "keep me".write(toFile: output, atomically: true, encoding: .utf8)

        let combiner = combiner
        let task = Task {
            try await combiner.combine([ClipEntry(filePath: clip, start: F(72), mode: .precise), ClipEntry(filePath: clip)],
                                       output: output)
        }
        try await Task.sleep(for: .milliseconds(300)) // mid-encode
        task.cancel()

        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(try String(contentsOfFile: output, encoding: .utf8) == "keep me")
        #expect(scratch.files.sorted() == ["a.mp4", "existing.mp4"]) // no partial file
    }

    @Test func outputOverASourceIsRefused() async throws {
        let (clip, _) = try await setUp("a.mp4", h264Timescale)
        await #expect(throws: Combiner.CombineError.self) {
            try await combiner.combine([ClipEntry(filePath: clip), ClipEntry(filePath: clip, start: F(30))],
                                       output: clip.uppercased())
        }
    }

    // MARK: Helpers

    func hashes(_ file: String) async throws -> [String] {
        let list = scratch.path("\(UUID().uuidString).md5")
        try await ffmpeg(["-y", "-v", "error", "-i", file, "-map", "0:v:0", "-fps_mode", "passthrough",
                          "-f", "framemd5", list])
        defer { try? FileManager.default.removeItem(atPath: list) }
        return try String(contentsOfFile: list, encoding: .utf8).split(separator: "\n")
            .filter { !$0.hasPrefix("#") }
            .map { $0.split(separator: ",").last!.trimmingCharacters(in: .whitespaces) }
    }

    /// Every output frame looks more like its expected source frame than like the ones next to it.
    func expectShowsFrames(source: String, output: String, expected: [Int]) async throws {
        let src = try await thumbnails(source)
        let out = try await thumbnails(output)
        try #require(out.count == expected.count)
        for (i, want) in expected.enumerated() {
            let best = (want - 2...want + 2).filter { $0 >= 0 && $0 < src.count }
                .min { difference(src[$0], out[i]) < difference(src[$1], out[i]) }
            #expect(best == want, "Output frame \(i) shows source frame \(best ?? -1), expected \(want).")
        }
    }

    func difference(_ a: [UInt8], _ b: [UInt8]) -> Int {
        zip(a, b).reduce(0) { $0 + abs(Int($1.0) - Int($1.1)) }
    }

    func thumbnails(_ file: String) async throws -> [[UInt8]] {
        let size = 160 * 160
        let raw = scratch.path("\(UUID().uuidString).raw")
        try await ffmpeg(["-y", "-v", "error", "-i", file, "-map", "0:v:0", "-fps_mode", "passthrough",
                          "-vf", "scale=160:160,format=gray", "-f", "rawvideo", raw])
        defer { try? FileManager.default.removeItem(atPath: raw) }
        let bytes = [UInt8](try Data(contentsOf: URL(fileURLWithPath: raw)))
        return stride(from: 0, to: bytes.count, by: size).map { Array(bytes[$0..<min($0 + size, bytes.count)]) }
    }

    /// Frames are evenly spaced (30 fps, within a couple of 1/600 s ticks) and audio has no gaps or overlaps.
    func expectTiming(_ file: String, frames: Int) async throws {
        func numbers(_ csv: String) -> [Double] {
            csv.split(whereSeparator: \.isNewline).compactMap {
                Double($0.trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: ",")))
            }
        }
        let video = numbers(try await probeText(["-select_streams", "v:0", "-show_entries", "frame=pts_time",
                                                 "-of", "csv=p=0", file]))
        #expect(video.count == frames)
        for i in video.indices.dropFirst() {
            let gap = video[i] - video[i - 1]
            #expect(gap > 0.025 && gap < 0.045, "Frame \(i) comes \(gap) s after the previous one.")
        }
        let audio = numbers(try await probeText(["-select_streams", "a:0", "-show_entries", "packet=pts_time",
                                                 "-of", "csv=p=0", file]))
        for i in audio.indices.dropFirst() {
            let gap = audio[i] - audio[i - 1]
            #expect(gap > 0 && gap < 0.07, "Audio packet \(i) comes \(gap) s after the previous one.")
        }
        if let lastAudio = audio.last, let lastVideo = video.last { #expect(abs(lastAudio - lastVideo) <= 0.15) }
    }
}
