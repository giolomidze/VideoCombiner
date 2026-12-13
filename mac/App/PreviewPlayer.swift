import AppKit
import AVFoundation
import VideoCombinerCore

extension MediaTime {
    var cmTime: CMTime { CMTime(value: ticks, timescale: CMTimeScale(MediaTime.ticksPerSecond)) }

    init(_ time: CMTime) {
        self.init(ticks: CMTimeConvertScale(time, timescale: CMTimeScale(MediaTime.ticksPerSecond),
                                            method: .roundHalfAwayFromZero).value)
    }
}

/// Plays the timeline with AVFoundation: every piece is placed in one `AVMutableComposition`, so playback runs straight
/// through the cuts, and paused seeks land on the exact frame (zero tolerance). Files AVFoundation can't open (MKV,
/// WebM, AVI) play from a preview copy that FFmpeg makes in the background: remuxed when the codec allows, otherwise
/// re-encoded with VideoToolbox.
@MainActor
@Observable
final class PreviewPlayer {
    let player = AVPlayer()
    private(set) var isPlaying = false
    /// Why the preview can't show the timeline yet, e.g. while preview copies are made.
    private(set) var message: String?
    var volume: Float = 0.8 { didSet { player.volume = volume } }

    /// Called with the timeline time while playing, and when the end is reached.
    @ObservationIgnored var onTime: ((MediaTime) -> Void)?
    @ObservationIgnored var onEnded: (() -> Void)?
    /// Called when a preview copy becomes ready (or fails), so the timeline can be loaded again.
    @ObservationIgnored var onSourceReady: (() -> Void)?

    @ObservationIgnored private let tools: FFmpegTools
    @ObservationIgnored private let probe: MediaProbe
    @ObservationIgnored private var playables: [String: Playable] = [:]
    @ObservationIgnored private var proxyTasks: [String: Task<Void, Never>] = [:]
    @ObservationIgnored private var proxyErrors: [String: String] = [:]
    @ObservationIgnored private var loadGeneration = 0
    @ObservationIgnored private var timeObserver: Any?
    @ObservationIgnored private var endObserver: NSObjectProtocol?
    @ObservationIgnored private var seekTarget: CMTime?
    @ObservationIgnored private var isSeeking = false
    @ObservationIgnored private let proxyDirectory = FileManager.default.temporaryDirectory
        .appendingPathComponent("VideoCombinerPreview-\(ProcessInfo.processInfo.processIdentifier)")

    /// An asset AVFoundation can play for a source, and how its times relate to the source's own.
    private struct Playable {
        var asset: AVURLAsset
        var video: AVAssetTrack
        var audio: AVAssetTrack?
        var videoRange: CMTimeRange
        var audioRange: CMTimeRange?
        var transform: CGAffineTransform
        /// Source time minus asset time (non-zero for preview copies, whose timestamps start at 0).
        var shift: MediaTime
    }

    private struct PreviewError: LocalizedError {
        var message: String
        var errorDescription: String? { message }
    }

    init(tools: FFmpegTools, probe: MediaProbe) {
        self.tools = tools
        self.probe = probe
        Self.removeAbandonedCopies()
        player.volume = volume
        player.actionAtItemEnd = .pause
        timeObserver = player.addPeriodicTimeObserver(forInterval: CMTime(value: 1, timescale: 60), queue: .main) {
            [weak self] time in
            MainActor.assumeIsolated {
                guard let self, self.isPlaying else { return }
                self.onTime?(MediaTime(time))
            }
        }
        endObserver = NotificationCenter.default.addObserver(forName: AVPlayerItem.didPlayToEndTimeNotification,
                                                             object: nil, queue: .main) { [weak self] note in
            let ended = (note.object as AnyObject?).map(ObjectIdentifier.init)
            MainActor.assumeIsolated {
                guard let self, let current = self.player.currentItem, ended == ObjectIdentifier(current),
                      self.isPlaying else { return }
                self.isPlaying = false
                self.onEnded?()
            }
        }
    }

    /// Removes preview copies left by app processes that ended without quitting normally (a crash, a force quit).
    private static func removeAbandonedCopies() {
        let temp = FileManager.default.temporaryDirectory
        let prefix = "VideoCombinerPreview-"
        for name in (try? FileManager.default.contentsOfDirectory(atPath: temp.path)) ?? [] where name.hasPrefix(prefix) {
            guard let pid = Int32(name.dropFirst(prefix.count)), pid != getpid(),
                  kill(pid, 0) != 0 && errno == ESRCH else { continue }
            try? FileManager.default.removeItem(at: temp.appendingPathComponent(name))
        }
    }

    /// Removes preview copies. Called when the app quits.
    func cleanUp() {
        proxyTasks.values.forEach { $0.cancel() }
        try? FileManager.default.removeItem(at: proxyDirectory)
    }

    // MARK: Loading

    /// Shows `timeline`, paused. Returns whether it was loaded (false when a newer load started meanwhile, or the
    /// preview isn't ready); the caller then shows its playhead as it is by then.
    @discardableResult
    func load(_ timeline: Timeline?) async -> Bool {
        loadGeneration += 1
        let generation = loadGeneration
        guard let timeline, !timeline.pieces.isEmpty else {
            player.replaceCurrentItem(with: nil)
            message = nil
            return false
        }

        var resolved: [String: Playable] = [:]
        var preparing = 0
        for path in Set(timeline.pieces.map(\.source.filePath)) {
            if let error = proxyErrors[path] {
                player.replaceCurrentItem(with: nil)
                message = "Can't preview \((path as NSString).lastPathComponent): \(error)"
                return false
            }
            if let playable = await playable(for: timeline.pieces.first { $0.source.filePath == path }!.source) {
                resolved[path] = playable
            } else {
                preparing += 1
            }
            guard generation == loadGeneration else { return false }
        }
        if preparing > 0 {
            player.replaceCurrentItem(with: nil)
            message = "Preparing a preview of \(preparing) clip\(preparing == 1 ? "" : "s")…"
            return false
        }

        do {
            let item = try Self.makeItem(timeline, resolved)
            guard generation == loadGeneration else { return false }
            player.replaceCurrentItem(with: item)
            message = nil
            return true
        } catch {
            player.replaceCurrentItem(with: nil)
            message = "Can't preview the timeline: \(error.localizedDescription)"
            return false
        }
    }

    private static func makeItem(_ timeline: Timeline, _ playables: [String: Playable]) throws -> AVPlayerItem {
        let composition = AVMutableComposition()
        guard let video = composition.addMutableTrack(withMediaType: .video, preferredTrackID: kCMPersistentTrackID_Invalid)
        else { throw CocoaError(.featureUnsupported) }
        let audio = playables.values.contains { $0.audio != nil }
            ? composition.addMutableTrack(withMediaType: .audio, preferredTrackID: kCMPersistentTrackID_Invalid)
            : nil

        for piece in timeline.pieces {
            let playable = playables[piece.source.filePath]!
            let at = piece.start.cmTime
            let wanted = CMTimeRange(start: (piece.from - playable.shift).cmTime, duration: piece.length.cmTime)
            let range = CMTimeRangeGetIntersection(wanted, otherRange: playable.videoRange)
            guard range.duration > .zero else { continue }
            try insert(range, of: playable.video, into: video, at: at)
            if let source = playable.audio, let sourceRange = playable.audioRange, let audio {
                let audioRange = CMTimeRangeGetIntersection(wanted, otherRange: sourceRange)
                if audioRange.duration > .zero { try? insert(audioRange, of: source, into: audio, at: at) }
            }
        }
        if let first = timeline.pieces.first.flatMap({ playables[$0.source.filePath] }) {
            video.preferredTransform = first.transform
        }
        return AVPlayerItem(asset: composition)
    }

    /// Inserts at `at`, padding with an empty edit when the track ends earlier (a piece shorter than planned).
    private static func insert(_ range: CMTimeRange, of track: AVAssetTrack, into target: AVMutableCompositionTrack,
                               at: CMTime) throws {
        let end = target.segments.isEmpty ? .zero : target.timeRange.end
        if end < at { target.insertEmptyTimeRange(CMTimeRange(start: end, end: at)) }
        try target.insertTimeRange(range, of: track, at: at)
    }

    /// The playable asset for a source, or nil while its preview copy is being made.
    private func playable(for source: SourceInfo) async -> Playable? {
        let path = source.filePath
        if let playable = playables[path] { return playable }

        let asset = AVURLAsset(url: URL(fileURLWithPath: path))
        if PreciseExport.isIsoBmff(path), let playable = try? await Self.open(asset, shift: .zero) {
            playables[path] = playable
            return playable
        }
        startProxy(for: source)
        return nil
    }

    private static func open(_ asset: AVURLAsset, shift: MediaTime) async throws -> Playable? {
        guard try await asset.load(.isPlayable),
              let video = try await asset.loadTracks(withMediaType: .video).first else { return nil }
        let audio = try await asset.loadTracks(withMediaType: .audio).first
        let (videoRange, transform) = try await video.load(.timeRange, .preferredTransform)
        let audioRange = try await audio?.load(.timeRange)
        return Playable(asset: asset, video: video, audio: audio, videoRange: videoRange, audioRange: audioRange,
                        transform: transform, shift: shift)
    }

    // MARK: Preview copies

    private func startProxy(for source: SourceInfo) {
        let path = source.filePath
        guard proxyTasks[path] == nil else { return }
        let output = proxyDirectory.appendingPathComponent("\(UUID().uuidString).mp4")
        let arguments = Self.proxyArguments(source, output: output.path)
        let tools = tools
        let probe = probe
        let directory = proxyDirectory
        proxyTasks[path] = Task { [weak self] in
            do {
                try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
                let result = try await ProcessRunner.run(tools.ffmpeg, arguments, qualityOfService: .utility)
                guard result.status == 0 else {
                    throw PreviewError(message: result.stderr.trimmingCharacters(in: .whitespacesAndNewlines))
                }
                // The copy has the same frames with shifted timestamps; map them back onto the source's.
                let shift = Self.shift(source: source.frames.map(\.pts),
                                       copy: try await probe.firstVideoFrameTimes(of: output.path))
                guard let playable = try await Self.open(AVURLAsset(url: output), shift: shift) else {
                    throw PreviewError(message: "AVFoundation can't play the preview copy.")
                }
                self?.playables[path] = playable
            } catch is CancellationError {
                return
            } catch {
                self?.proxyErrors[path] = error.localizedDescription
            }
            self?.onSourceReady?()
        }
    }

    /// Source time minus copy time, from the first frames paired in display order. The median ignores a frame the muxer
    /// moved on its own (FFmpeg can clamp the first one to 0 when audio, e.g. Opus pre-skip, starts before the video).
    nonisolated static func shift(source: [MediaTime], copy: [MediaTime]) -> MediaTime {
        let differences = zip(source, copy).map { ($0 - $1).ticks }.sorted()
        return differences.isEmpty ? .zero : MediaTime(ticks: differences[differences.count / 2])
    }

    /// H.264 and HEVC are remuxed into MP4 untouched (frame times stay exact); anything else is re-encoded with the
    /// hardware encoder, at every source frame. The shift back to source times is measured on the copy with ffprobe.
    static func proxyArguments(_ source: SourceInfo, output: String) -> [String] {
        var args = ["-y", "-v", "error", "-i", source.filePath, "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn"]
        switch source.videoCodec {
        case "h264": args += ["-c:v", "copy"]
        case "hevc": args += ["-c:v", "copy", "-tag:v", "hvc1"]
        default: args += ["-c:v", "h264_videotoolbox", "-b:v", "12M", "-g", "15", "-pix_fmt", "yuv420p",
                          "-fps_mode", "passthrough"]
        }
        args += source.audioCodec == "aac" ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "192k"]
        // No edit lists: AVFoundation and FFmpeg read an empty edit plus a B-frame offset differently (the preview was
        // two frames early), while plain timestamps mean the same to both.
        args += ["-use_editlist", "0", output]
        return args
    }

    // MARK: Playback

    /// Plays from `time` (replacing an item cancels pending seeks, so the start is always given).
    func play(from time: MediaTime) {
        guard player.currentItem != nil else { return }
        seekTarget = nil
        isPlaying = true
        player.seek(to: time.cmTime, toleranceBefore: .zero, toleranceAfter: .zero)
        player.play()
    }

    func pause() {
        isPlaying = false
        player.pause()
    }

    /// The timeline time being shown.
    var currentTime: MediaTime { MediaTime(player.currentTime()) }

    /// Seeks while playing, keeping playback going.
    func jump(to time: MediaTime) {
        player.seek(to: time.cmTime, toleranceBefore: .zero, toleranceAfter: .zero)
    }

    /// Shows the exact frame at `frameTime` (a frame's start on the timeline). Seeks chase the latest target, one at a
    /// time, so dragging stays responsive (Apple QA1820).
    func show(_ frameTime: MediaTime) {
        // Frame times are rounded to 100 ns; aim just inside the frame so rounding can't land on the one before.
        seekTarget = (frameTime + .milliseconds(1)).cmTime
        if !isSeeking { seekToTarget() }
    }

    private func seekToTarget() {
        guard let target = seekTarget, player.currentItem != nil else {
            isSeeking = false
            return
        }
        isSeeking = true
        player.seek(to: target, toleranceBefore: .zero, toleranceAfter: .zero) { [weak self] _ in
            Task { @MainActor in
                guard let self else { return }
                if self.seekTarget == target { self.seekTarget = nil }
                self.seekToTarget()
            }
        }
    }
}
