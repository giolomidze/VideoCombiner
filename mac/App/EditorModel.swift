import AppKit
import Observation
import UniformTypeIdentifiers
import VideoCombinerCore

/// The editor: the clip list is the timeline, shown end to end. Edits act on the piece under the playhead.
/// (The Windows app's `MainWindow` logic, without the UI.)
@MainActor
@Observable
final class EditorModel {
    let player: PreviewPlayer
    @ObservationIgnored let tools: FFmpegTools
    @ObservationIgnored private let probe: MediaProbe
    @ObservationIgnored private let combiner: Combiner

    private(set) var entries: [ClipEntry] = []
    private(set) var sources: [String: SourceInfo] = [:]
    private(set) var probeErrors: [String: String] = [:]
    private var probing: Set<String> = []
    private(set) var timeline: Timeline?
    private(set) var playhead: MediaTime = .zero
    /// Why the clips can't be joined losslessly, or nil.
    private(set) var incompatibility: String?
    /// The last edit's result or a hint, shown under the timeline.
    var status = ""

    var outputFormat: OutputFormat = .mp4 {
        didSet { if !settingDefaultFormat { userChoseFormat = true } }
    }
    @ObservationIgnored private var userChoseFormat = false
    @ObservationIgnored private var settingDefaultFormat = false
    var preciseMethod: PreciseMethod = .full

    private(set) var isCombining = false
    private(set) var progress: Double = 0
    @ObservationIgnored private var combineTask: Task<Void, Never>?
    var alert: AlertItem?

    private var undoStack: [(entries: [ClipEntry], playhead: MediaTime)] = []
    @ObservationIgnored private var resumeAfterScrub = false
    @ObservationIgnored private(set) var isScrubbing = false

    struct AlertItem: Identifiable {
        let id = UUID()
        var title: String
        var message: String
        var revealURL: URL?
    }

    init(tools: FFmpegTools = .bundled()) {
        self.tools = tools
        probe = MediaProbe(ffprobe: tools.ffprobe)
        combiner = Combiner(tools: tools, probe: probe)
        player = PreviewPlayer(tools: tools, probe: probe)
        player.onTime = { [weak self] time in self?.playerAdvanced(to: time) }
        player.onEnded = { [weak self] in self?.playerEnded() }
        player.onSourceReady = { [weak self] in self?.reloadPreview() }
    }

    // MARK: State for views

    var isPlaying: Bool { player.isPlaying }
    var canEdit: Bool { timeline?.pieces.isEmpty == false && !isCombining }
    var canUndo: Bool { !undoStack.isEmpty && !isCombining }

    /// The piece under the playhead.
    var currentIndex: Int? {
        guard let timeline, !timeline.pieces.isEmpty else { return nil }
        return timeline.index(at: timeline.snapToFrame(playhead))
    }

    var currentPiece: TimelinePiece? { currentIndex.map { timeline!.pieces[$0] } }

    /// What the preview area says instead of showing video, or nil.
    var placeholder: String? {
        if entries.isEmpty { return nil }
        if let broken = entries.first(where: { probeErrors[$0.filePath] != nil }) {
            return "Can't read \(broken.name): \(probeErrors[broken.filePath]!)"
        }
        let waiting = entries.filter { sources[$0.filePath] == nil }.count
        if waiting > 0 { return "Reading \(waiting) clip\(waiting == 1 ? "" : "s")…" }
        return player.message
    }

    /// Whether combining re-encodes anything (Precise cuts off keyframes).
    var needsReencoding: Bool {
        timeline != nil && incompatibility == nil && Combiner.needsReencoding(entries, sources)
    }

    /// Why Fast export can't be used for these clips, or nil.
    var fastUnavailableReason: String? {
        timeline?.pieces.lazy.compactMap(\.source.fastUnavailableReason).first
    }

    var exportNote: String {
        var notes = [preciseMethod == .fast
            ? "Copied parts stay untouched, but some players (QuickTime and iPhone among them) may not play the result."
            : "Everything is re-encoded at high quality. 4K can take several minutes."]
        if timeline?.pieces.contains(where: \.source.hasDolbyVision) == true {
            notes.append(preciseMethod == .fast
                ? "Re-encoded frames lose Dolby Vision data."
                : "Dolby Vision isn't kept; the video stays 10-bit HDR.")
        }
        if let reason = fastUnavailableReason { notes.append(reason) }
        return notes.joined(separator: " ")
    }

    /// Pieces of one file share a color index.
    func colorIndex(for path: String) -> Int {
        var seen: [String] = []
        for entry in entries where !seen.contains(entry.filePath) { seen.append(entry.filePath) }
        return seen.firstIndex(of: path) ?? 0
    }

    func isMismatched(_ source: SourceInfo) -> Bool {
        guard let first = timeline?.pieces.first?.source else { return false }
        return source.formatSummary != first.formatSummary
    }

    // MARK: List

    func addFiles(_ paths: [String]) {
        guard !isCombining else { return }
        var added: [ClipEntry] = []
        for path in paths where OutputFormat.isSupportedInput(path) {
            // Splits deliberately share a file, but adding a file that's already listed is ignored.
            let known = entries + added
            if !known.contains(where: { $0.filePath.lowercased() == path.lowercased() }) {
                added.append(ClipEntry(filePath: path))
            }
        }
        guard !added.isEmpty else {
            if !paths.isEmpty { status = "Those files are already listed or aren't supported videos." }
            return
        }
        if !entries.isEmpty { pushUndo() }
        entries += added
        entriesChanged()
    }

    func showAddPanel() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = true
        panel.canChooseDirectories = false
        panel.allowedContentTypes = OutputFormat.inputExtensions.compactMap { UTType(filenameExtension: $0) }
        panel.message = "Choose videos to add to the timeline."
        if panel.runModal() == .OK { addFiles(panel.urls.map(\.path)) }
    }

    func move(fromOffsets source: IndexSet, toOffset destination: Int) {
        guard !isCombining else { return }
        let moved = source.map { entries[$0] }
        pushUndo()
        // List reordering semantics: `destination` is an index in the list before the move.
        let before = source.filter { $0 < destination }.count
        entries.removeAll { entry in moved.contains { $0.id == entry.id } }
        entries.insert(contentsOf: moved, at: destination - before)
        entriesChanged()
        if let first = moved.first { seek(toEntry: first.id) }
    }

    func move(_ id: ClipEntry.ID, by offset: Int) {
        guard let index = entries.firstIndex(where: { $0.id == id }),
              entries.indices.contains(index + offset) else { return }
        move(fromOffsets: [index], toOffset: offset > 0 ? index + offset + 1 : index + offset)
    }

    func remove(_ id: ClipEntry.ID) {
        guard !isCombining, let index = entries.firstIndex(where: { $0.id == id }) else { return }
        pause()
        pushUndo()
        entries.remove(at: index)
        entriesChanged()
    }

    func seek(toEntry id: ClipEntry.ID) {
        guard let piece = timeline?.pieces.first(where: { $0.entry.id == id }) else { return }
        pause()
        seek(to: piece.start)
    }

    private func entriesChanged() {
        if !userChoseFormat {
            settingDefaultFormat = true
            outputFormat = OutputFormat.defaultFormat(for: entries.map(\.filePath))
            settingDefaultFormat = false
        }
        probeNewSources()
        rebuild()
    }

    /// Reads keyframes and timing of files not seen yet (once per file; shared by its pieces).
    private func probeNewSources() {
        for path in Set(entries.map(\.filePath))
        where sources[path] == nil && !probing.contains(path) && probeErrors[path] == nil {
            probing.insert(path)
            Task {
                do {
                    sources[path] = try await probe.sourceInfo(of: path)
                } catch {
                    probeErrors[path] = error.localizedDescription
                }
                probing.remove(path)
                rebuild()
            }
        }
    }

    /// Lays the list out as a timeline and loads it into the player. Keeps the playhead where it was.
    private func rebuild() {
        pause()
        guard !entries.isEmpty, entries.allSatisfy({ sources[$0.filePath] != nil }) else {
            timeline = nil
            incompatibility = nil
            if entries.isEmpty { playhead = .zero }
            Task { await player.load(nil) }
            return
        }
        let timeline = Timeline.build(entries.map { ($0, sources[$0.filePath]!) })
        self.timeline = timeline
        playhead = timeline.snapToFrame(playhead.clamped(.zero, timeline.length))
        incompatibility = SourceInfo.incompatibility(timeline.pieces.map(\.source))
        if let incompatibility { status = "Can't combine: " + incompatibility }
        if needsReencoding, fastUnavailableReason != nil { preciseMethod = .full }
        reloadPreview()
    }

    private func reloadPreview() {
        pause()
        let timeline = timeline
        Task {
            // Show the playhead as it is once loaded: it may have moved while the preview was prepared.
            if await player.load(timeline), !isPlaying { player.show(playhead) }
        }
    }

    // MARK: Playback

    func togglePlay() {
        isPlaying ? pause() : play()
    }

    func play() {
        guard let timeline, !timeline.pieces.isEmpty, !isCombining else { return }
        // At the end, play from the start again.
        if playhead >= timeline.snapToFrame(timeline.length) { playhead = .zero }
        player.play(from: playhead)
    }

    /// Stops playback on the exact frame under the playhead.
    func pause() {
        guard player.isPlaying else { return }
        player.pause()
        guard let timeline else { return }
        playhead = timeline.snapToFrame(player.currentTime.clamped(.zero, timeline.length))
        player.show(playhead)
    }

    private func playerAdvanced(to time: MediaTime) {
        guard let timeline, !isScrubbing else { return }
        playhead = time.clamped(.zero, timeline.length)
    }

    private func playerEnded() {
        guard let timeline else { return }
        playhead = timeline.snapToFrame(timeline.length)
        player.show(playhead)
    }

    func seek(to time: MediaTime) {
        guard let timeline else { return }
        let time = time.clamped(.zero, timeline.length)
        if isPlaying {
            playhead = time
            player.jump(to: time)
        } else {
            playhead = timeline.snapToFrame(time)
            player.show(playhead)
        }
    }

    /// Pressing on the timeline moves the playhead there and keeps it under the pointer until release.
    func scrub(toFraction fraction: Double) {
        guard let timeline else { return }
        if !isScrubbing {
            isScrubbing = true
            resumeAfterScrub = isPlaying
            pause()
        }
        seek(to: timeline.length * min(max(fraction, 0), 1))
    }

    func endScrub() {
        guard isScrubbing else { return }
        isScrubbing = false
        if resumeAfterScrub { play() }
    }

    func stepFrame(forward: Bool) {
        guard let timeline else { return }
        pause()
        seek(to: forward ? timeline.nextFrame(playhead) : timeline.previousFrame(playhead))
    }

    func stepKeyframe(forward: Bool) {
        guard let timeline else { return }
        pause()
        if let k = forward ? timeline.nextKeyframe(playhead) : timeline.previousKeyframe(playhead) { seek(to: k) }
    }

    // MARK: Editing

    /// The piece under the playhead and the source frame shown. Pauses playback first.
    private func current() -> (piece: TimelinePiece, frame: MediaTime, index: Int)? {
        guard canEdit, let timeline else { return nil }
        pause()
        let frame = timeline.snapToFrame(playhead)
        let piece = timeline.pieces[timeline.index(at: frame)]
        guard let index = entries.firstIndex(where: { $0.id == piece.entry.id }) else { return nil }
        return (piece, piece.toSource(frame), index)
    }

    private func fmt(_ time: MediaTime) -> String { TimeFormat.precise(time) }

    func split() {
        guard let (piece, frame, index) = current() else { return }
        let entry = piece.entry
        let precise = CutPlanner.usesPrecise(entry, piece.source)
        // Both halves meet at the split: the exact frame (Precise) or a keyframe (Snap).
        let at = CutPlanner.resolveStart(piece.source, entry.mode, frame)
        guard at > piece.from, at < piece.to else {
            status = precise
                ? "Can't split on a piece's first frame."
                : "No keyframe between this piece's start and the playhead to split at losslessly. "
                    + "Move to or past the next tick, or switch this piece to Precise."
            return
        }
        // Snap on open-GOP video: the frames before the keyframe are stored after it, so the first half runs up to and
        // including the keyframe (shown once more if both halves are kept).
        let firstEnd = precise ? at : CutPlanner.snapEnd(piece.source, at) ?? at
        pushUndo()
        playhead = piece.toTimeline(firstEnd) // the new piece starts here
        entries[index] = entry.cloned(start: entry.start, end: firstEnd)
        entries.insert(entry.cloned(start: at, end: entry.end), at: index + 1)
        status = at < frame
            ? "Split \(entry.name) at \(fmt(at)): the keyframe before the playhead (\(fmt(frame))), so nothing is re-encoded."
            : "Split \(entry.name) at \(fmt(at))."
        rebuild()
    }

    func trimStart() {
        guard let (piece, frame, index) = current() else { return }
        let entry = piece.entry
        let start = CutPlanner.resolveStart(piece.source, entry.mode, frame)
        guard start < piece.to else {
            status = "The start must be before the piece's end."
            return
        }
        guard start != piece.from else {
            status = CutPlanner.usesPrecise(entry, piece.source)
                ? "This piece already starts here."
                : "No keyframe between this piece's start and the playhead. Move to or past the next tick, or switch to Precise."
            return
        }
        pushUndo()
        playhead = piece.start // show the piece's new first frame
        entries[index].start = start <= piece.source.startTime ? nil : start
        status = start < frame
            ? "\(entry.name) now starts at \(fmt(start)): the keyframe before the playhead (\(fmt(frame))), so nothing is re-encoded."
            : "\(entry.name) now starts at \(fmt(start))."
        rebuild()
    }

    func trimEnd() {
        guard let (piece, frame, index) = current() else { return }
        let entry = piece.entry
        // The frame under the playhead is the last one kept.
        let end = CutPlanner.resolveEnd(piece.source, entry.mode, frame)
        let newTo = end ?? piece.source.end
        guard newTo > piece.from else {
            status = "The end must be after the piece's start."
            return
        }
        guard newTo < piece.to else {
            status = CutPlanner.usesPrecise(entry, piece.source)
                ? "This piece already ends here."
                : "The next keyframe is at or past this piece's end, so a lossless end here keeps the whole piece. "
                    + "Switch to Precise to cut on this frame."
            return
        }
        pushUndo()
        playhead = piece.start + (newTo - piece.from) - MediaTime(ticks: 1) // show the new last frame
        entries[index].end = end
        let exact = CutPlanner.frame(after: frame, in: piece.source)
        status = newTo > exact
            ? "\(entry.name) now ends at \(fmt(newTo)): the next keyframe after the playhead (\(fmt(frame))), so nothing is re-encoded."
            : "\(entry.name) now ends after \(fmt(frame))."
        rebuild()
    }

    func deletePiece() {
        guard let (piece, _, index) = current() else { return }
        pushUndo()
        playhead = piece.start // the next piece moves up to here
        entries.remove(at: index)
        status = "Deleted a \(fmt(piece.length)) piece of \(piece.entry.name)."
        entriesChanged()
    }

    func resetPiece() {
        guard let (piece, frame, index) = current(), piece.entry.isTrimmed else { return }
        pushUndo()
        playhead = piece.start + (frame - piece.source.startTime) // stay on the same source frame
        entries[index].start = nil
        entries[index].end = nil
        status = "\(piece.entry.name): trims removed from this piece."
        rebuild()
    }

    /// The cut mode of the piece under the playhead.
    var currentMode: CutMode {
        guard let piece = currentPiece else { return .snap }
        return CutPlanner.usesPrecise(piece.entry, piece.source) ? .precise : .snap
    }

    func setMode(_ mode: CutMode) {
        guard let (piece, _, index) = current(), piece.entry.mode != mode else { return }
        let source = piece.source
        pushUndo()
        entries[index].mode = mode
        if mode == .snap {
            // Make existing cut points lossless: the start moves back, the end forward.
            if let start = entries[index].start {
                let snapped = CutPlanner.snapStart(source, start)
                entries[index].start = snapped > source.startTime ? snapped : nil
            }
            if let end = entries[index].end { entries[index].end = CutPlanner.snapEnd(source, end) }
        }
        playhead = piece.start
        rebuild()
        status = mode == .snap
            ? "\(piece.entry.name): Snap. Cut points are on keyframes; nothing will be re-encoded."
            : "\(piece.entry.name): Precise. New cut points go on the exact frame."
    }

    private func pushUndo() {
        undoStack.append((entries, playhead))
    }

    func undo() {
        guard canUndo, let (saved, savedPlayhead) = undoStack.popLast() else { return }
        pause()
        entries = saved
        playhead = savedPlayhead
        probeNewSources()
        rebuild()
        status = "Undone."
    }

    // MARK: Combining

    func combine() {
        if isCombining {
            combineTask?.cancel()
            return
        }
        guard !entries.isEmpty else { return }
        pause()
        if let incompatibility {
            alert = AlertItem(title: "Clips don't match",
                              message: incompatibility + "\n\nRemove the clip, or convert it to match the others first.")
            return
        }

        let panel = NSSavePanel()
        panel.title = "Save Combined Video"
        panel.nameFieldStringValue = "combined_video.\(outputFormat.fileExtension)"
        panel.allowedContentTypes = [UTType(filenameExtension: outputFormat.fileExtension) ?? .movie]
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let url = panel.url else { return }

        isCombining = true
        progress = 0
        let entries = entries
        let method = needsReencoding ? preciseMethod : .full
        combineTask = Task {
            defer {
                isCombining = false
                progress = 0
                combineTask = nil
            }
            do {
                try await combiner.combine(entries, output: url.path, method: method) { value in
                    Task { @MainActor in self.progress = value }
                }
                alert = AlertItem(title: "Videos combined", message: "Saved \(url.lastPathComponent).", revealURL: url)
                undoStack.removeAll()
                self.entries.removeAll()
                status = ""
                entriesChanged()
            } catch is CancellationError {
                status = "Combine cancelled. No file was changed."
            } catch {
                alert = AlertItem(title: "Couldn't combine the videos", message: error.localizedDescription)
            }
        }
    }

    func cancelCombine() {
        combineTask?.cancel()
    }
}
