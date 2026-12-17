// The Mac webcam's view of the head, from Claude-Skydive (`skydived
// --head-track`, or `--gestures-send … --gaze`): loopback UDP on
// 127.0.0.1:7314, one line a camera frame (format in RokidKit's
// CameraHead.swift). Never the network, never an image.
//
// It owns the CameraHead and the YawCorrector, so the rest of the app asks
// two things: the world rotation to put in front of the IMU pose, and where
// the eyes are in the world (the camera frame) for parallax.

import Foundation
import Darwin
import simd
import RokidKit

final class HeadTracker: @unchecked Sendable {
    static let port: UInt16 = 7314

    private let lock = NSLock()
    private let camera = CameraHead()
    private let corrector = YawCorrector()
    private var source: DispatchSourceRead?
    private var fd: Int32 = -1
    private var samples = 0
    private var faces = 0
    /// The IMU head pose (relative orientation), read on the link's queue.
    var imuHead: (() -> simd_quatf)?
    /// Called (on the link's queue) when the world first locks to the camera,
    /// with the correction that now applies (the old one was identity).
    var onLocked: ((simd_quatf) -> Void)?
    /// Called (on the link's queue) the moment the sign of Vision's yaw is learned.
    var onSignLearned: ((Float) -> Void)?
    /// Off: no correction and no parallax (the IMU alone, as before).
    var enabled = true

    init(savedSign: Float?) {
        corrector.visionYawSign = savedSign
    }

    func start() {
        guard fd < 0 else { return }
        let s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard s >= 0 else { return }
        var reuse: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &reuse, socklen_t(MemoryLayout<Int32>.size))
        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = Self.port.bigEndian
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard bound == 0 else {
            AppLog.append("head: could not listen on 127.0.0.1:\(Self.port) (errno \(errno))")
            close(s)
            return
        }
        fd = s
        let src = DispatchSource.makeReadSource(fileDescriptor: s, queue: DispatchQueue(label: "head-link", qos: .userInteractive))
        src.setEventHandler { [weak self] in self?.read() }
        src.setCancelHandler { close(s) }
        src.resume()
        source = src
        AppLog.append("head: listening for the webcam on 127.0.0.1:\(Self.port)")
    }

    private func read() {
        var buffer = [UInt8](repeating: 0, count: 256)
        while true {
            let count = recv(fd, &buffer, buffer.count - 1, MSG_DONTWAIT)
            guard count > 0 else { return }
            guard let text = String(bytes: buffer[0..<count], encoding: .ascii),
                  let parsed = FaceSample.parse(text) else { continue }
            let now = CFAbsoluteTimeGetCurrent()
            let imu = imuHead?() ?? simd_quatf(ix: 0, iy: 0, iz: 0, r: 1)
            lock.lock()
            let hadSign = corrector.visionYawSign != nil
            let wasLocked = corrector.locked
            samples += 1
            if parsed != nil { faces += 1 }
            camera.ingest(parsed, at: now)
            corrector.update(imuHead: imu, camera: camera, sample: parsed, now: now)
            let learned = !hadSign ? corrector.visionYawSign : nil
            let nowLocked = !wasLocked && corrector.locked && enabled ? corrector.correction : nil
            lock.unlock()
            if let nowLocked { onLocked?(nowLocked) }
            if let learned {
                AppLog.append("head: webcam yaw direction learned (\(learned > 0 ? "+" : "-")); the world is now the camera's frame")
                onSignLearned?(learned)
            }
        }
    }

    /// The world rotation for every IMU pose: identity until the camera has locked.
    var correction: simd_quatf {
        lock.lock(); defer { lock.unlock() }
        return enabled && corrector.locked ? corrector.correction : simd_quatf(ix: 0, iy: 0, iz: 0, r: 1)
    }

    /// True once world = camera frame (anchors saved now are good across sessions).
    var isLocked: Bool { lock.lock(); defer { lock.unlock() }; return enabled && corrector.locked }

    /// Where the eyes are in the world, metres; nil without a fresh face.
    var eye: SIMD3<Float>? {
        lock.lock(); defer { lock.unlock() }
        guard enabled, corrector.locked, camera.isTracking(now: CFAbsoluteTimeGetCurrent()) else { return nil }
        return camera.position
    }

    /// The IMU reference is about to jump (re-centre); keep the world where it is.
    func rebase(before: simd_quatf, after: simd_quatf) {
        lock.lock(); corrector.rebase(before: before, after: after); lock.unlock()
    }

    func forgetSign() { lock.lock(); corrector.reset(); lock.unlock() }

    func setOptics(fov: Float, faceWidth: Float) {
        lock.lock(); camera.horizontalFOVDegrees = fov; camera.faceWidthMetres = faceWidth; lock.unlock()
    }

    var status: String {
        lock.lock(); defer { lock.unlock() }
        let now = CFAbsoluteTimeGetCurrent()
        if !enabled { return "Head tracking: off (IMU only)" }
        if samples == 0 { return "Head tracking: waiting for the webcam — run  skydived --head-track" }
        if !camera.isTracking(now: now) { return "Head tracking: webcam on, no face in view (IMU carries on)" }
        guard corrector.visionYawSign != nil else { return "Head tracking: face seen — turn your head left and right once" }
        let p = camera.position ?? .zero
        return String(format: "Head tracking: locked to the webcam · head %.0f cm away, %+.0f° · offset %+.1f°",
                      p.z * 100, camera.bearing * 180 / .pi, corrector.offset * 180 / .pi)
    }
}
