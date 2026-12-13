import Testing
@testable import VideoCombinerCore

struct TimelineTests {
    /// Equal within 10 ticks (1 µs): frame times are thirds of a millisecond.
    func near(_ expected: MediaTime, _ actual: MediaTime) -> Bool { abs(actual.ticks - expected.ticks) <= 10 }

    /// A 6 s clip split at 2 s with the middle [2, 4) removed, then a whole second clip: 2 + 2 + 6 = 10 s.
    func splitWithMiddleRemoved() -> Timeline {
        let source = makeSource()
        let other = makeSource(path: "/v/other.mp4")
        return Timeline.build([
            (ClipEntry(filePath: "/v/clip.mp4", end: S(2)), source),
            (ClipEntry(filePath: "/v/clip.mp4", start: S(4)), source),
            (ClipEntry(filePath: "/v/other.mp4"), other),
        ])
    }

    @Test func buildLaysPiecesEndToEnd() {
        let timeline = splitWithMiddleRemoved()
        #expect(timeline.pieces.map(\.start) == [S(0), S(2), S(4)])
        #expect(timeline.pieces.map(\.length) == [S(2), S(2), S(6)])
        #expect(timeline.length == S(10))
        #expect(timeline.pieces[1].toSource(S(2.5)) == S(4.5))
    }

    @Test(arguments: [(0.0, 0), (1.999, 0), (2, 1), (4, 2), (10, 2), (99, 2)])
    func indexFindsThePieceShowing(time: Double, expected: Int) {
        #expect(splitWithMiddleRemoved().index(at: S(time)) == expected)
    }

    @Test func snapToFrameLandsOnRealFramesAndTheEndShowsTheLastFrame() {
        let timeline = splitWithMiddleRemoved()
        #expect(timeline.snapToFrame(S(1.01)) == F(30))
        #expect(near(S(10) - S(1.0 / 30), timeline.snapToFrame(S(10))))
    }

    @Test func nextFrameCrossesIntoTheNextPiece() {
        let timeline = splitWithMiddleRemoved()
        #expect(timeline.nextFrame(F(30)) == F(31))
        #expect(near(S(2), timeline.nextFrame(F(59))))
    }

    @Test func previousFrameCrossesIntoThePreviousPiece() {
        let timeline = splitWithMiddleRemoved()
        #expect(near(F(59), timeline.previousFrame(S(2))))
        #expect(timeline.previousFrame(.zero) == .zero)
    }

    @Test func keyframesAreReportedInsideKeptRangesOnly() {
        let timeline = splitWithMiddleRemoved()
        #expect(timeline.keyframeTimes().map { Int($0.seconds.rounded()) } == Array(0...9))
        #expect(timeline.nextKeyframe(S(2)) == S(3))
        #expect(timeline.previousKeyframe(S(2.5)) == S(2))
    }
}

struct TimeFormatTests {
    @Test(arguments: [(0.0, "00:00.000"), (65.25, "01:05.250"), (7.4666666, "00:07.467"), (3725.5, "1:02:05.500"),
                      (59.9996, "01:00.000"), (-1, "00:00.000")])
    func precise(seconds: Double, expected: String) {
        #expect(TimeFormat.precise(S(seconds)) == expected)
    }

    @Test func placeClipsToTheScale() {
        let placed = TimeFormat.place(start: S(5), length: S(10), scale: S(10), width: 200)
        #expect(placed.x == 100)
        #expect(placed.width == 100)
        #expect(TimeFormat.place(start: S(1), length: S(1), scale: .zero, width: 200).width == 0)
    }
}

struct OutputFormatTests {
    @Test(arguments: [
        (["/a.mov", "/b.MOV"], "mov"), (["/a.mkv"], "mkv"), (["/a.mp4", "/b.mov"], "mp4"), ([String](), "mp4"),
    ])
    func defaultFormatIsTheSharedExtension(inputs: [String], expected: String) {
        #expect(OutputFormat.defaultFormat(for: inputs).fileExtension == expected)
    }

    @Test func acceptsOnlySupportedInputs() {
        #expect(OutputFormat.isSupportedInput("/x/A.MOV"))
        #expect(!OutputFormat.isSupportedInput("/x/a.txt"))
    }
}

struct CombinerArgumentTests {
    @Test(arguments: ["out.mov", "OUT.MOV"])
    func movOutputKeepsAllTracksAndFirstClipMetadata(output: String) {
        let args = Combiner.buildArguments(fileList: "list.txt", firstInput: "first.MOV", output: output)
        #expect(args.contains(subsequence: ["-i", "first.MOV"]))
        #expect(args.contains(subsequence: ["-map", "0:v", "-map", "0:a?"]))
        #expect(args.contains(subsequence: ["-map_metadata", "1"]))
        #expect(args.contains(subsequence: ["-movflags", "use_metadata_tags"]))
    }

    @Test(arguments: ["out.mp4", "out.mkv", "out.webm", "out.avi"])
    func otherOutputUsesDefaultStreamSelection(output: String) {
        let args = Combiner.buildArguments(fileList: "list.txt", firstInput: "first.mov", output: output)
        #expect(!args.contains("-map"))
        #expect(!args.contains("first.mov"))
    }

    @Test(arguments: [
        ("out_time=00:00:05.000000", 50.0 as Double?), ("out_time=00:00:30.000000", 100),
        ("out_time=2562047788:00:54.659141", nil), ("out_time=N/A", nil), ("frame=12", nil),
    ])
    func parseProgressIgnoresLinesWithoutAUsableTime(line: String, expected: Double?) {
        #expect(Combiner.parseProgress(line, totalSeconds: 10) == expected)
    }
}

extension Array where Element: Equatable {
    func contains(subsequence: [Element]) -> Bool {
        guard subsequence.count <= count else { return false }
        return (0...(count - subsequence.count)).contains { Array(self[$0..<($0 + subsequence.count)]) == subsequence }
    }
}
