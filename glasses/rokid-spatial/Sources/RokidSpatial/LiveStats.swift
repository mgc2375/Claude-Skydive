// The numbers that move every second, apart from the settings they sit among.
//
// SwiftUI rebuilds and lays out every view that watches an object whenever
// that object publishes. On the controller, one changing frame count laid out
// the whole settings page: half of the main thread, once a second, even with
// the window closed. Here only the line showing the number is rebuilt.

import Foundation
import SwiftUI

@MainActor
final class LiveStats: ObservableObject {
    struct Session: Equatable {
        var sampleRate = 0, yaw: Float = 0, pixelScale: Float = 0, renderFPS = 0, longFrames = 0
    }
    @Published private(set) var session = Session()
    func set(_ new: Session) { if new != session { session = new } }
}

/// One line of text that changes often.
@MainActor
final class LiveLine: ObservableObject {
    @Published private(set) var text = ""
    func set(_ new: String) { if new != text { text = new } }
}

struct SessionStatsView: View {
    @ObservedObject var stats: LiveStats
    var body: some View {
        let s = stats.session
        Text(String(format: "%d Hz · yaw %+.1f° · sharp %.2f× · %d fps (%d slow)",
                    s.sampleRate, s.yaw, s.pixelScale, s.renderFPS, s.longFrames))
            .font(.system(.caption2, design: .monospaced))
            .foregroundStyle(s.pixelScale < 0.95 || s.longFrames > 6 ? Color.orange : .secondary)
    }
}

struct LiveLineView: View {
    @ObservedObject var line: LiveLine
    var body: some View {
        Text(line.text)
            .font(.caption2)
            .foregroundStyle(.secondary)
            .fixedSize(horizontal: false, vertical: true)
    }
}
