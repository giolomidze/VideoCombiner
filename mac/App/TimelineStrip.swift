import SwiftUI
import VideoCombinerCore

/// The timeline: one block per piece (pieces of a file share a color; clips that don't match are red), a gap at every
/// cut, keyframe ticks (where lossless cuts can go) and the playhead. Press or drag anywhere to move the playhead.
struct TimelineStrip: View {
    let model: EditorModel

    static let palette: [Color] = [
        Color(red: 0.36, green: 0.58, blue: 0.86), Color(red: 0.42, green: 0.70, blue: 0.42),
        Color(red: 0.90, green: 0.62, blue: 0.28), Color(red: 0.64, green: 0.48, blue: 0.82),
        Color(red: 0.30, green: 0.68, blue: 0.70),
    ]

    static func color(_ index: Int) -> Color { palette[index % palette.count] }

    var body: some View {
        GeometryReader { geometry in
            let width = geometry.size.width
            ZStack(alignment: .topLeading) {
                RoundedRectangle(cornerRadius: 6).fill(.quaternary)
                if let timeline = model.timeline, timeline.length > .zero {
                    pieces(timeline, width: width)
                    ticks(timeline, width: width)
                    playhead(timeline, width: width)
                }
            }
            .contentShape(.rect)
            .gesture(DragGesture(minimumDistance: 0)
                .onChanged { model.scrub(toFraction: $0.location.x / max(width, 1)) }
                .onEnded { _ in model.endScrub() })
        }
        .frame(height: 62)
        .disabled(!model.canEdit)
        .accessibilityElement()
        .accessibilityLabel("Timeline")
        .accessibilityValue(TimeFormat.precise(model.playhead))
    }

    private func pieces(_ timeline: Timeline, width: Double) -> some View {
        let current = model.currentIndex
        return ForEach(Array(timeline.pieces.enumerated()), id: \.element.entry.id) { index, piece in
            let place = TimeFormat.place(start: piece.start, length: piece.length, scale: timeline.length, width: width)
            let mismatch = model.isMismatched(piece.source)
            let fill = mismatch ? Color.red.opacity(0.75) : Self.color(model.colorIndex(for: piece.source.filePath))
            VStack(alignment: .leading, spacing: 1) {
                Text(piece.entry.name).font(.caption.weight(.semibold)).lineLimit(1)
                Text("\(TimeFormat.precise(piece.from)) – \(TimeFormat.precise(piece.to))")
                    .font(.caption2.monospacedDigit()).opacity(0.85).lineLimit(1)
            }
            .foregroundStyle(.white)
            .padding(.horizontal, 5)
            .frame(width: max(place.width - 2, 0), height: 44, alignment: .leading)
            .background(fill, in: .rect(cornerRadius: 4))
            .overlay {
                if index == current { RoundedRectangle(cornerRadius: 4).stroke(Color.accentColor, lineWidth: 2.5) }
            }
            .clipped()
            .offset(x: place.x, y: 0)
            .help("\(piece.entry.name)\nSource \(TimeFormat.precise(piece.from)) – \(TimeFormat.precise(piece.to)) "
                + "(\(TimeFormat.precise(piece.length)))\n\(piece.source.formatSummary)"
                + (piece.entry.mode == .precise ? "\nPrecise cuts" : "")
                + (mismatch ? "\nDoesn't match the first clip, so it can't be joined losslessly." : ""))
        }
    }

    private func ticks(_ timeline: Timeline, width: Double) -> some View {
        Canvas { context, size in
            var path = Path()
            for time in timeline.keyframeTimes() {
                let x = TimeFormat.place(start: time, length: .zero, scale: timeline.length, width: size.width).x
                path.move(to: CGPoint(x: x, y: 0))
                path.addLine(to: CGPoint(x: x, y: size.height))
            }
            context.stroke(path, with: .color(.secondary), lineWidth: 1)
        }
        .frame(height: 10)
        .offset(y: 50)
        .allowsHitTesting(false)
        .help("Keyframes: lossless (Snap) cuts land on these")
    }

    private func playhead(_ timeline: Timeline, width: Double) -> some View {
        let x = TimeFormat.place(start: model.playhead, length: .zero, scale: timeline.length, width: width).x
        return Rectangle()
            .fill(.red)
            .frame(width: 2, height: 62)
            .offset(x: x - 1)
            .allowsHitTesting(false)
    }
}
