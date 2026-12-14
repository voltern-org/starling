// SPDX-License-Identifier: Apache-2.0
import SceneKit
import UIKit

/// A flight through hyperbolic space. Six live pages hang on the walls of every cell of a honeycomb
/// of right-angled dodecahedra.
@MainActor
final class HyperbolicViewController: UIViewController {
    private static let defaultURLs = [
        "https://example.com/",
        "https://en.wikipedia.org/wiki/Hyperbolic_space",
        "https://www.iana.org/",
        "https://creativecommons.org/",
        "https://news.ycombinator.com/",
        "https://www.rfc-editor.org/rfc/rfc9110.html",
    ]
    /// The cosh of the distance to the farthest cell centre that the mesh holds.
    private static let reach = 30.0
    /// Hyperbolic units per second.
    private static let driftSpeed = 0.12
    /// Radians per second about the up axis, so the view shows more than one corridor.
    private static let driftTurn = 0.03
    // The share of its extra speed a pinch keeps each second after the fingers lift.
    private static let speedKept = 0.3

    private let honeycomb = Honeycomb()
    private let faces: [CubeFace]
    private var meshes: [SCNGeometry] = []
    /// The isometry from the mesh around the central cell to the camera's space.
    private var viewTransform = matrix_identity_double4x4
    /// Whether an odd number of reflections moved the central cell under the camera.
    private var mirrored = false
    private var drifting = true
    private var speed = HyperbolicViewController.driftSpeed
    private var pinching = false
    private var link: CADisplayLink?

    /// The walls take `urls` in turn and repeat them. An empty list selects six default pages.
    init(urls: [String]) throws {
        let urls = urls.isEmpty ? HyperbolicViewController.defaultURLs : urls
        faces = try (0..<6).map { try CubeFace(url: urls[$0 % urls.count]) }
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func loadView() {
        let mesh = HyperbolicMesh.make(honeycomb, reach: HyperbolicViewController.reach)
        for face in faces {
            // A wall's page is seen from the cell on each side of the wall.
            face.material.isDoubleSided = true
            face.material.diffuse.maxAnisotropy = 8
        }
        mesh.pages.materials = faces.map(\.material)
        let beam = SCNMaterial()
        beam.lightingModel = .constant
        beam.diffuse.contents = UIColor(red: 1, green: 0.55, blue: 0.1, alpha: 1)
        mesh.edges.materials = [beam]
        meshes = [mesh.pages, mesh.edges]

        // The mesh lies in the unit ball of the Klein model with the camera at its centre.
        let camera = SCNNode()
        camera.camera = SCNCamera()
        camera.camera?.zNear = 0.005
        camera.camera?.zFar = 4
        camera.camera?.fieldOfView = 80

        let scene = SCNScene()
        scene.rootNode.addChildNode(SCNNode(geometry: mesh.pages))
        scene.rootNode.addChildNode(SCNNode(geometry: mesh.edges))
        scene.rootNode.addChildNode(camera)

        let sceneView = SCNView()
        sceneView.scene = scene
        sceneView.pointOfView = camera
        sceneView.backgroundColor = .black
        sceneView.antialiasingMode = .multisampling4X
        sceneView.addGestureRecognizer(UITapGestureRecognizer(target: self, action: #selector(tapped)))
        sceneView.addGestureRecognizer(UIPanGestureRecognizer(target: self, action: #selector(panned)))
        sceneView.addGestureRecognizer(UIPinchGestureRecognizer(target: self, action: #selector(pinched)))
        view = sceneView
        HyperbolicMesh.show(viewTransform, mirrored: mirrored, in: meshes)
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
        let rest = drifting ? HyperbolicViewController.driftSpeed : 0
        if !pinching {
            speed = rest + (speed - rest) * pow(HyperbolicViewController.speedKept, seconds)
        }
        // The camera looks along −z, so the world comes toward it along +z.
        var step = Lorentz.translation(along: [0, 0, 1], by: speed * seconds)
        if drifting {
            step = Lorentz.rotation(simd_quatd(angle: HyperbolicViewController.driftTurn * seconds, axis: [0, 1, 0])) * step
        }
        move(by: step)
    }

    /// Moves the world by an isometry of the camera's space. When the camera leaves the central cell,
    /// the reflection in the face it crossed makes the cell it entered the central one. The honeycomb
    /// looks the same from there, so the mesh stays as it is.
    private func move(by step: simd_double4x4) {
        viewTransform = Lorentz.normalized(step * viewTransform)
        while let face = honeycomb.faceBeyond(Lorentz.origin(of: viewTransform)) {
            viewTransform = viewTransform * honeycomb.reflection(inFace: face)
            mirrored.toggle()
        }
        HyperbolicMesh.show(viewTransform, mirrored: mirrored, in: meshes)
    }

    // MARK: Touch

    @objc private func tapped(_ tap: UITapGestureRecognizer) {
        drifting.toggle()
    }

    @objc private func panned(_ pan: UIPanGestureRecognizer) {
        guard pan.state == .changed else {
            return
        }
        let moved = pan.translation(in: view)
        pan.setTranslation(.zero, in: view)
        // The scene follows the finger: a drag across the view's width turns the camera a quarter turn.
        let scale = (Double.pi / 2) / Double(view.bounds.width)
        let turn = simd_quatd(angle: -Double(moved.x) * scale, axis: [0, 1, 0])
            * simd_quatd(angle: -Double(moved.y) * scale, axis: [1, 0, 0])
        move(by: Lorentz.rotation(turn))
    }

    @objc private func pinched(_ pinch: UIPinchGestureRecognizer) {
        switch pinch.state {
        case .began, .changed:
            pinching = true
            // Spreading the fingers flies forward, closing them flies back.
            speed = log(Double(pinch.scale)) * 1.5
        default:
            pinching = false
        }
    }
}
