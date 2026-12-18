// Hand control: Claude-Skydive's tracker, carried inside this app and run by it.
//
// The tracker (webcam, hands, head) and, when the hand drives this Mac, the
// receiver that moves the pointer are child processes. Each lives exactly as
// long as we hold its stdin: quit or crash, and they let go of the mouse and
// exit. Settings go down as JSON lines; news comes back as "@{...}" lines.
// As children of a signed app they use this app's permissions, so there is one
// entry in System Settings rather than one per terminal.

import AppKit
import ApplicationServices
import AVFoundation
import Foundation

@MainActor
final class HandControl: ObservableObject {
    enum Target: String, CaseIterable, Identifiable {
        case thisMac, officePC
        var id: String { rawValue }
        var label: String { self == .thisMac ? "This Mac" : "Office PC" }
    }

    struct Calibration {
        var step: Int, of: Int
        var title: String, say: String
        var progress: Double
        var hand: Bool, done: Bool
    }

    struct Training {
        var gesture: String, recording: Bool, progress: Double
        var number: Int, of: Int, reps: [String: Int], again: Bool, hand: Bool
    }

    struct Score: Identifiable {
        let id: String, right: Double, like: String?, used: Bool
    }

    @Published var target: Target = .thisMac { didSet { save(target.rawValue, "handTarget") } }
    /// wss://relay or host[:port] of the office PC.
    @Published var address = "" { didSet { save(address, "handAddress") } }
    @Published var code = "" { didSet { save(code, "handCode") } }
    @Published var relayToken = "" { didSet { save(relayToken, "handRelayToken") } }
    @Published var speed: Float = 1 { didSet { save(speed, "handSpeed"); tune() } }
    @Published var acceleration: Float = 0.5 { didSet { save(acceleration, "handAcceleration"); tune() } }
    @Published var steadiness: Float = 0.5 { didSet { save(steadiness, "handSteadiness"); tune() } }

    @Published var scroll: Float = 1 { didSet { save(scroll, "handScroll"); tune() } }

    /// Hold the talk key and speak: typed where the hand works (this Mac or the office PC). Takes a restart.
    @Published var voice = true {
        didSet {
            guard voice != oldValue else { return }
            save(voice, "handVoice")
            if isOn { restart() } else { voiceNote = "" }
        }
    }
    /// How voice is doing, in words; empty when there is nothing to say.
    @Published private(set) var voiceNote = ""
    @Published private(set) var voiceIsError = false
    /// What voice needs to run, once the microphone is allowed and a key was found.
    private var voiceEnv: [String: String]?

    @Published private(set) var isOn = false
    @Published private(set) var status = "Off"
    /// Connection, hand and frame rate, every second while tracking runs (then shown instead of `status`).
    let live = LiveLine()
    @Published private(set) var isRunning = false
    @Published private(set) var isError = false
    @Published private(set) var laser = false
    /// Moving this Mac's pointer needs Accessibility; macOS only lets the person turn it on.
    @Published private(set) var needsAccessibility = false
    private var accessWatch: Timer?
    @Published private(set) var calibration: Calibration?
    @Published private(set) var training: Training?
    @Published private(set) var practising = false
    /// The last thing a practised gesture would have done.
    @Published private(set) var did = ""
    /// How well each trained gesture is told apart; empty without a trained model.
    @Published private(set) var scores: [Score] = []
    let view = HandView()
    /// Set by the app: shows the training window.
    var openTraining: () -> Void = {}

    private var tracker: Child?
    private var receiver: Child?
    /// Bumped on every start and stop, so a late message from an old run is ignored.
    private var run = 0
    private var states = 0

    private static var folder: URL? {
        Bundle.main.resourceURL?.appendingPathComponent("skydive")
    }
    static var isBundled: Bool {
        folder.map { FileManager.default.isExecutableFile(atPath: $0.appendingPathComponent("skydived").path) } ?? false
    }

    init() {
        let d = UserDefaults.standard
        if let t = Target(rawValue: d.string(forKey: "handTarget") ?? "") { target = t }
        address = d.string(forKey: "handAddress") ?? ""
        code = d.string(forKey: "handCode") ?? ""
        relayToken = d.string(forKey: "handRelayToken") ?? ""
        if d.object(forKey: "handSpeed") != nil { speed = d.float(forKey: "handSpeed") }
        if d.object(forKey: "handAcceleration") != nil { acceleration = d.float(forKey: "handAcceleration") }
        if d.object(forKey: "handSteadiness") != nil { steadiness = d.float(forKey: "handSteadiness") }
        if d.object(forKey: "handScroll") != nil { scroll = d.float(forKey: "handScroll") }
        if d.object(forKey: "handVoice") != nil { voice = d.bool(forKey: "handVoice") }
    }

    private func save(_ value: Any, _ key: String) { UserDefaults.standard.set(value, forKey: key) }

    /// Back on at launch if it was on when the app last quit.
    func resume() {
        if UserDefaults.standard.bool(forKey: "handOn") { start() }
    }

    func start() {
        guard !isOn else { return }
        guard Self.isBundled else { return fail("This build has no hand tracker in it. Build it with Scripts/make-app.sh from the Claude-Skydive repo.") }
        if target == .officePC, address.isEmpty || code.isEmpty { return fail("Enter the office PC's address and pairing code first.") }
        isOn = true
        isError = false
        status = "Starting…"
        save(true, "handOn")
        run += 1
        let mine = run
        AVCaptureDevice.requestAccess(for: .video) { allowed in
            Task { @MainActor [weak self] in
                guard let self, self.run == mine else { return }
                guard allowed else { return self.fail("The camera is off for Rokid Spatial. Turn it on in System Settings → Privacy & Security → Camera, then switch this on again.") }
                await self.prepareVoice()
                guard self.run == mine else { return }
                self.launch()
            }
        }
    }

    /// The old receiver needs a moment to give up its port and lock.
    private func restart() {
        shutDown()
        let mine = run
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(2))
            if run == mine { start() }
        }
    }

    /// Ask for the microphone and find the NVIDIA key. Without either, the hands start without voice.
    private func prepareVoice() async {
        voiceEnv = nil
        voiceIsError = false
        voiceNote = ""
        guard voice else { return }
        guard await AVCaptureDevice.requestAccess(for: .audio) else {
            return voiceFailed("The microphone is off for Rokid Spatial. Turn it on in System Settings → Privacy & Security → Microphone, then switch voice off and on.")
        }
        if let key = await Self.speechKey() {
            voiceEnv = ["NVIDIA_API_KEY": key]
        } else if FileManager.default.fileExists(atPath: FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/ClaudeSkydive/nvidia.json").path) {
            voiceEnv = [:] // the tracker reads the key from there itself
        } else {
            voiceFailed("Voice needs an NVIDIA key: NVIDIA_API_KEY in your shell's profile, or api_key in nvidia.json.")
        }
    }

    private func voiceFailed(_ why: String) {
        voiceNote = why
        voiceIsError = true
        AppLog.append("voice: \(why)")
    }

    /// NVIDIA_API_KEY as a terminal would have it. An app opened from the Finder gets none of the shell's
    /// settings, so the person's own shell is asked. Passed on to the child, never saved or logged.
    private nonisolated static func speechKey() async -> String? {
        let name = "NVIDIA_API_KEY"
        if let key = ProcessInfo.processInfo.environment[name], !key.isEmpty { return key }
        return await withCheckedContinuation { done in
            DispatchQueue.global(qos: .userInitiated).async {
                let shell = Process(), output = Pipe()
                shell.executableURL = URL(fileURLWithPath: ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh")
                // Marked, because a profile may print things of its own.
                shell.arguments = ["-ilc", "printf '\\n<key:%s>\\n' \"$\(name)\""]
                shell.standardInput = FileHandle.nullDevice
                shell.standardOutput = output
                shell.standardError = FileHandle.nullDevice
                guard (try? shell.run()) != nil else { return done.resume(returning: nil) }
                // A profile that waits for something must not hold the hands up.
                DispatchQueue.global().asyncAfter(deadline: .now() + 8) { if shell.isRunning { shell.terminate() } }
                let text = String(decoding: output.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
                let line = text.split(separator: "\n").last { $0.hasPrefix("<key:") && $0.hasSuffix(">") }
                let key = line.map { String($0.dropFirst(5).dropLast()) } ?? ""
                done.resume(returning: key.isEmpty ? nil : key)
            }
        }
    }

    func stop() {
        save(false, "handOn")
        shutDown()
        status = "Off"
        isError = false
    }

    /// Quitting: let go, but remember it was on.
    func shutDown() {
        run += 1
        tracker?.close()
        receiver?.close()
        tracker = nil
        receiver = nil
        isOn = false
        isRunning = false
        laser = false
        needsAccessibility = false
        accessWatch?.invalidate()
        accessWatch = nil
        calibration = nil
        training = nil
        practising = false
        scores = []
        see([], nil)
    }

    func openAccessibilitySettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }

    /// The receiver sets itself up for what it was allowed at its start, so it is started again once allowed.
    private func watchAccessibility() {
        guard target == .thisMac, receiver != nil, !AXIsProcessTrusted() else { return }
        needsAccessibility = true
        accessWatch = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { _ in
            Task { @MainActor [weak self] in
                guard let self, self.needsAccessibility, AXIsProcessTrusted() else { return }
                AppLog.append("hands: accessibility allowed, restarting")
                self.shutDown()
                // The old receiver needs a moment to give up its port and lock.
                try? await Task.sleep(for: .seconds(2))
                self.start()
            }
        }
    }

    /// Touch (point with a fingertip) or the sweeping pointer. Touch again at the next start.
    func useTouch(_ on: Bool) {
        laser = on
        tracker?.send(["t": "laser", "on": on])
    }
    func train() {
        practising = false
        tracker?.send(["t": "train"])
    }
    func practise(_ on: Bool) {
        guard isOn else { return }
        practising = on
        did = ""
        see([], nil)
        tracker?.send(["t": "practice", "on": on])
    }
    /// The training window closed: back to working the pointer.
    func leaveTraining() {
        if calibration != nil || training != nil || practising { cancelCalibration() }
    }
    private func see(_ points: [CGPoint], _ gesture: String?) {
        view.points = points
        view.sees = gesture
    }
    func cancelCalibration() {
        tracker?.send(["t": "calibrate-cancel"])
        calibration = nil
        training = nil
        practising = false
        see([], nil)
    }
    func forgetCalibration() { tracker?.send(["t": "uncalibrate"]) }

    private func tune() {
        tracker?.send(["t": "tune", "speed": Double(speed), "acceleration": Double(acceleration),
                       "steadiness": Double(steadiness), "scroll": Double(scroll)])
    }

    private func fail(_ message: String) {
        shutDown()
        status = message
        isError = true
        AppLog.append("hands: \(message)")
    }

    private func launch() {
        guard let exe = Self.folder?.appendingPathComponent("skydived") else { return }
        do {
            if target == .thisMac {
                if Self.portTaken(7311) { startReceiverWhenFree(exe) } else { try startReceiver(exe) }
            }
            var env: [String: String] = [:]
            if target == .officePC {
                env["SKYDIVE_CODE"] = code
                if !relayToken.isEmpty { env["SKYDIVE_RELAY_TOKEN"] = relayToken }
                // Heard here, typed there.
                env.merge(voiceEnv ?? [:]) { $1 }
            }
            tracker = try child(exe, ["--gestures-send", target == .thisMac ? "127.0.0.1" : address, "--gaze", "--app",
                                      "--laser"] // the fingertip pointer, always: a stray rock sign must not outlast a restart
                                + (target == .officePC && voiceEnv != nil ? ["--voice"] : []),
                                name: "tracker", env: env)
            tune()
            watchAccessibility()
        } catch {
            fail("The hand tracker did not start: \(error.localizedDescription)")
        }
    }

    private func startReceiver(_ exe: URL) throws {
        receiver = try child(exe, ["--no-laya", "--gestures", "--app"] + (voiceEnv != nil ? ["--voice"] : []),
                             name: "receiver", env: voiceEnv ?? [:])
    }

    /// Something answers on the port already: one run by hand, or the last one still closing after a quick
    /// restart. Use it while it is there and take over when it goes, or nothing would move the pointer.
    private func startReceiverWhenFree(_ exe: URL) {
        let mine = run
        AppLog.append("hands: a receiver is already running; taking over when it ends")
        Task { @MainActor [weak self] in
            while true {
                try? await Task.sleep(for: .milliseconds(500))
                guard let self, self.run == mine, self.receiver == nil else { return }
                guard !Self.portTaken(7311) else { continue }
                do {
                    try self.startReceiver(exe)
                    self.watchAccessibility()
                } catch {
                    self.fail("The hand receiver did not start: \(error.localizedDescription)")
                }
                return
            }
        }
    }

    private func child(_ exe: URL, _ arguments: [String], name: String, env: [String: String] = [:]) throws -> Child {
        let mine = run
        return try Child(exe, arguments, env: env) { line in
            Task { @MainActor [weak self] in
                guard let self, self.run == mine else { return }
                self.heard(line, from: name)
            }
        } ended: { exitCode, last in
            Task { @MainActor [weak self] in
                guard let self, self.run == mine else { return }
                // An error it reported on the way out says more than its exit code.
                self.fail(self.isError ? self.status : "The \(name) stopped (\(exitCode)). \(last)")
            }
        }
    }

    private func heard(_ line: String, from name: String) {
        guard line.hasPrefix("@"), let data = line.dropFirst().data(using: .utf8),
              let m = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let t = m["t"] as? String else {
            AppLog.append("hands \(name): \(line)")
            if let off = line.range(of: "Voice is off: ") {
                voiceNote = "Voice is off: " + line[off.upperBound...]
                voiceIsError = true
            } else if let hold = line.range(of: "Voice: hold "), let key = line[hold.upperBound...].split(separator: " ").first {
                voiceNote = "Hold \(key) and talk; let go and it is typed. Tap \(key) twice to keep listening."
            }
            return
        }
        switch t {
        case "state":
            guard calibration == nil else { return }
            // Publishing redraws the settings, changed or not: only when it did.
            if isError { isError = false }
            let on = m["laser"] as? Bool ?? false
            if laser != on { laser = on }
            let hand = (m["hand"] as? Bool ?? false) ? "hand in view" : "no hand"
            defer {
                // About two a minute: enough to see afterwards how it was running.
                if states % 30 == 5 { AppLog.append("hands: \(live.text)") }
                states += 1
            }
            live.set("\(m["link"] as? String ?? "") · \(hand) · \(m["fps"] as? Int ?? 0) fps")
            if !isRunning { isRunning = true }
        case "calib":
            if m["cancelled"] as? Bool == true { calibration = nil; training = nil; return }
            calibration = Calibration(step: m["step"] as? Int ?? 1, of: m["of"] as? Int ?? 5,
                                      title: m["title"] as? String ?? "", say: m["say"] as? String ?? "",
                                      progress: m["progress"] as? Double ?? 0,
                                      hand: m["hand"] as? Bool ?? false, done: m["done"] as? Bool ?? false)
        case "train":
            calibration = nil
            let done = m["done"] as? Bool ?? false
            training = done ? nil : Training(
                gesture: m["key"] as? String ?? "", recording: m["recording"] as? Bool ?? false,
                progress: m["progress"] as? Double ?? 0, number: m["n"] as? Int ?? 0, of: m["of"] as? Int ?? 0,
                reps: m["reps"] as? [String: Int] ?? [:], again: m["again"] as? Bool ?? false, hand: m["hand"] as? Bool ?? false)
            if done { see([], nil) }
        case "model":
            scores = (m["scores"] as? [[String: Any]] ?? []).compactMap {
                guard let key = $0["key"] as? String else { return nil }
                return Score(id: key, right: $0["right"] as? Double ?? 0, like: $0["like"] as? String, used: $0["used"] as? Bool ?? false)
            }
        case "hand":
            let n = m["pts"] as? [Double] ?? []
            see(stride(from: 0, to: n.count - 1, by: 2).map { CGPoint(x: n[$0], y: n[$0 + 1]) }, m["see"] as? String)
        case "did":
            let left = (m["button"] as? String ?? "left") == "left"
            switch m["what"] as? String ?? "" {
            case "down": did = left ? "press" : "right click"
            case "up": if left { did = "click" }
            case "scroll": did = (m["n"] as? Int ?? 0) > 0 ? "scroll up" : "scroll down"
            case "pan": did = "pushing the page"
            case "touch":
                let n = m["n"] as? Int ?? 0
                if n == 1 { did = "touching" } else if n == 2 { did = "held: move to drag, let go for a right click" }
            case "pause": did = "pause or resume agents"
            case "stop": did = "emergency stop"
            case "point": did = "show Claude this spot"
            case "laseroff": did = "laser off"
            case "inkdown": did = "laser drawing"
            default: break
            }
        case "error":
            status = m["say"] as? String ?? "The tracker failed."
            isError = true
            isRunning = false
        default:
            break
        }
    }

    /// Someone (a skydived in a terminal) already listens there: use that one.
    private static func portTaken(_ port: UInt16) -> Bool {
        let s = socket(AF_INET, SOCK_STREAM, 0)
        guard s >= 0 else { return false }
        defer { close(s) }
        // Only a live listener counts, not the half minute macOS keeps a closed port reserved.
        var reuse: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &reuse, socklen_t(MemoryLayout<Int32>.size))
        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = port.bigEndian
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        return withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) != 0 && errno == EADDRINUSE
            }
        }
    }
}

/// One child process: lines out, JSON in.
private final class Child: @unchecked Sendable {
    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let lock = NSLock()
    private var buffer = Data()
    private var last = ""

    init(_ exe: URL, _ arguments: [String], env: [String: String],
         line: @escaping @Sendable (String) -> Void,
         ended: @escaping @Sendable (Int32, String) -> Void) throws {
        process.executableURL = exe
        process.arguments = arguments
        process.currentDirectoryURL = exe.deletingLastPathComponent()
        process.environment = ProcessInfo.processInfo.environment.merging(env) { $1 }
        process.standardInput = input
        process.standardOutput = output
        process.standardError = output
        output.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            if data.isEmpty { handle.readabilityHandler = nil; return }
            self?.take(data, line)
        }
        process.terminationHandler = { [weak self] p in
            guard let self else { return }
            self.lock.lock()
            let last = self.last
            self.lock.unlock()
            ended(p.terminationStatus, last)
        }
        try process.run()
    }

    private func take(_ data: Data, _ line: (String) -> Void) {
        lock.lock()
        buffer.append(data)
        var lines: [String] = []
        while let end = buffer.firstIndex(of: 10) {
            let text = String(decoding: buffer[buffer.startIndex..<end], as: UTF8.self)
            buffer.removeSubrange(buffer.startIndex...end)
            if text.isEmpty { continue }
            if !text.hasPrefix("@") { last = text }
            lines.append(text)
        }
        lock.unlock()
        lines.forEach(line)
    }

    func send(_ message: [String: Any]) {
        guard process.isRunning, var data = try? JSONSerialization.data(withJSONObject: message) else { return }
        data.append(10)
        try? input.fileHandleForWriting.write(contentsOf: data)
    }

    /// End of stdin: it releases anything held and exits by itself.
    func close() {
        try? input.fileHandleForWriting.close()
    }
}
