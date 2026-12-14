// SPDX-License-Identifier: Apache-2.0
import SceneKit
import UIKit

/// A rotating solid with one live page on each of six sides.
@MainActor
final class CubeViewController: UIViewController {
    enum Shape {
        case cube
        /// A sphere cut into six equal patches, one for each side of the cube it replaces.
        case sphere
    }

    private static let defaultURLs = [
        "https://example.com/",
        "https://en.wikipedia.org/wiki/Starling",
        "https://www.iana.org/",
        "https://creativecommons.org/",
        "https://news.ycombinator.com/",
        "https://www.rfc-editor.org/rfc/rfc9110.html",
    ]
    /// Radians per second about a world axis. Unequal parts bring all six sides to the front.
    private static let idleSpin = simd_float3(0.13, 0.26, 0)
    // The share of its extra speed a thrown cube keeps each second.
    private static let spinKept = 0.3
    private static let freeDistance: Float = 2.6
    private static let holdDuration = 0.3
    /// The turn that brings each side of an `SCNBox` to the front with its page upright, in material order.
    private static let frontTurns: [simd_quatf] = [
        simd_quatf(angle: 0, axis: [0, 1, 0]),
        simd_quatf(angle: -.pi / 2, axis: [0, 1, 0]),
        simd_quatf(angle: .pi, axis: [0, 1, 0]),
        simd_quatf(angle: .pi / 2, axis: [0, 1, 0]),
        simd_quatf(angle: .pi / 2, axis: [1, 0, 0]),
        simd_quatf(angle: -.pi / 2, axis: [1, 0, 0]),
    ]

    private enum Motion {
        /// Radians per second about a world axis.
        case free(velocity: simd_float3)
        case dragging
        /// One side faces the viewer and takes touches. `at` is the page point of the last touch.
        case held(face: Int, at: CGPoint)
    }

    private let shape: Shape
    private let faces: [CubeFace]
    private let cube = SCNNode()
    private let camera = SCNNode()
    private var motion = Motion.free(velocity: CubeViewController.idleSpin)
    private var link: CADisplayLink?

    private var sceneView: SCNView { view as! SCNView }

    /// The sides take `urls` in turn and repeat them. An empty list selects six default pages.
    init(shape: Shape, urls: [String]) throws {
        self.shape = shape
        let urls = urls.isEmpty ? CubeViewController.defaultURLs : urls
        faces = try (0..<6).map { try CubeFace(url: urls[$0 % urls.count]) }
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func loadView() {
        let geometry = switch shape {
        case .cube: SCNBox(width: 1, height: 1, length: 1, chamferRadius: 0)
        case .sphere: CubeViewController.sphere()
        }
        geometry.materials = faces.map(\.material)
        cube.geometry = geometry

        camera.camera = SCNCamera()
        camera.simdPosition = [0, 0, CubeViewController.freeDistance]

        let scene = SCNScene()
        scene.rootNode.addChildNode(cube)
        scene.rootNode.addChildNode(camera)

        let sceneView = SCNView()
        sceneView.scene = scene
        sceneView.backgroundColor = .black
        sceneView.antialiasingMode = .multisampling4X
        sceneView.addGestureRecognizer(UITapGestureRecognizer(target: self, action: #selector(tapped)))
        sceneView.addGestureRecognizer(UIPanGestureRecognizer(target: self, action: #selector(panned)))
        view = sceneView
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        for face in faces {
            face.start()
        }
    }

    override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        let link = CADisplayLink(target: self, selector: #selector(tick))
        link.add(to: .main, forMode: .common)
        self.link = link
    }

    override func viewWillDisappear(_ animated: Bool) {
        super.viewWillDisappear(animated)
        link?.invalidate()
        link = nil
    }

    @objc private func tick(_ link: CADisplayLink) {
        let seconds = link.targetTimestamp - link.timestamp
        // A released page keeps its coast, so every side advances, not only a held one.
        for face in faces {
            face.coast(for: seconds)
        }
        switch motion {
        case .free(let velocity):
            turn(by: velocity * Float(seconds))
            let extra = velocity - CubeViewController.idleSpin
            motion = .free(velocity:
                CubeViewController.idleSpin + extra * Float(pow(CubeViewController.spinKept, seconds)))
        case .dragging, .held:
            break
        }
    }

    /// Turns the cube about a world axis. The vector's length is the angle in radians.
    private func turn(by rotation: simd_float3) {
        let angle = simd_length(rotation)
        if angle > 0 {
            cube.simdOrientation = simd_normalize(simd_quatf(angle: angle, axis: rotation / angle) * cube.simdOrientation)
        }
    }

    /// The turn that a finger movement of `points` gives: a drag across the view's width is half a turn.
    private func rotation(for points: CGPoint) -> simd_float3 {
        // A drag right turns the cube about the up axis, a drag down about the axis that points right.
        simd_float3(Float(points.y), Float(points.x), 0) * (.pi / Float(view.bounds.width))
    }

    // MARK: Hold

    private func hold(_ face: Int) {
        motion = .held(face: face, at: .zero)
        // The other pages would take processor time from the one that the finger scrolls.
        for (index, other) in faces.enumerated() {
            other.pace = index == face ? .fast : .paused
        }
        // The held side fills the narrower dimension of the view, with a small margin.
        let halfHeight = tan(Float(camera.camera!.fieldOfView) * .pi / 360)
        let aspect = Float(min(view.bounds.width / view.bounds.height, 1))
        animate {
            self.cube.simdOrientation = CubeViewController.frontTurns[face]
            self.camera.simdPosition.z = 0.5 + 0.52 / (halfHeight * aspect)
        }
    }

    private func release(to motion: Motion) {
        self.motion = motion
        for face in faces {
            face.pace = .normal
        }
        animate {
            self.camera.simdPosition.z = CubeViewController.freeDistance
        }
    }

    private func animate(_ change: () -> Void) {
        SCNTransaction.begin()
        SCNTransaction.animationDuration = CubeViewController.holdDuration
        change()
        SCNTransaction.commit()
    }

    /// The held side's place in the view, in points.
    private var heldRect: CGRect {
        let topLeft = sceneView.projectPoint(SCNVector3(-0.5, 0.5, 0.5))
        let bottomRight = sceneView.projectPoint(SCNVector3(0.5, -0.5, 0.5))
        return CGRect(
            x: CGFloat(topLeft.x), y: CGFloat(topLeft.y),
            width: CGFloat(bottomRight.x - topLeft.x), height: CGFloat(bottomRight.y - topLeft.y))
    }

    /// CSS pixels of the held page per point of the view.
    private var pageScale: CGFloat {
        CGFloat(CubeFace.edge) / heldRect.width
    }

    /// The point of the held page under a point of the view. Nil outside the page.
    private func pagePoint(at point: CGPoint) -> CGPoint? {
        if case .sphere = shape {
            // The patch is curved, so its texture gives the page point.
            guard case .held(let face, _) = motion,
                let hit = sceneView.hitTest(point).first(where: { $0.node === cube }), hit.geometryIndex == face
            else {
                return nil
            }
            let texture = hit.textureCoordinates(withMappingChannel: 0)
            return CGPoint(x: texture.x * CGFloat(CubeFace.edge), y: texture.y * CGFloat(CubeFace.edge))
        }
        let rect = heldRect
        guard rect.contains(point) else {
            return nil
        }
        let scale = CGFloat(CubeFace.edge) / rect.width
        return CGPoint(x: (point.x - rect.minX) * scale, y: (point.y - rect.minY) * scale)
    }

    // MARK: Sphere

    /// A sphere whose six elements take the materials of an `SCNBox` in order, each with its page upright.
    /// Its radius puts the middle of each patch edge where the cube has the middle of a face edge,
    /// so a held patch has the cube face's width in the view.
    private static func sphere() -> SCNGeometry {
        let steps = 24
        let radius = Float(0.5).squareRoot()
        // Each side: the outward normal, then the directions of the page's right and up.
        let sides: [(normal: simd_float3, right: simd_float3, up: simd_float3)] = [
            ([0, 0, 1], [1, 0, 0], [0, 1, 0]),
            ([1, 0, 0], [0, 0, -1], [0, 1, 0]),
            ([0, 0, -1], [-1, 0, 0], [0, 1, 0]),
            ([-1, 0, 0], [0, 0, 1], [0, 1, 0]),
            ([0, 1, 0], [1, 0, 0], [0, 0, -1]),
            ([0, -1, 0], [1, 0, 0], [0, 0, 1]),
        ]
        var positions: [SCNVector3] = []
        var normals: [SCNVector3] = []
        var texture: [CGPoint] = []
        var elements: [SCNGeometryElement] = []
        for side in sides {
            let first = Int32(positions.count)
            for row in 0...steps {
                for column in 0...steps {
                    let u = Float(column) / Float(steps)
                    let v = Float(row) / Float(steps)
                    // Equal steps of angle, not of distance on the cube face, keep the page's scale even.
                    let across = tan((u - 0.5) * .pi / 2)
                    let down = tan((v - 0.5) * .pi / 2)
                    let direction = simd_normalize(side.normal + side.right * across - side.up * down)
                    positions.append(SCNVector3(direction * radius))
                    normals.append(SCNVector3(direction))
                    texture.append(CGPoint(x: CGFloat(u), y: CGFloat(v)))
                }
            }
            var indices: [Int32] = []
            let stride = Int32(steps + 1)
            for row in 0..<Int32(steps) {
                for column in 0..<Int32(steps) {
                    let topLeft = first + row * stride + column
                    let bottomLeft = topLeft + stride
                    indices += [topLeft, bottomLeft, topLeft + 1, topLeft + 1, bottomLeft, bottomLeft + 1]
                }
            }
            elements.append(SCNGeometryElement(indices: indices, primitiveType: .triangles))
        }
        return SCNGeometry(
            sources: [
                SCNGeometrySource(vertices: positions),
                SCNGeometrySource(normals: normals),
                SCNGeometrySource(textureCoordinates: texture),
            ],
            elements: elements)
    }

    // MARK: Touch

    @objc private func tapped(_ tap: UITapGestureRecognizer) {
        let point = tap.location(in: view)
        if case .held(let face, _) = motion {
            if let pagePoint = pagePoint(at: point) {
                motion = .held(face: face, at: pagePoint)
                faces[face].stopCoast()
                // The engine takes mouse input, so a tap is a move, a press and a release at one point.
                faces[face].send(.pointerMove(pagePoint))
                faces[face].send(.pointerDown(pagePoint, .primary, []))
                faces[face].send(.pointerUp(pagePoint, .primary, []))
            } else {
                release(to: .free(velocity: CubeViewController.idleSpin))
            }
        } else if let hit = sceneView.hitTest(point).first(where: { $0.node === cube }) {
            hold(hit.geometryIndex)
        }
    }

    @objc private func panned(_ pan: UIPanGestureRecognizer) {
        let point = pan.location(in: view)
        let moved = pan.translation(in: view)
        pan.setTranslation(.zero, in: view)
        switch (pan.state, motion) {
        case (.began, .held(let face, _)):
            if let pagePoint = pagePoint(at: point) {
                motion = .held(face: face, at: pagePoint)
                faces[face].stopCoast()
            } else {
                release(to: .dragging)
            }
        case (.began, .free):
            motion = .dragging
        case (.changed, .held(let face, let pagePoint)):
            // The content follows the finger. DOM deltas say how far the scroll offset moves.
            let scale = pageScale
            faces[face].send(.scroll(at: pagePoint, deltaX: -moved.x * scale, deltaY: -moved.y * scale))
        case (.changed, .dragging):
            turn(by: rotation(for: moved))
        case (.ended, .held(let face, let pagePoint)):
            let velocity = pan.velocity(in: view)
            let scale = pageScale
            faces[face].startCoast(
                at: pagePoint, velocity: CGPoint(x: -velocity.x * scale, y: -velocity.y * scale))
        case (.ended, .dragging):
            motion = .free(velocity: rotation(for: pan.velocity(in: view)))
        case (.cancelled, .dragging), (.failed, .dragging):
            motion = .free(velocity: CubeViewController.idleSpin)
        default:
            break
        }
    }
}

/// One side of the cube: a page and the material that shows its latest frame.
@MainActor
private final class CubeFace {
    /// CSS pixels on each edge of the square page.
    static let edge = 400
    private static let deviceScale = 2.0

    /// How often the page steps.
    enum Pace {
        case normal
        case fast
        /// The page keeps its inputs and its frame, and runs no scripts or timers.
        case paused

        fileprivate var interval: Duration {
            switch self {
            case .normal: .milliseconds(33)
            case .fast: .milliseconds(16)
            case .paused: .milliseconds(100)
            }
        }
    }

    var pace = Pace.normal

    // As PageView coasts a scroll.
    private static let coastRate = 0.998
    private static let coastStopSpeed = 20.0
    /// CSS pixels per second that the scroll offset still moves. Zero when the page does not coast.
    private var coastVelocity = CGPoint.zero
    private var coastPoint = CGPoint.zero

    let material = SCNMaterial()
    private let session: EngineSession
    private let url: String
    private var stepping = false
    private var pending: [Input] = []
    private var tasks: [Task<Void, Never>] = []

    init(url: String) throws {
        self.url = url
        session = try EngineSession(width: CubeFace.edge, height: CubeFace.edge)
        // The page is the picture, so the scene's lights must not shade it.
        material.lightingModel = .constant
        material.diffuse.contents = UIColor.white
        material.diffuse.mipFilter = .linear
    }

    deinit {
        for task in tasks {
            task.cancel()
        }
    }

    /// Queues an input for the page's next step. A scroll joins a scroll that still waits.
    func send(_ input: Input) {
        if case .scroll(_, let oldX, let oldY) = pending.last, case .scroll(let point, let deltaX, let deltaY) = input {
            pending[pending.count - 1] = .scroll(at: point, deltaX: oldX + deltaX, deltaY: oldY + deltaY)
        } else {
            pending.append(input)
        }
    }

    /// Keeps the page scrolling at `velocity` CSS pixels per second, which decays to a stop.
    func startCoast(at point: CGPoint, velocity: CGPoint) {
        coastPoint = point
        coastVelocity = velocity
    }

    func stopCoast() {
        coastVelocity = .zero
    }

    /// Advances the coast by a display frame of `seconds`.
    func coast(for seconds: Double) {
        guard hypot(coastVelocity.x, coastVelocity.y) >= CubeFace.coastStopSpeed else {
            coastVelocity = .zero
            return
        }
        send(.scroll(at: coastPoint, deltaX: coastVelocity.x * seconds, deltaY: coastVelocity.y * seconds))
        let kept = pow(CubeFace.coastRate, seconds * 1000)
        coastVelocity = CGPoint(x: coastVelocity.x * kept, y: coastVelocity.y * kept)
    }

    private var coasting: Bool { coastVelocity != .zero }

    private func takePending() -> [Input] {
        defer { pending.removeAll() }
        return pending
    }

    func start() {
        guard tasks.isEmpty else {
            return
        }
        tasks.append(Task { [weak self, session] in
            for await frame in session.loadFrames {
                // A frame that arrives after its step returned would cover the step's own frame.
                guard let self, stepping else {
                    continue
                }
                show(frame)
            }
        })
        tasks.append(Task { [weak self, session, url] in
            var inputs: [Input] = [.deviceScale(CubeFace.deviceScale), .navigate(url)]
            let clock = ContinuousClock()
            while !Task.isCancelled {
                let started = clock.now
                if case .paused = self?.pace, self?.coasting == false {
                    try? await clock.sleep(until: started + Pace.paused.interval)
                    continue
                }
                self?.stepping = true
                let result = await session.step(inputs)
                guard let self else {
                    return
                }
                inputs = takePending()
                stepping = false
                if case .failed(let message) = result.load {
                    show(failure: message)
                } else if let frame = result.frame {
                    show(frame)
                }
                // A coasting page keeps the fast pace after its release.
                try? await clock.sleep(until: started + (coasting ? Pace.fast : pace).interval)
            }
        })
    }

    private func show(_ frame: Frame) {
        if let image = frame.image {
            material.diffuse.contents = image
        }
    }

    private func show(failure: String) {
        let size = CGSize(width: CubeFace.edge, height: CubeFace.edge)
        material.diffuse.contents = UIGraphicsImageRenderer(size: size).image { context in
            UIColor.white.setFill()
            context.fill(CGRect(origin: .zero, size: size))
            let text = "\(url)\n\n\(failure)" as NSString
            text.draw(
                in: CGRect(origin: .zero, size: size).insetBy(dx: 24, dy: 24),
                withAttributes: [.font: UIFont.systemFont(ofSize: 20), .foregroundColor: UIColor.systemRed])
        }
    }
}
