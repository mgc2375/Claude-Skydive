// The head as the Mac's webcam sees it, and what that buys the glasses.
//
// The Rokid Max has no cameras: its IMU knows which way the head is turned
// relative to wherever it started, and its yaw slowly drifts. The Mac's own
// webcam fixes both, because the camera does not move. Claude-Skydive runs
// Apple Vision's face detector on the camera frames and sends one line a
// frame (`skydived --head-track`, loopback UDP 127.0.0.1:7314):
//
//     H <seq> <cx> <cy> <w> <h> <yaw> <pitch> <roll> <conf>    (H <seq> -1: no face)
//
// The face box is in fractions of the raw, unmirrored image, top-left origin.
// From it this file derives
//
// * a head position in the *camera frame* — camera at the origin, +Z from
//   the camera toward you, X to your right as you face it, Y up, metres;
// * the head's heading in that same frame (facing the camera = heading 0).
//
// The camera frame is the glasses' world frame once `YawCorrector` has locked
// the IMU's heading onto it, so anything placed in the world stays put in the
// room across sessions and the drift is gone while your face is in view.
// Pitch and roll never need the camera: the IMU's gravity reference already
// makes them absolute.
//
// Platform-free (simd only), so it is unit-tested and ports as-is.

import Foundation
import simd

public struct FaceSample: Sendable, Equatable {
    public var cx: Float, cy: Float, w: Float, h: Float
    /// Apple Vision's angles, radians; nan when unknown.
    public var yaw: Float, pitch: Float, roll: Float
    public var confidence: Float

    public init(cx: Float, cy: Float, w: Float, h: Float, yaw: Float, pitch: Float = .nan, roll: Float = .nan, confidence: Float = 1) {
        self.cx = cx; self.cy = cy; self.w = w; self.h = h
        self.yaw = yaw; self.pitch = pitch; self.roll = roll; self.confidence = confidence
    }

    /// One line of the head link. `.some(nil)` is a "no face" line; `nil` is not a head line at all.
    public static func parse(_ line: String) -> FaceSample?? {
        let parts = line.split(separator: " ")
        guard parts.count >= 3, parts[0] == "H" else { return nil }
        if parts.count == 3, parts[2] == "-1" { return .some(nil) }
        guard parts.count >= 10 else { return nil }
        func f(_ i: Int) -> Float { parts[i] == "nan" ? .nan : (Float(parts[i]) ?? .nan) }
        let s = FaceSample(cx: f(2), cy: f(3), w: f(4), h: f(5), yaw: f(6), pitch: f(7), roll: f(8), confidence: f(9))
        guard s.cx.isFinite, s.cy.isFinite, s.w.isFinite, s.w > 0.01 else { return .some(nil) }
        return .some(s)
    }
}

public final class CameraHead {
    // MARK: Tunables

    /// The webcam's horizontal field of view, degrees. MacBook FaceTime
    /// cameras are about 60–70°.
    public var horizontalFOVDegrees: Float = 65 {
        didSet { horizontalFOVDegrees = min(max(horizontalFOVDegrees, 30), 120) }
    }
    /// How wide Vision's face box is on a real head, metres. Sets the scale
    /// of every distance: 10% off here is 10% off in depth and in parallax.
    public var faceWidthMetres: Float = 0.16 {
        didSet { faceWidthMetres = min(max(faceWidthMetres, 0.08), 0.3) }
    }
    /// Image width / height of the camera frames (640×480).
    public var imageAspect: Float = 4.0 / 3.0
    /// Position smoothing time constant, seconds. The face box jitters by a
    /// few millimetres frame to frame; this keeps parallax from shimmering.
    public var smoothing: Float = 0.3
    /// Movements smaller than this are treated as face-box jitter and
    /// ignored, metres — the head has to actually move for the world to.
    public var deadband: Float = 0.012
    /// Forget the face after this long without one, seconds.
    public var staleAfter: Double = 0.6

    // MARK: State

    /// Smoothed head position in the camera frame, metres.
    public private(set) var position: SIMD3<Float>?
    /// The head's heading in the camera frame from the latest face, radians
    /// (0 = facing the camera, positive = turned to your left), before the
    /// yaw sign is known: `bearing + sign * vision yaw`. See YawCorrector.
    public private(set) var bearing: Float = 0
    public private(set) var visionYaw: Float = .nan
    public private(set) var lastSeen: Double = -.infinity
    private var lastTime: Double?

    public init() {}

    public func isTracking(now: Double) -> Bool { position != nil && now - lastSeen < staleAfter }

    /// Where a face at this box sits in the camera frame (unsmoothed).
    public func locate(_ s: FaceSample) -> SIMD3<Float> {
        let focal = 0.5 / tan(horizontalFOVDegrees * .pi / 360)   // in image widths
        let d = faceWidthMetres * focal / s.w
        // Unmirrored image: your right is the image's left.
        let x = (0.5 - s.cx) * d / focal
        let y = (0.5 - s.cy) / imageAspect * d / focal
        return SIMD3(x, y, d)
    }

    public func ingest(_ sample: FaceSample?, at now: Double) {
        guard let s = sample else { return }
        let p = locate(s)
        if let old = position, let t = lastTime, now - t < staleAfter, now > t {
            let k = Float(min(1, (now - t) / Double(max(smoothing, 1e-3))))
            // Soft deadband: inside it nothing moves, outside only the excess does.
            let gap = p - old, length = simd_length(gap)
            if length > deadband { position = old + gap * ((length - deadband) / length) * k }
        } else {
            position = p
        }
        lastTime = now
        lastSeen = now
        // Facing the camera from where you are is heading atan2(x, z).
        bearing = atan2(p.x, p.z)
        visionYaw = s.yaw
    }
}

/// Locks the IMU's yaw onto the camera frame.
///
/// The glasses' world frame is whatever the IMU called "ahead" at its last
/// re-centre. The camera knows the head's heading in a frame that never
/// moves; the difference between the two is a single yaw offset, and turning
/// the IMU's world by it makes the camera frame the world frame. The offset
/// is eased in (drift is slow, the face box is noisy), and only taken from
/// faces turned less than `maxFaceYaw` from the camera, where Vision is
/// trustworthy. Looking away from the camera, the IMU carries on alone — at
/// 0.14 °/min after calibration it barely moves before you look back.
///
/// Which way Vision's yaw runs relative to the IMU is learned, not assumed:
/// while the head turns, the two yaw changes either agree or oppose, and a
/// few seconds of turning decide it for good.
public final class YawCorrector {
    public var maxFaceYaw: Float = 0.6
    public var minConfidence: Float = 0.5
    /// Seconds to close most of the gap to a new offset.
    public var timeConstant: Float = 5
    /// Gaps smaller than this are Vision's yaw jitter, not drift, radians.
    public var deadband: Float = 0.02
    /// Evidence needed before the sign is trusted, rad².
    public var signEvidence: Float = 0.02

    /// +1 or -1 once learned (or restored); nil until then.
    public var visionYawSign: Float?
    public private(set) var offset: Float = 0
    public private(set) var locked = false
    private var votes: Float = 0
    private var previous: (imu: Float, vision: Float, t: Double)?

    public init() {}

    /// Yaw of the forward direction of `q` about world up, radians.
    public static func heading(of q: simd_quatf) -> Float {
        let f = q.act(SIMD3<Float>(0, 0, -1))
        return atan2(-f.x, -f.z)
    }

    public static func wrap(_ a: Float) -> Float {
        var a = a.truncatingRemainder(dividingBy: 2 * .pi)
        if a > .pi { a -= 2 * .pi } else if a < -.pi { a += 2 * .pi }
        return a
    }

    /// The world rotation to put in front of every IMU pose.
    public var correction: simd_quatf { simd_quatf(angle: offset, axis: SIMD3(0, 1, 0)) }

    /// Feed one camera sample alongside the IMU head pose of the same moment.
    public func update(imuHead: simd_quatf, camera: CameraHead, sample: FaceSample?, now: Double) {
        guard let s = sample, s.confidence >= minConfidence, s.yaw.isFinite, abs(s.yaw) < maxFaceYaw else {
            previous = nil
            return
        }
        let imuYaw = Self.heading(of: imuHead)
        if visionYawSign == nil {
            if let p = previous, now - p.t < 0.25 {
                let di = Self.wrap(imuYaw - p.imu), dv = s.yaw - p.vision
                if abs(di) > 0.004, abs(dv) > 0.004 { votes += di * dv }
                if abs(votes) > signEvidence { visionYawSign = votes > 0 ? 1 : -1 }
            }
            previous = (imuYaw, s.yaw, now)
            return
        }
        previous = (imuYaw, s.yaw, now)
        let cameraHeading = camera.bearing + (visionYawSign ?? 1) * s.yaw
        let target = Self.wrap(cameraHeading - imuYaw)
        if !locked {
            offset = target
            locked = true
        } else if let t = lastUpdate, now > t {
            let k = min(1, Float(now - t) / max(timeConstant, 0.05))
            let gap = Self.wrap(target - offset)
            if abs(gap) > deadband {
                offset = Self.wrap(offset + (gap - (gap > 0 ? deadband : -deadband)) * k)
            }
        }
        lastUpdate = now
    }
    private var lastUpdate: Double?

    /// Re-centre while locked: the IMU's reference jumped from `before` to
    /// `after` for the same physical head, so move the offset by the same
    /// amount and the world frame (the camera's) does not move at all.
    public func rebase(before: simd_quatf, after: simd_quatf) {
        guard locked else { return }
        offset = Self.wrap(offset + Self.heading(of: before) - Self.heading(of: after))
    }

    /// Re-centre: the IMU's reference just jumped, so the next camera sample
    /// sets the offset outright instead of easing toward it.
    public func snapNext() { locked = false; lastUpdate = nil }

    /// Forget everything, the learned sign included.
    public func reset() { snapNext(); offset = 0; visionYawSign = nil; votes = 0; previous = nil }
}
