import SwiftUI
import VideoCombinerCore

/// The clip list: the timeline's order. Selection follows the playhead; selecting a clip moves the playhead there.
struct ClipListView: View {
    @Bindable var model: EditorModel
    @State private var isTargeted = false

    var body: some View {
        VStack(spacing: 0) {
            List(selection: selection) {
                ForEach(model.entries) { entry in
                    ClipRow(model: model, entry: entry)
                        .tag(entry.id)
                        .contextMenu { menu(for: entry) }
                }
                .onMove { model.move(fromOffsets: $0, toOffset: $1) }
            }
            .disabled(model.isCombining)
            .overlay {
                if model.entries.isEmpty {
                    ContentUnavailableView("Drop Videos Here", systemImage: "square.and.arrow.down",
                                           description: Text("MP4, MOV, MKV, WebM or AVI"))
                }
            }
            .overlay {
                if isTargeted { RoundedRectangle(cornerRadius: 8).stroke(.tint, lineWidth: 3).padding(4) }
            }
            .onDrop(of: [.fileURL], isTargeted: $isTargeted) { providers in
                loadDroppedFiles(providers)
                return true
            }

            Divider()
            ExportPanel(model: model)
                .padding()
        }
    }

    private var selection: Binding<ClipEntry.ID?> {
        Binding(get: { model.currentPiece?.entry.id }, set: { id in if let id { model.seek(toEntry: id) } })
    }

    @ViewBuilder private func menu(for entry: ClipEntry) -> some View {
        let index = model.entries.firstIndex(where: { $0.id == entry.id }) ?? 0
        Button("Move Up") { model.move(entry.id, by: -1) }.disabled(index == 0)
        Button("Move Down") { model.move(entry.id, by: 1) }.disabled(index == model.entries.count - 1)
        Divider()
        Button("Show in Finder") {
            NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: entry.filePath)])
        }
        Divider()
        Button("Remove", role: .destructive) { model.remove(entry.id) }
    }

    private func loadDroppedFiles(_ providers: [NSItemProvider]) {
        Task {
            var paths: [String] = []
            for provider in providers {
                if let url = try? await provider.loadItem(forTypeIdentifier: "public.file-url") as? Data,
                   let fileURL = URL(dataRepresentation: url, relativeTo: nil) {
                    paths.append(fileURL.path)
                }
            }
            model.addFiles(paths)
        }
    }
}

struct ClipRow: View {
    let model: EditorModel
    let entry: ClipEntry

    var body: some View {
        HStack(spacing: 8) {
            RoundedRectangle(cornerRadius: 3)
                .fill(TimelineStrip.color(model.colorIndex(for: entry.filePath)))
                .frame(width: 6, height: 28)
            VStack(alignment: .leading, spacing: 1) {
                Text(entry.name).lineLimit(1).truncationMode(.middle)
                if let range = entry.rangeText {
                    Text(range).font(.caption.monospacedDigit()).foregroundStyle(.secondary).lineLimit(1)
                }
            }
            Spacer(minLength: 4)
            statusIcon
            Button("Remove", systemImage: "xmark.circle.fill") { model.remove(entry.id) }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .foregroundStyle(.secondary)
                .help("Remove")
        }
        .help(entry.filePath + (entry.rangeText.map { "\n" + $0 } ?? ""))
    }

    @ViewBuilder private var statusIcon: some View {
        if let error = model.probeErrors[entry.filePath] {
            Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.red).help(error)
        } else if let source = model.sources[entry.filePath] {
            if model.isMismatched(source) {
                Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                    .help("Doesn't match the first clip (\(source.formatSummary)), so it can't be joined losslessly.")
            }
        } else {
            ProgressView().controlSize(.mini)
        }
    }
}

/// Output format, how Precise cuts are exported, and progress.
struct ExportPanel: View {
    @Bindable var model: EditorModel

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Picker("Format", selection: $model.outputFormat) {
                ForEach(OutputFormat.all) { Text($0.label).tag($0) }
            }
            .help("Container of the combined file. Only MOV keeps every track, the timecode and camera metadata.")

            if model.needsReencoding {
                VStack(alignment: .leading, spacing: 4) {
                    Text("Precise cuts need re-encoding:").font(.callout.weight(.semibold))
                    Picker("Export", selection: $model.preciseMethod) {
                        Text("Full: most compatible, slower").tag(PreciseMethod.full)
                        Text("Fast: re-encode only near cuts").tag(PreciseMethod.fast)
                            .selectionDisabled(model.fastUnavailableReason != nil)
                    }
                    .pickerStyle(.radioGroup)
                    .labelsHidden()
                    Text(model.exportNote).font(.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            if model.isCombining {
                VStack(alignment: .leading, spacing: 4) {
                    ProgressView(value: model.progress, total: 100)
                    Text(String(format: "Processing: %.2f%%", model.progress))
                        .font(.caption.monospacedDigit()).foregroundStyle(.secondary)
                }
            }

            Button {
                model.combine()
            } label: {
                Text(model.isCombining ? "Cancel" : "Combine Videos…").frame(maxWidth: .infinity)
            }
            .controlSize(.large)
            .buttonStyle(.borderedProminent)
            .tint(model.isCombining ? .red : .accentColor)
            .disabled(model.entries.isEmpty)
        }
    }
}
