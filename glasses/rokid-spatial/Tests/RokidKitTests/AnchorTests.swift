import XCTest
import simd
@testable import RokidKit

final class AnchorTests: XCTestCase {
    func testPlacementRotationRoundTrip() {
        for (yaw, pitch) in [(Float(0), Float(0)), (0.7, 0.2), (-2.5, -0.4), (3.0, 0.6)] {
            let p = AnchorPlacement(yaw: yaw, pitch: pitch)
            let back = AnchorPlacement(rotation: p.rotation, distance: 2, diagonal: 1)
            XCTAssertEqual(back.yaw, yaw, accuracy: 1e-4)
            XCTAssertEqual(back.pitch, pitch, accuracy: 1e-4)
        }
    }

    func testCentreIsAheadOfOrigin() {
        let p = AnchorPlacement(yaw: 0, pitch: 0, distance: 2, height: 0.1, origin: SIMD3(0.2, 0, 0.6))
        XCTAssertEqual(p.centre.x, 0.2, accuracy: 1e-5)
        XCTAssertEqual(p.centre.y, 0.1, accuracy: 1e-5)
        XCTAssertEqual(p.centre.z, -1.4, accuracy: 1e-5)
        XCTAssertEqual(p.angle(from: p.origin + SIMD3(0, 0.1, 0), looking: simd_quatf(ix: 0, iy: 0, iz: 0, r: 1)), 0, accuracy: 1e-3)
    }

    func testStorePersistsAndCycles() throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("anchors-\(UUID()).json")
        defer { try? FileManager.default.removeItem(at: url) }
        let store = AnchorStore(url: url)
        let a = SpatialAnchor(name: store.freshName("Spot"), kind: .screen, placement: AnchorPlacement(yaw: 0.3), cameraFrame: true)
        store.put(a)
        let b = SpatialAnchor(name: store.freshName("Spot"), kind: .screen, placement: AnchorPlacement(yaw: -0.3), cameraFrame: true)
        store.put(b)
        store.put(SpatialAnchor(name: "Safari", kind: .window(app: "Safari", title: nil), placement: AnchorPlacement(), cameraFrame: false))
        var pose = HoloPose(); pose.scale = 0.02; pose.yaw = 1
        store.put(SpatialAnchor(name: "House", kind: .holo(model: "House — 3D"), placement: AnchorPlacement(),
                                holo: HoloPlacement(pose), cameraFrame: true))
        store.put(SpatialAnchor(name: "House again", kind: .holo(model: "House — 3D"), placement: AnchorPlacement(),
                                holo: HoloPlacement(pose), cameraFrame: true))
        XCTAssertEqual(a.name, "Spot 1"); XCTAssertEqual(b.name, "Spot 2")

        let reread = AnchorStore(url: url)
        XCTAssertEqual(reread.anchors.count, 4, "the second holo anchor for one model replaces the first")
        XCTAssertEqual(reread.screens.map(\.id), [a.id, b.id])
        XCTAssertEqual(reread.windows.count, 1)
        XCTAssertEqual(reread.holo(for: "House — 3D")?.name, "House again")
        XCTAssertEqual(reread.holo(for: "House — 3D")?.holo?.pose.scale ?? 0, 0.02, accuracy: 1e-6)
        XCTAssertEqual(reread.nextScreen(after: a.id)?.id, b.id)
        XCTAssertEqual(reread.nextScreen(after: b.id)?.id, a.id)
        XCTAssertEqual(reread.nextScreen(after: nil)?.id, a.id)
        reread.remove(a.id)
        XCTAssertEqual(AnchorStore(url: url).screens.map(\.id), [b.id])
    }

    func testHoloPlacementRoundTrip() {
        var pose = HoloPose()
        pose.anchor = simd_quatf(angle: 0.8, axis: SIMD3(0, 1, 0))
        pose.distance = 1.3; pose.yaw = -0.4; pose.offset = SIMD3(0.1, -0.2, 0.05); pose.section = 0.6
        let back = HoloPlacement(pose).pose
        XCTAssertEqual(YawCorrector.heading(of: back.anchor), 0.8, accuracy: 1e-4)
        XCTAssertEqual(back.distance, 1.3); XCTAssertEqual(back.yaw, -0.4); XCTAssertEqual(back.section, 0.6)
        XCTAssertEqual(back.offset, pose.offset)
    }
}

final class CameraHeadTests: XCTestCase {
    func testParse() {
        let line = "H 21 0.49208 0.15813 0.19262 0.34243 0.01534 -0.26384 0.03068 0.80191"
        guard case .some(.some(let s)) = FaceSample.parse(line) else { return XCTFail("not parsed") }
        XCTAssertEqual(s.cx, 0.49208, accuracy: 1e-6)
        XCTAssertEqual(s.confidence, 0.80191, accuracy: 1e-6)
        guard case .some(.none) = FaceSample.parse("H 3 -1") else { return XCTFail("no-face line") }
        XCTAssertNil(FaceSample.parse("G 1 0.5 0.5 1") ?? nil)
        guard case .some(.some(let n)) = FaceSample.parse("H 4 0.5 0.5 0.2 0.3 nan nan nan 0.9") else { return XCTFail() }
        XCTAssertTrue(n.yaw.isNaN)
    }

    func testLocate() {
        let cam = CameraHead()
        cam.horizontalFOVDegrees = 90   // focal 0.5 image widths
        cam.faceWidthMetres = 0.16
        // A face a fifth of the image wide is 0.16 * 0.5 / 0.2 = 0.4 m away.
        let centred = cam.locate(FaceSample(cx: 0.5, cy: 0.5, w: 0.2, h: 0.3, yaw: 0))
        XCTAssertEqual(centred.z, 0.4, accuracy: 1e-5)
        XCTAssertEqual(centred.x, 0, accuracy: 1e-6)
        // Further left in the (unmirrored) image is further to your right.
        let right = cam.locate(FaceSample(cx: 0.25, cy: 0.5, w: 0.2, h: 0.3, yaw: 0))
        XCTAssertEqual(right.x, 0.25 * 0.4 / 0.5, accuracy: 1e-5)
        let high = cam.locate(FaceSample(cx: 0.5, cy: 0.2, w: 0.2, h: 0.3, yaw: 0))
        XCTAssertGreaterThan(high.y, 0)
    }

    /// The IMU starts with an arbitrary heading and drifts; the corrector
    /// must learn Vision's sign and then make corrected heading = camera heading.
    func testCorrectorLearnsSignAndLocks() {
        for visionSign in [Float(1), -1] {
            let cam = CameraHead()
            let fix = YawCorrector()
            let imuStart: Float = 1.1        // where the IMU happens to call "ahead"
            var t = 0.0
            var trueYaw: Float = 0
            for k in 0..<400 {
                t += 1.0 / 30
                trueYaw = 0.4 * sin(Float(k) / 20)   // looking around in front of the camera
                let drift = Float(t) * 0.001
                let imu = simd_quatf(angle: trueYaw + imuStart + drift, axis: SIMD3(0, 1, 0))
                let s = FaceSample(cx: 0.5, cy: 0.5, w: 0.2, h: 0.3, yaw: visionSign * trueYaw, confidence: 0.9)
                cam.ingest(s, at: t)
                fix.update(imuHead: imu, camera: cam, sample: s, now: t)
            }
            XCTAssertEqual(fix.visionYawSign, visionSign)
            XCTAssertTrue(fix.locked)
            let drift = Float(t) * 0.001
            let imu = simd_quatf(angle: trueYaw + imuStart + drift, axis: SIMD3(0, 1, 0))
            let corrected = YawCorrector.heading(of: fix.correction * imu)
            XCTAssertEqual(corrected, trueYaw, accuracy: 0.04)
        }
    }
}
