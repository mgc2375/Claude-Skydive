// The gesture training window: the webcam with the tracked hand drawn on it,
// what to do next, and how each gesture is coming along. The tracker process
// (skydived) does the recognizing; this only shows it. The camera picture here
// is this Mac's own preview and is never saved or sent.

import AVFoundation
import SwiftUI

/// What the tracker sees right now. Apart from HandControl because it changes
/// with every camera frame, and only the training window should redraw for it.
@MainActor
final class HandView: ObservableObject {
    /// 21 points as fractions of the camera picture, not mirrored; empty without a hand.
    @Published var points: [CGPoint] = []
    @Published var sees: String?
}

struct GestureInfo: Identifiable {
    let id: String, icon: String, name: String, how: String, does: String

    static let all: [GestureInfo] = [
        .init(id: "palm", icon: "✋", name: "Open palm", how: "Open hand, fingers straight and spread.", does: "Pause or resume agents"),
        .init(id: "relaxed", icon: "🫳", name: "Relaxed", how: "Let your hand hang loose, the way it is when you are only moving the pointer.", does: "Only moves the pointer"),
        .init(id: "two", icon: "✌️", name: "Two fingers", how: "Index and middle finger up, the other two folded in.", does: "Points (scrolls the sweeping pointer)"),
        .init(id: "point", icon: "☝️", name: "Point", how: "Only your index finger up.", does: "Show Claude a spot"),
        .init(id: "fist", icon: "✊", name: "Fist", how: "Close your hand.", does: "Emergency stop"),
        .init(id: "rock", icon: "🤘", name: "Rock sign", how: "Index and little finger up, the middle two folded.", does: "Turns touch on"),
        .init(id: "pinch", icon: "👌", name: "Pinch", how: "Touch thumb and index finger together and hold.", does: "Touch: tap, scroll, drag"),
        .init(id: "pinch-middle", icon: "🤏", name: "Middle pinch", how: "Touch thumb and middle finger together and hold.", does: "Right click (draws with the laser on)"),
    ]
    static func of(_ id: String?) -> GestureInfo? { all.first { $0.id == id } }
}

struct TrainingView: View {
    @ObservedObject var hands: HandControl

    var body: some View {
        HStack(alignment: .top, spacing: 16) {
            VStack(alignment: .leading, spacing: 12) {
                CameraWithHand(view: hands.view)
                    .frame(width: 560, height: 420)
                    .clipShape(RoundedRectangle(cornerRadius: 10))
                prompt
                Spacer(minLength: 0)
            }
            .frame(width: 560)
            VStack(alignment: .leading, spacing: 4) {
                ForEach(GestureInfo.all) { row($0) }
                Spacer(minLength: 0)
            }
            .frame(width: 270)
        }
        .padding(16)
        .frame(width: 878, height: 620)
    }

    // MARK: What to do now

    @ViewBuilder private var prompt: some View {
        if !hands.isOn {
            Text("Hand control is off").font(.title2)
            Text(hands.isError ? hands.status : "The trainer uses the same webcam tracking.").foregroundStyle(.secondary)
            Button("Turn on") { hands.start() }
        } else if let c = hands.calibration {
            step(title: "First, your hand: \(c.title)", say: c.say, progress: c.progress, recording: true,
                 hand: c.hand, count: "Part 1 of 2 · \(c.step) of \(c.of)")
        } else if let t = hands.training, let g = GestureInfo.of(t.gesture) {
            step(title: "\(g.icon)  \(g.name)",
                 say: t.recording ? "Hold it, and move and tilt your hand a little." : g.how + (t.again ? " (Once more: the last one looked different.)" : ""),
                 progress: t.progress, recording: t.recording, hand: t.hand,
                 count: "Part 2 of 2 · \(t.number + 1) of \(t.of)")
        } else if hands.practising {
            Practice(view: hands.view, did: hands.did)
            HStack {
                Button("Stop practising") { hands.practise(false) }
                Button("Train again") { hands.train() }
            }
        } else if hands.scores.isEmpty {
            Text("Teach it your gestures").font(.title2)
            Text("You do each gesture a few times in a mixed order, about two minutes in all. Hold each one while the bar fills, and move your hand around a little so it learns more than one angle. Nothing is clicked while it runs.")
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            Button("Start training") { hands.train() }.keyboardShortcut(.defaultAction)
        } else {
            let weak = hands.scores.filter { !$0.used }
            Text(weak.isEmpty ? "Your gestures are learned and in use" : "Learned, with \(weak.count) to work on").font(.title2)
            Text(weak.isEmpty ? "Practise to see what it makes of your hand. Nothing is clicked."
                 : "The ones marked orange were too easy to mix up, so the built-in rules still decide those. Train again and make them more different.")
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("Practise") { hands.practise(true) }.keyboardShortcut(.defaultAction)
                Button("Train again") { hands.train() }
            }
        }
    }

    private func step(title: String, say: String, progress: Double, recording: Bool, hand: Bool, count: String) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(title).font(.title)
                Spacer()
                Button("Cancel") { hands.cancelCalibration() }
            }
            Text(say).font(.title3).fixedSize(horizontal: false, vertical: true)
            ProgressView(value: min(max(progress, 0), 1)).tint(recording ? .green : .gray)
            HStack {
                Text(hand ? (recording ? "Recording" : "Get ready") : "Show your hand to the webcam")
                    .foregroundStyle(hand ? (recording ? Color.green : .secondary) : .orange)
                Spacer()
                Text(count).foregroundStyle(.secondary)
            }
            .font(.callout)
        }
    }

    // MARK: The gestures

    private func row(_ g: GestureInfo) -> some View {
        let now = hands.training?.gesture == g.id
        let score = hands.scores.first { $0.id == g.id }
        return HStack(spacing: 10) {
            Text(g.icon).font(.title)
            VStack(alignment: .leading, spacing: 2) {
                Text(g.name).font(.headline)
                Text(g.does).font(.caption).foregroundStyle(.secondary)
                if hands.training == nil, let like = GestureInfo.of(score?.like), score?.used == false {
                    Text("Looks like \(like.name.lowercased())").font(.caption).foregroundStyle(.orange)
                }
            }
            Spacer()
            if let t = hands.training {
                HStack(spacing: 3) {
                    ForEach(0..<4, id: \.self) { i in
                        Circle().fill(i < t.reps[g.id] ?? 0 ? Color.green : .secondary.opacity(0.25)).frame(width: 8, height: 8)
                    }
                }
            } else if let score {
                Text("\(Int((score.right * 100).rounded()))%")
                    .font(.system(.body, design: .monospaced))
                    .foregroundStyle(score.used ? Color.green : .orange)
            }
        }
        .padding(8)
        .background(now ? Color.accentColor.opacity(0.18) : .clear, in: RoundedRectangle(cornerRadius: 8))
    }
}

/// What it sees and what that would have done, live.
private struct Practice: View {
    @ObservedObject var view: HandView
    let did: String

    var body: some View {
        let g = GestureInfo.of(view.sees)
        VStack(alignment: .leading, spacing: 4) {
            Text(view.points.isEmpty ? "Show your hand" : g.map { "\($0.icon)  \($0.name)" } ?? "No gesture").font(.title)
            Text(did.isEmpty ? "Try your gestures. Nothing is clicked." : "Last action: \(did)").foregroundStyle(.secondary)
        }
    }
}

private struct CameraWithHand: View {
    @ObservedObject var view: HandView

    /// MediaPipe's 21 points, finger by finger from the wrist.
    private static let bones = [[0, 1, 2, 3, 4], [0, 5, 6, 7, 8], [9, 10, 11, 12], [13, 14, 15, 16], [0, 17, 18, 19, 20], [5, 9, 13, 17]]

    var body: some View {
        ZStack {
            Color.black
            CameraPreview()
            Canvas { context, size in
                guard view.points.count == 21 else { return }
                let p = view.points.map { CGPoint(x: (1 - $0.x) * size.width, y: $0.y * size.height) }
                for bone in Self.bones {
                    var path = Path()
                    path.addLines(bone.map { p[$0] })
                    context.stroke(path, with: .color(.cyan), style: StrokeStyle(lineWidth: 3, lineCap: .round, lineJoin: .round))
                }
                for (i, at) in p.enumerated() {
                    let r: CGFloat = [4, 8, 12, 16, 20].contains(i) ? 6 : 4
                    context.fill(Path(ellipseIn: CGRect(x: at.x - r, y: at.y - r, width: 2 * r, height: 2 * r)), with: .color(.white))
                }
            }
        }
    }
}

/// The webcam, mirrored. The same 640×480 the tracker uses, so the drawn hand lines up.
private struct CameraPreview: NSViewRepresentable {
    final class Preview: NSView {
        let session = AVCaptureSession()
        private let queue = DispatchQueue(label: "training camera")

        init() {
            super.init(frame: .zero)
            wantsLayer = true
            let layer = AVCaptureVideoPreviewLayer(session: session)
            layer.videoGravity = .resize
            self.layer = layer
            let session = self.session
            queue.async {
                guard let camera = AVCaptureDevice.default(for: .video),
                      let input = try? AVCaptureDeviceInput(device: camera), session.canAddInput(input) else { return }
                session.sessionPreset = .vga640x480
                session.addInput(input)
                session.startRunning()
                DispatchQueue.main.async {
                    if let c = layer.connection, c.isVideoMirroringSupported {
                        c.automaticallyAdjustsVideoMirroring = false
                        c.isVideoMirrored = true
                    }
                }
            }
        }
        required init?(coder: NSCoder) { nil }

        func stop() {
            let session = self.session
            queue.async { session.stopRunning() }
        }
    }

    func makeNSView(context: Context) -> Preview { Preview() }
    func updateNSView(_ view: Preview, context: Context) {}
    static func dismantleNSView(_ view: Preview, coordinator: ()) { view.stop() }
}
