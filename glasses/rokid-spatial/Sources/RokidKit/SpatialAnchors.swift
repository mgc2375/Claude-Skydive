// Local spatial anchors: named places in the room for the screen, pinned
// windows and the holo model, saved on this Mac (no cloud).
//
// Every anchor is stored in the world frame, which is the Mac webcam's frame
// whenever head tracking has locked on (see CameraHead / YawCorrector): it
// comes back in the same spot next session with no re-centring. Without the
// camera the world frame is the IMU's, anchored at the last re-centre — face
// the same way before re-centring and the anchors line up again.
//
// An anchor is an origin (where your eyes were when it was placed) plus a
// direction, a distance and a size, so it renders exactly as the screen did
// at that moment; with head tracking, moving your head then gives real
// parallax around it. Platform-free and unit-tested.

import Foundation
import simd

public struct AnchorPlacement: Codable, Equatable, Sendable {
    /// Heading about world up and elevation, radians (0, 0 = straight at the camera / home).
    public var yaw: Float
    public var pitch: Float
    public var distance: Float
    /// Raise (+) or drop (-) in the anchor's frame, metres.
    public var height: Float
    public var diagonal: Float
    public var curved: Bool
    /// Eye position when placed, world frame, metres.
    public var origin: SIMD3<Float>

    public init(yaw: Float = 0, pitch: Float = 0, distance: Float = 2.5, height: Float = 0,
                diagonal: Float = 1.5, curved: Bool = false, origin: SIMD3<Float> = .zero) {
        self.yaw = yaw; self.pitch = pitch; self.distance = distance; self.height = height
        self.diagonal = diagonal; self.curved = curved; self.origin = origin
    }

    /// Upright placement facing along `rotation`'s forward (roll dropped).
    public init(rotation: simd_quatf, distance: Float, height: Float = 0, diagonal: Float,
                curved: Bool = false, origin: SIMD3<Float> = .zero) {
        let f = rotation.act(SIMD3<Float>(0, 0, -1))
        self.init(yaw: atan2(-f.x, -f.z), pitch: asin(min(max(f.y, -1), 1)), distance: distance,
                  height: height, diagonal: diagonal, curved: curved, origin: origin)
    }

    public var rotation: simd_quatf {
        (simd_quatf(angle: yaw, axis: SIMD3(0, 1, 0)) * simd_quatf(angle: pitch, axis: SIMD3(1, 0, 0))).normalized
    }

    /// The anchor's centre in the world.
    public var centre: SIMD3<Float> { origin + rotation.act(SIMD3(0, height, -distance)) }

    /// Angle between a line of sight and the direction to this anchor's centre, radians.
    public func angle(from eye: SIMD3<Float>, looking head: simd_quatf) -> Float {
        let to = simd_normalize(centre - eye)
        let look = head.act(SIMD3<Float>(0, 0, -1))
        return acos(min(max(simd_dot(to, look), -1), 1))
    }
}

/// The holo model's pose, as HoloPose holds it, for saving.
public struct HoloPlacement: Codable, Equatable, Sendable {
    public var heading: Float
    public var distance: Float
    public var drop: Float
    public var yaw: Float
    public var pitch: Float
    public var scale: Float
    public var offset: SIMD3<Float>
    public var section: Float
    public var origin: SIMD3<Float>

    public init(_ pose: HoloPose, origin: SIMD3<Float> = .zero) {
        heading = YawCorrector.heading(of: pose.anchor)
        distance = pose.distance; drop = pose.drop; yaw = pose.yaw; pitch = pose.pitch
        scale = pose.scale; offset = pose.offset; section = pose.section
        self.origin = origin
    }

    public var pose: HoloPose {
        var p = HoloPose()
        p.anchor = simd_quatf(angle: heading, axis: SIMD3(0, 1, 0))
        p.distance = distance; p.drop = drop; p.yaw = yaw; p.pitch = pitch
        p.scale = scale; p.offset = offset; p.section = section
        return p
    }
}

public struct SpatialAnchor: Codable, Identifiable, Equatable, Sendable {
    public enum Kind: Codable, Equatable, Sendable {
        /// A place for the main screen.
        case screen
        /// An app window, captured on its own and pinned here. `title` narrows
        /// it to one window of the app (contains, any case).
        case window(app: String, title: String?)
        /// Where the holo model of this document/view sits.
        case holo(model: String)
    }

    public var id: UUID
    public var name: String
    public var kind: Kind
    public var placement: AnchorPlacement
    public var holo: HoloPlacement?
    /// Head tracking was locked to the camera when this was saved, so it is
    /// valid across sessions as is.
    public var cameraFrame: Bool
    public var created: Date

    public init(id: UUID = UUID(), name: String, kind: Kind, placement: AnchorPlacement,
                holo: HoloPlacement? = nil, cameraFrame: Bool, created: Date = Date()) {
        self.id = id; self.name = name; self.kind = kind; self.placement = placement
        self.holo = holo; self.cameraFrame = cameraFrame; self.created = created
    }

    public var isScreen: Bool { if case .screen = kind { return true }; return false }
    public var isWindow: Bool { if case .window = kind { return true }; return false }
}

/// The saved anchors, as one JSON file on this Mac.
public final class AnchorStore: @unchecked Sendable {
    public static var defaultURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("RokidSpatial", isDirectory: true)
            .appendingPathComponent("anchors.json")
    }

    public let url: URL
    private let lock = NSLock()
    private var items: [SpatialAnchor] = []
    public private(set) var lastError: String?

    public init(url: URL = AnchorStore.defaultURL) {
        self.url = url
        load()
    }

    public var anchors: [SpatialAnchor] { lock.lock(); defer { lock.unlock() }; return items }
    public var screens: [SpatialAnchor] { anchors.filter(\.isScreen) }
    public var windows: [SpatialAnchor] { anchors.filter(\.isWindow) }

    public func holo(for model: String) -> SpatialAnchor? {
        anchors.last { if case .holo(let m) = $0.kind { return m == model }; return false }
    }

    public func load() {
        lock.lock(); defer { lock.unlock() }
        guard let data = try? Data(contentsOf: url) else { items = []; return }
        do { items = try JSONDecoder.anchors.decode([SpatialAnchor].self, from: data); lastError = nil }
        catch { lastError = "anchors.json unreadable: \(error.localizedDescription)"; items = [] }
    }

    private func saveLocked() {
        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONEncoder.anchors.encode(items).write(to: url, options: .atomic)
            lastError = nil
        } catch { lastError = "anchors not saved: \(error.localizedDescription)" }
    }

    /// Add, or replace the one with the same id. A holo anchor replaces any
    /// earlier one for the same model.
    public func put(_ anchor: SpatialAnchor) {
        lock.lock(); defer { lock.unlock() }
        if case .holo(let model) = anchor.kind {
            items.removeAll { if case .holo(let m) = $0.kind { return m == model && $0.id != anchor.id }; return false }
        }
        if let i = items.firstIndex(where: { $0.id == anchor.id }) { items[i] = anchor } else { items.append(anchor) }
        saveLocked()
    }

    public func remove(_ id: UUID) {
        lock.lock(); defer { lock.unlock() }
        items.removeAll { $0.id == id }
        saveLocked()
    }

    public func rename(_ id: UUID, to name: String) {
        lock.lock(); defer { lock.unlock() }
        guard let i = items.firstIndex(where: { $0.id == id }) else { return }
        items[i].name = name
        saveLocked()
    }

    /// The next screen anchor after `current` (wrapping), or the first.
    public func nextScreen(after current: UUID?) -> SpatialAnchor? {
        let list = screens
        guard !list.isEmpty else { return nil }
        guard let current, let i = list.firstIndex(where: { $0.id == current }) else { return list[0] }
        return list[(i + 1) % list.count]
    }

    /// A free "Spot N" style name.
    public func freshName(_ stem: String) -> String {
        let names = Set(anchors.map(\.name))
        var n = 1
        while names.contains("\(stem) \(n)") { n += 1 }
        return "\(stem) \(n)"
    }
}

extension JSONEncoder {
    static var anchors: JSONEncoder {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        e.dateEncodingStrategy = .iso8601
        return e
    }
}

extension JSONDecoder {
    static var anchors: JSONDecoder {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .iso8601
        return d
    }
}
