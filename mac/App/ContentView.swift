import AVKit
import SwiftUI
import VideoCombinerCore

struct ContentView: View {
    @Bindable var model: EditorModel

    var body: some View {
        NavigationSplitView {
            ClipListView(model: model)
                .navigationSplitViewColumnWidth(min: 260, ideal: 320, max: 480)
        } detail: {
            EditorView(model: model)
        }
        .toolbar {
            ToolbarItem(placement: .navigation) {
                Button("Add Clips", systemImage: "plus") { model.showAddPanel() }
                    .help("Add videos to the timeline (⌘O)")
                    .disabled(model.isCombining)
            }
            ToolbarItem(placement: .primaryAction) {
                if model.isCombining {
                    Button("Cancel", systemImage: "xmark.circle") { model.cancelCombine() }
                        .help("Stop combining; no file is changed")
                } else {
                    Button("Combine", systemImage: "square.and.arrow.down.on.square") { model.combine() }
                        .help("Join the timeline into one file (⌘E)")
                        .disabled(model.entries.isEmpty)
                }
            }
        }
        .alert(item: $model.alert) { alert in
            if let url = alert.revealURL {
                Alert(title: Text(alert.title), message: Text(alert.message),
                      primaryButton: .default(Text("Show in Finder")) {
                          NSWorkspace.shared.activateFileViewerSelecting([url])
                      },
                      secondaryButton: .cancel(Text("OK")))
            } else {
                Alert(title: Text(alert.title), message: Text(alert.message))
            }
        }
    }
}

/// Player, timeline and editing controls.
struct EditorView: View {
    @Bindable var model: EditorModel

    var body: some View {
        VStack(spacing: 10) {
            PlayerSurface(player: model.player.player)
                .overlay { previewOverlay }
                .clipShape(.rect(cornerRadius: 6))
                .frame(maxWidth: .infinity, maxHeight: .infinity)

            HStack {
                Text(model.status)
                    .foregroundStyle(model.incompatibility != nil && model.status.hasPrefix("Can't") ? .red : .secondary)
                    .lineLimit(2)
                    .truncationMode(.tail)
                    .textSelection(.enabled)
                Spacer()
                if let piece = model.currentPiece, let index = model.currentIndex {
                    Text("Piece \(index + 1)/\(model.timeline!.pieces.count): \(piece.entry.name) @ "
                        + TimeFormat.precise(piece.toSource(model.playhead)))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
            }
            .font(.callout)

            TimelineStrip(model: model)
            TransportBar(model: model)
            EditBar(model: model)
        }
        .padding()
    }

    @ViewBuilder private var previewOverlay: some View {
        if model.entries.isEmpty {
            ContentUnavailableView("No Clips", systemImage: "film.stack",
                                   description: Text("Drop videos on the list, or click + to add them."))
                .foregroundStyle(.white)
        } else if let placeholder = model.placeholder {
            VStack(spacing: 8) {
                if !placeholder.hasPrefix("Can't") { ProgressView().controlSize(.small) }
                Text(placeholder).multilineTextAlignment(.center)
            }
            .foregroundStyle(.white.opacity(0.85))
            .padding()
        }
    }
}

/// AVKit's player view without its own controls: the timeline below drives it.
struct PlayerSurface: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> AVPlayerView {
        let view = AVPlayerView()
        view.controlsStyle = .none
        view.videoGravity = .resizeAspect
        view.player = player
        view.wantsLayer = true
        view.layer?.backgroundColor = NSColor.black.cgColor
        return view
    }

    func updateNSView(_ view: AVPlayerView, context: Context) {
        if view.player !== player { view.player = player }
    }
}

struct TransportBar: View {
    @Bindable var model: EditorModel

    var body: some View {
        HStack(spacing: 6) {
            Group {
                Button("Previous Keyframe", systemImage: "backward.end.alt") { model.stepKeyframe(forward: false) }
                    .help("Previous keyframe (⇧←)")
                Button("Previous Frame", systemImage: "backward.frame") { model.stepFrame(forward: false) }
                    .help("Previous frame (←)")
                Button(model.isPlaying ? "Pause" : "Play", systemImage: model.isPlaying ? "pause.fill" : "play.fill") {
                    model.togglePlay()
                }
                .help("Play / pause (Space)")
                .frame(width: 28)
                Button("Next Frame", systemImage: "forward.frame") { model.stepFrame(forward: true) }
                    .help("Next frame (→)")
                Button("Next Keyframe", systemImage: "forward.end.alt") { model.stepKeyframe(forward: true) }
                    .help("Next keyframe (⇧→)")
            }
            .labelStyle(.iconOnly)
            .buttonStyle(.borderless)
            .font(.title3)
            .disabled(!model.canEdit)

            Text(TimeFormat.precise(model.playhead) + " / " + TimeFormat.short(model.timeline?.length ?? .zero))
                .font(.body.monospacedDigit())
                .padding(.leading, 8)

            Spacer()

            Image(systemName: "speaker.wave.2").foregroundStyle(.secondary)
            Slider(value: Binding(get: { model.player.volume }, set: { model.player.volume = $0 }), in: 0...1)
                .frame(width: 110)
                .help("Volume")
        }
    }
}

struct EditBar: View {
    @Bindable var model: EditorModel

    var body: some View {
        HStack(spacing: 8) {
            Group {
                Button("Split", systemImage: "scissors") { model.split() }
                    .help("Split the piece under the playhead (S)")
                Button("Trim Start", systemImage: "arrow.right.to.line") { model.trimStart() }
                    .help("Cut away this piece's frames before the playhead (I)")
                Button("Trim End", systemImage: "arrow.left.to.line") { model.trimEnd() }
                    .help("Cut away this piece's frames after the playhead (O)")
                Button("Delete", systemImage: "trash") { model.deletePiece() }
                    .help("Remove the piece under the playhead (Delete)")
                Button("Reset", systemImage: "arrow.uturn.backward.circle") { model.resetPiece() }
                    .help("Remove this piece's trims (keeps its splits)")
                    .disabled(model.currentPiece?.entry.isTrimmed != true)
            }
            .disabled(!model.canEdit)

            Button("Undo", systemImage: "arrow.uturn.backward") { model.undo() }
                .help("Undo the last edit (⌘Z)")
                .disabled(!model.canUndo)

            Spacer(minLength: 16)

            Picker("Cuts", selection: Binding(get: { model.currentMode }, set: { model.setMode($0) })) {
                Text("Snap").tag(CutMode.snap)
                Text("Precise").tag(CutMode.precise)
            }
            .pickerStyle(.segmented)
            .fixedSize()
            .disabled(!model.canEdit || model.currentPiece?.source.preciseUnavailableReason != nil)
            .help(model.currentPiece?.source.preciseUnavailableReason
                ?? "Snap cuts on keyframes without re-encoding (ticks on the timeline). Precise cuts on the exact frame.")
        }
        .controlSize(.regular)
    }
}
