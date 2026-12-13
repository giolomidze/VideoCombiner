import SwiftUI
import VideoCombinerCore

@main
struct VideoCombinerApp: App {
    @NSApplicationDelegateAdaptor private var appDelegate: AppDelegate

    var body: some Scene {
        Window("Video Combiner", id: "main") {
            ContentView(model: appDelegate.model)
                .frame(minWidth: 900, minHeight: 560)
        }
        .defaultSize(width: 1200, height: 760)
        .commands { EditorCommands(model: appDelegate.model) }
    }
}

/// Owns the editor, so files opened at launch (before the window exists) aren't lost.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    let model = EditorModel()

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    func applicationWillTerminate(_ notification: Notification) {
        model.cancelCombine()
        model.player.cleanUp()
    }

    /// Files opened from Finder ("Open With") or dropped on the Dock icon are added like dropped files.
    func application(_ application: NSApplication, open urls: [URL]) {
        model.addFiles(urls.map(\.path))
    }
}

/// Menu commands; single-key shortcuts match the Windows app (Space, ←/→, S, I, O, Delete).
struct EditorCommands: Commands {
    let model: EditorModel

    var body: some Commands {
        CommandGroup(replacing: .newItem) {
            Button("Add Clips…") { model.showAddPanel() }
                .keyboardShortcut("o")
                .disabled(model.isCombining)
            Button(model.isCombining ? "Cancel Combine" : "Combine…") { model.combine() }
                .keyboardShortcut("e")
                .disabled(model.entries.isEmpty)
        }
        CommandGroup(replacing: .undoRedo) {
            Button("Undo") { model.undo() }
                .keyboardShortcut("z")
                .disabled(!model.canUndo)
        }
        CommandMenu("Clip") {
            Group {
            Button("Split at Playhead") { model.split() }.keyboardShortcut("s", modifiers: [])
            Button("Trim Start to Playhead") { model.trimStart() }.keyboardShortcut("i", modifiers: [])
            Button("Trim End to Playhead") { model.trimEnd() }.keyboardShortcut("o", modifiers: [])
            Divider()
            Button("Delete Piece") { model.deletePiece() }.keyboardShortcut(.delete, modifiers: [])
            Button("Reset Piece") { model.resetPiece() }
            Divider()
            Picker("Cuts", selection: Binding(get: { model.currentMode }, set: { model.setMode($0) })) {
                Text("Snap (Lossless)").tag(CutMode.snap)
                Text("Precise").tag(CutMode.precise)
            }
            .disabled(model.currentPiece?.source.preciseUnavailableReason != nil)
            }
            .disabled(!model.canEdit)
        }
        CommandMenu("Playback") {
            Group {
            Button(model.isPlaying ? "Pause" : "Play") { model.togglePlay() }.keyboardShortcut(.space, modifiers: [])
            Divider()
            Button("Previous Frame") { model.stepFrame(forward: false) }.keyboardShortcut(.leftArrow, modifiers: [])
            Button("Next Frame") { model.stepFrame(forward: true) }.keyboardShortcut(.rightArrow, modifiers: [])
            Button("Previous Keyframe") { model.stepKeyframe(forward: false) }.keyboardShortcut(.leftArrow, modifiers: .shift)
            Button("Next Keyframe") { model.stepKeyframe(forward: true) }.keyboardShortcut(.rightArrow, modifiers: .shift)
            }
            .disabled(!model.canEdit)
        }
    }
}
