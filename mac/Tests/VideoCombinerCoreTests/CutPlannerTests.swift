import Foundation
import Testing
@testable import VideoCombinerCore

struct CutPlannerTests {
    @Test(arguments: [(2.4, 2.0), (2.0, 2.0), (0.5, 0.0), (5.9, 5.0)])
    func snapStartGoesBackToKeyframe(time: Double, expected: Double) {
        #expect(CutPlanner.snapStart(makeSource(), S(time)) == S(expected))
    }

    @Test func snapStartSkipsUncleanKeyframes() {
        let source = makeSource(cleanKeyframe: { ![2, 3].contains($0) })
        #expect(CutPlanner.snapStart(source, S(3.5)) == S(1))
    }

    @Test(arguments: [(2.4, 3.0 as Double?), (3.0, 3.0), (5.5, nil)])
    func snapEndWithBFramesGoesForwardToKeyframe(end: Double, expected: Double?) {
        #expect(CutPlanner.snapEnd(makeSource(), S(end)) == expected.map(S))
    }

    @Test func snapEndWithoutBFramesIsExact() {
        #expect(CutPlanner.snapEnd(makeSource(bFrames: false), S(2.4)) == S(2.4))
    }

    @Test func resolveEndKeepsTheFrameAtThePlayhead() {
        #expect(CutPlanner.resolveEnd(makeSource(bFrames: false), .snap, S(2.41)) == S(73.0 / 30))
    }

    @Test(arguments: [("h264", "High"), ("hevc", "Main")])
    func resolveStartPreciseUsesTheFrameAtThePlayhead(codec: String, profile: String) {
        #expect(CutPlanner.resolveStart(makeSource(codec: codec, profile: profile), .precise, S(2.41)) == S(72.0 / 30))
    }

    @Test func snapOpenGopHevcStartsAtTheKeyframeAndEndsRightAfterOne() throws {
        let source = makeOpenGop()
        #expect(CutPlanner.snapStart(source, S(2.4)) == S(2))
        #expect(CutPlanner.snapEnd(source, S(2.4)) == S(3 + 1.0 / 30))
        let pieces = CutPlanner.plan(ClipEntry(filePath: source.filePath, start: S(2), end: S(3 + 1.0 / 30)), source)
        let piece = try #require(pieces.count == 1 ? pieces[0].copyPiece : nil)
        #expect(piece.outPoint == source.keyframes[3].trailingDts)
    }

    @Test func snapOpenGopH264StillGoesBackToACleanKeyframe() {
        #expect(CutPlanner.snapStart(makeOpenGop(codec: "h264"), S(2.4)) == S(0))
    }

    @Test func planPreciseOpenGopTailStartsBeforeTheLeadingPictures() throws {
        let source = makeOpenGop()
        let pieces = CutPlanner.plan(ClipEntry(filePath: source.filePath, start: S(2), end: S(4.5), mode: .precise), source)
        let copy = try #require(pieces[0].copyPiece)
        #expect(copy.inPoint == S(2))
        #expect(copy.outPoint == source.keyframes[4].dts)
        let tail = try #require(pieces[1].encodePiece)
        #expect(tail.start == source.keyframes[4].leadingStart)
        #expect(tail.start + tail.length == S(4.5))
    }

    @Test func planUntrimmedIsWholeFile() throws {
        let piece = try #require(CutPlanner.plan(entry(nil, nil), makeSource()).first?.copyPiece)
        #expect(piece.isWholeFile)
        #expect(piece.length == S(6))
    }

    @Test func planSnapUsesKeyframePtsForInAndKeyframeDtsForOut() throws {
        let pieces = CutPlanner.plan(entry(2, 4), makeSource())
        let piece = try #require(pieces.count == 1 ? pieces[0].copyPiece : nil)
        #expect(piece.inPoint == S(2))
        #expect(piece.outPoint == S(4 - 2.0 / 30)) // the keyframe at 4 s is decoded at 3.9333 s
        #expect(piece.length == S(2))
    }

    @Test func planSnapStartOnlyHasNoOutPoint() throws {
        let piece = try #require(CutPlanner.plan(entry(3, nil), makeSource()).first?.copyPiece)
        #expect(piece.inPoint == S(3))
        #expect(piece.outPoint == nil)
        #expect(piece.length == S(3))
    }

    @Test func planPreciseReencodesHeadAndTailCopiesTheMiddle() throws {
        let pieces = CutPlanner.plan(entry(2.4, 4.5, .precise), makeSource())
        try #require(pieces.count == 3)
        let head = try #require(pieces[0].encodePiece)
        #expect((head.start, head.length) == (S(2.4), S(0.6)))
        let middle = try #require(pieces[1].copyPiece)
        #expect((middle.inPoint, middle.outPoint, middle.length) == (S(3), S(4 - 2.0 / 30), S(1)))
        let tail = try #require(pieces[2].encodePiece)
        #expect((tail.start, tail.length) == (S(4), S(0.5)))
        #expect(pieces.map(\.length).reduce(.zero, +) == S(2.1))
    }

    @Test func planPreciseOnKeyframesIsPureCopy() throws {
        let pieces = CutPlanner.plan(entry(2, 4, .precise), makeSource())
        let piece = try #require(pieces.count == 1 ? pieces[0].copyPiece : nil)
        #expect(piece.inPoint == S(2))
    }

    @Test func planPreciseWithoutBFramesNeedsNoTail() throws {
        let pieces = CutPlanner.plan(entry(2.4, 4.5, .precise), makeSource(bFrames: false))
        try #require(pieces.count == 2)
        #expect(pieces[0].isEncode)
        #expect(pieces[1].copyPiece?.outPoint == S(4.5)) // exact: decode order = display order
    }

    @Test func planPreciseWithinOneGopReencodesEverything() throws {
        let pieces = CutPlanner.plan(entry(2.2, 2.8, .precise), makeSource())
        let piece = try #require(pieces.count == 1 ? pieces[0].encodePiece : nil)
        #expect((piece.start, piece.length) == (S(2.2), S(0.6)))
    }

    @Test(arguments: [
        ("h264", "High", "yuv420p", true, true),
        ("hevc", "Main", "yuv420p", true, true),
        ("hevc", "Main 10", "yuv420p10le", true, true),
        ("h264", "High 10", "yuv420p10le", true, false),
        ("hevc", "Rext", "yuv422p10le", false, false),
        ("vp9", "Profile 0", "yuv420p", false, false),
    ])
    func preciseAvailabilityByFormat(codec: String, profile: String, pixFmt: String, full: Bool, fast: Bool) {
        let source = SourceInfo(filePath: "x.mov", startTime: .zero, duration: .zero, videoCodec: codec,
                                profile: profile, pixelFormat: pixFmt, frames: [], keyframes: [])
        #expect(source.preciseUnavailableReason == nil && full || source.preciseUnavailableReason != nil && !full)
        #expect(source.fastUnavailableReason == nil && fast || source.fastUnavailableReason != nil && !fast)
    }

    @Test func incompatibilityNamesTheFirstClipThatDiffers() {
        func clip(_ name: String, _ codec: String, width: Int = 1920) -> SourceInfo {
            SourceInfo(filePath: "/v/\(name)", startTime: .zero, duration: .zero, videoCodec: codec,
                       pixelFormat: "yuv420p", width: width, height: 1080, audioCodec: "aac", frames: [], keyframes: [])
        }
        #expect(SourceInfo.incompatibility([clip("a.MOV", "hevc"), clip("b.MOV", "hevc")]) == nil)
        #expect(SourceInfo.incompatibility([clip("a.MOV", "hevc"), clip("b.MOV", "hevc"), clip("c.mp4", "h264")])?
            .hasPrefix("c.mp4 (H264") == true)
        #expect(SourceInfo.incompatibility([clip("a.MOV", "hevc"), clip("b.MOV", "hevc", width: 1280)])?
            .hasPrefix("b.MOV (HEVC 1280x1080") == true)
    }

    @Test func previousAndNextKeyframeStepFromThePlayhead() {
        let source = makeSource()
        #expect(CutPlanner.previousKeyframe(source, S(3)) == S(2))
        #expect(CutPlanner.previousKeyframe(source, S(3.5)) == S(3))
        #expect(CutPlanner.nextKeyframe(source, S(3)) == S(4))
        #expect(CutPlanner.previousKeyframe(source, S(0)) == nil)
        #expect(CutPlanner.nextKeyframe(source, S(5)) == nil)
    }
}

struct SourceInfoParserTests {
    @Test func parsePacketsFindsKeyframesAndMarksOpenGopOnesUnclean() {
        // Decode order. After the keyframe at 1.0, the packet at 0.9667 is a leading picture (shown before it).
        let csv = """
            0.000000 s,-0.066667 s,K__
            0.100000 s,-0.033333 s,___
            0.033333 s,0.000000 s,___
            1.000000 s,0.900000 s,K__
            0.966667 s,0.933333 s,___
            1.033333 s,0.966667 s,___
            2.000000 s,N/A,K__
            """
        let (frames, keyframes) = SourceInfoParser.parsePackets(csv)
        #expect(frames.count == 7)
        #expect(frames[0].pts == .zero) // sorted by presentation time
        #expect(keyframes.count == 3)
        #expect(keyframes[0].isClean)
        #expect(!keyframes[1].isClean)
        #expect(keyframes[1].dts == S(0.9))
        #expect(keyframes[2].dts == nil)
    }

    @Test(arguments: [("12.345000 s", 12.345), ("-0.066667 s", -0.066667), ("12.345000 s\r\n", 12.345)])
    func parseSecondsReadsUnitValues(value: String, expected: Double) {
        #expect(SourceInfoParser.parseSeconds(value) == S(expected))
    }

    @Test(arguments: ["N/A", "12.3", "12.3 ms"])
    func parseSecondsRejectsMissingOrUnitless(value: String) {
        #expect(SourceInfoParser.parseSeconds(value) == nil)
    }

    @Test func parseKeyValuesAndTimeBase() {
        let values = SourceInfoParser.parseKeyValues(
            "codec_name=h264\nprofile=Constrained Baseline\ntime_base=1/15360\ncolor_space=unknown\n")
        #expect(values["profile"] == "Constrained Baseline")
        #expect(SourceInfoParser.parseTimeBaseDenominator(values["time_base"]) == 15360)
        #expect(SourceInfoParser.knownColorValue(values, "color_space") == nil)
    }

    @Test(arguments: [("12.345000 s\r\n", 12.345), ("0.040000 s", 0.04), ("3600.500000 s", 3600.5)])
    func parseProbeDurationReadsSeconds(output: String, expected: Double) {
        #expect(MediaProbe.parseProbeDuration(output) == S(expected))
    }

    @Test(arguments: ["N/A", "", "12.3", "12.3 ms", "-1.000000 s"])
    func parseProbeDurationUnknownOrInvalidIsZero(output: String) {
        #expect(MediaProbe.parseProbeDuration(output) == .zero)
    }
}

struct ConcatListTests {
    @Test func buildWritesCutDirectivesWithSixDecimals() {
        let text = ConcatList.build([
            ConcatItem(filePath: "/v/a.mp4"),
            ConcatItem(filePath: "/v/b.mp4", inPoint: S(2), outPoint: MediaTime(ticks: 19_333_330), duration: S(1.5)),
        ])
        #expect(text == "file '/v/a.mp4'\nfile '/v/b.mp4'\ninpoint 2.000000\noutpoint 1.933333\nduration 1.500000\n")
    }

    @Test(arguments: [("/v/a.mp4", "'/v/a.mp4'"), ("/v/Crime d'Amour.mp4", #"'/v/Crime d'\''Amour.mp4'"#)])
    func quoteEscapesSingleQuotes(path: String, expected: String) {
        #expect(ConcatList.quote(path) == expected)
    }

    @Test(arguments: [(0, "0.000000"), (25_000_000, "2.500000"), (5, "0.000001"), (4, "0.000000"),
                      (-666_667, "-0.066667"), (36_005_000_000, "3600.500000")])
    func secondsRoundsHalfAwayFromZero(ticks: Int64, expected: String) {
        #expect(ConcatList.seconds(MediaTime(ticks: ticks)) == expected)
    }

    @Test func itemFromWholeFilePieceHasNoDirectives() {
        #expect(ConcatList.item(from: CopyPiece(filePath: "a", inPoint: nil, outPoint: nil, length: S(3)))
            == ConcatItem(filePath: "a"))
    }
}

struct HevcSpliceTests {
    @Test func patchChangesOnlyTheCraTypeBits() throws {
        // SEI (39), then a CRA slice (21), each with a 4-byte length prefix.
        var packet = Data([0, 0, 0, 3, 39 << 1, 1, 0xAA, 0, 0, 0, 3, 21 << 1, 1, 0xBB])
        #expect(try HevcSplice.patch(&packet))
        #expect(packet == Data([0, 0, 0, 3, 39 << 1, 1, 0xAA, 0, 0, 0, 3, 18 << 1, 1, 0xBB]))
    }

    @Test func patchLeavesIdrAloneAndRejectsUnexpectedLayouts() throws {
        var idr = Data([0, 0, 0, 3, 20 << 1, 1, 0xBB])
        #expect(try !HevcSplice.patch(&idr))
        var broken = Data([0, 0, 0, 99, 42, 1, 0xBB])
        #expect(throws: HevcSplice.LayoutError.self) { try HevcSplice.patch(&broken) }
    }
}
