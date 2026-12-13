import Foundation
import Testing
@testable import VideoCombinerCore

@Suite(.enabled(if: TestTools.available, "Needs ffmpeg: set VIDEOCOMBINER_FFMPEG_DIR or add mac/external"))
struct CombinerIntegrationTests {
    let scratch: Scratch
    let combiner: Combiner

    init() throws {
        scratch = try Scratch()
        combiner = Combiner(tools: TestTools.tools!)
    }

    /// A 1 s, 10 fps clip.
    func generate(_ path: String, _ extra: [String] = []) async throws {
        try await ffmpeg(["-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=1:size=160x120:rate=10"]
            + extra + ["-pix_fmt", "yuv420p", path])
    }

    @Test func twoClipsProduceOutputAndReportCompletion() async throws {
        let (a, b) = (scratch.path("a.mp4"), scratch.path("b.mp4"))
        try await generate(a)
        try await generate(b)
        let output = scratch.path("combined.mp4")
        let progress = Locked<[Double]>([])

        try await combiner.combine(files: [a, b], output: output) { p in progress.withLock { $0.append(p) } }

        let size = try FileManager.default.attributesOfItem(atPath: output)[.size] as? Int ?? 0
        #expect(size > 0)
        #expect(progress.withLock { $0.last } == 100)
    }

    @Test func movClipsToMovKeepTracksTimecodeAndMetadata() async throws {
        // Clips shaped like camera footage: two audio tracks, a timecode track and Apple metadata.
        let extras = words("-f lavfi -i sine=duration=1 -f lavfi -i sine=duration=1:frequency=880 -map 0 -map 1 -map 2 "
            + "-shortest -timecode 01:00:00:00 -movflags use_metadata_tags -metadata com.apple.quicktime.make=Apple "
            + "-metadata creation_time=2026-11-01T10:00:00Z")
        let (a, b) = (scratch.path("a.MOV"), scratch.path("b.MOV"))
        try await generate(a, extras)
        try await generate(b, extras)
        let output = scratch.path("combined.mov")

        try await combiner.combine(files: [a, b], output: output)

        let listing = try await ffmpeg(["-hide_banner", "-i", output], expectSuccess: false).stderr
        #expect(listing.components(separatedBy: "Audio:").count - 1 == 2)
        #expect(listing.contains("tmcd"))
        #expect(listing.contains("timecode        : 01:00:00"))
        #expect(listing.contains("com.apple.quicktime.make: Apple"))
        #expect(listing.contains("creation_time   : 2026-11-01T10:00:00"))
    }

    @Test func cancelledThrowsAndLeavesNoOutput() async throws {
        let (a, b) = (scratch.path("a.mp4"), scratch.path("b.mp4"))
        try await generate(a)
        try await generate(b)
        let output = scratch.path("combined.mp4")
        let combiner = combiner
        let task = Task { try await combiner.combine(files: [a, b], output: output) }
        task.cancel()

        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(!FileManager.default.fileExists(atPath: output))
    }

    @Test func clipDurationsReadMp4AndMovAndZeroForUnreadable() async throws {
        let (mp4, mov) = (scratch.path("a.mp4"), scratch.path("b.MOV"))
        try await generate(mp4)
        try await generate(mov)

        let durations = try await combiner.clipDurations([mp4, mov, scratch.path("missing.mp4")])

        #expect(durations.map { ($0.seconds * 1000).rounded() } == [1000, 1000, 0])
    }

    @Test func clipDurationsSumMatchesCombinedOutput() async throws {
        let clips = ["a.MOV", "b.MOV", "c.MOV"].map(scratch.path)
        for clip in clips { try await generate(clip) }
        let output = scratch.path("combined.mov")

        let durations = try await combiner.clipDurations(clips)
        try await combiner.combine(files: clips, output: output)
        let combined = try await combiner.clipDurations([output])[0]

        #expect(abs(durations.reduce(.zero, +).seconds - combined.seconds) < 0.01)
    }

    @Test func missingFfmpegIsReported() async throws {
        let missing = Combiner(tools: FFmpegTools(directory: scratch.url.appendingPathComponent("nowhere")))
        await #expect(throws: FFmpegTools.MissingToolError.self) {
            try await missing.combine(files: ["a.mp4", "b.mp4"], output: scratch.path("out.mp4"))
        }
    }

    // MARK: Cutting

    @Test func sourceInfoReadsKeyframesAndBFrames() async throws {
        let clip = try await makeClip(scratch, "a.mp4", x264)
        let info = try await combiner.probe.sourceInfo(of: clip)
        #expect(info.videoCodec == "h264")
        #expect(info.hasBFrames)
        #expect(info.preciseUnavailableReason == nil)
        #expect(info.frames.count == 180)
        #expect(info.keyframes.map(\.pts) == (0..<6).map { S(Double($0)) })
        #expect(info.keyframes.allSatisfy { $0.isClean })
    }

    @Test func openGopHevcHasUncleanKeyframes() async throws {
        let clip = try await makeClip(scratch, "open.MOV", x265Open)
        let info = try await combiner.probe.sourceInfo(of: clip)
        #expect(info.keyframes.dropFirst().contains { !$0.isClean && ($0.leadingStart ?? $0.pts) < $0.pts })
        #expect(info.preciseUnavailableReason == nil)
    }

    @Test(arguments: [("a.mp4", x264), ("a.MOV", x265Closed), ("a.mkv", x264)])
    func snapTrimAndSplitExactFramesAndNoDecodeErrors(name: String, codec: String) async throws {
        let clip = try await makeClip(scratch, name, codec)
        let info = try await combiner.probe.sourceInfo(of: clip)
        // Whole clip, then [2.4 → 2 s, 3.5 → 4 s) and [5 s, end): a split with the middle removed.
        let entries = [
            ClipEntry(filePath: clip),
            ClipEntry(filePath: clip, start: CutPlanner.resolveStart(info, .snap, S(2.4)),
                      end: CutPlanner.resolveEnd(info, .snap, S(3.5))),
            ClipEntry(filePath: clip, start: CutPlanner.resolveStart(info, .snap, S(5))),
        ]
        #expect(entries[1].start == S(2))
        #expect(entries[1].end == S(4))
        let output = scratch.path("out." + (name as NSString).pathExtension)

        let lengths = try await combiner.combine(entries, output: output)

        #expect(abs(lengths[0].seconds - 6) < 0.05)
        #expect(lengths.dropFirst().map { ($0.seconds * 1e6).rounded() / 1e6 } == [2, 1])
        #expect(try await countVideoFrames(output) == 180 + 60 + 30)
        #expect(try await decodeErrors(output) == "")
    }

    @Test func preciseH264ExactFramesAndNoDecodeErrors() async throws {
        let clip = try await makeClip(scratch, "a.mp4", x264)
        let output = scratch.path("out.mp4")
        let lengths = try await combiner.combine(
            [ClipEntry(filePath: clip), ClipEntry(filePath: clip, start: F(72), end: F(135), mode: .precise)],
            output: output)
        #expect(abs(lengths[1].seconds - 2.1) < 0.001)
        #expect(try await countVideoFrames(output) == 180 + 63)
        #expect(try await decodeErrors(output) == "")
    }

    @Test func preciseCameraMovToMovKeepsTracksTimecodeAndMetadata() async throws {
        let extras = "-f lavfi -i sine=duration=6:frequency=880 -map 0 -map 1 -map 2 -timecode 01:00:00:00 "
            + "-movflags use_metadata_tags -metadata com.apple.quicktime.make=Apple"
        let clip = try await makeClip(scratch, "cam.MOV", "\(extras) \(x264)")
        let output = scratch.path("out.mov")
        try await combiner.combine(
            [ClipEntry(filePath: clip, start: F(72), end: F(135), mode: .precise), ClipEntry(filePath: clip)],
            output: output)
        #expect(try await countVideoFrames(output) == 63 + 180)
        #expect(try await decodeErrors(output) == "")
        let listing = try await ffmpeg(["-hide_banner", "-i", output], expectSuccess: false).stderr
        #expect(listing.components(separatedBy: "Audio:").count - 1 == 2)
        #expect(listing.contains("timecode"))
        #expect(listing.contains("com.apple.quicktime.make: Apple"))
    }

    @Test func mixedCodecsAreRefusedInsteadOfWritingABrokenFile() async throws {
        let hevc = try await makeClip(scratch, "a.MOV", x265Closed)
        let h264 = try await makeClip(scratch, "b.MOV", x264)
        let output = scratch.path("out.mov")
        let error = await #expect(throws: Combiner.CombineError.self) {
            try await combiner.combine([ClipEntry(filePath: hevc), ClipEntry(filePath: h264)], output: output)
        }
        #expect(error?.message.contains("b.MOV") == true)
        #expect(!FileManager.default.fileExists(atPath: output))
    }
}

/// A value shared with `@Sendable` callbacks.
final class Locked<Value>: @unchecked Sendable {
    private var value: Value
    private let lock = NSLock()

    init(_ value: Value) { self.value = value }

    func withLock<R>(_ body: (inout Value) -> R) -> R {
        lock.lock()
        defer { lock.unlock() }
        return body(&value)
    }
}
