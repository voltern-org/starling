// SPDX-License-Identifier: Apache-2.0
import SceneKit
import UIKit

/// A rotating cube with one live page on each side.
@MainActor
final class CubeViewController: UIViewController {
    private static let defaultURLs = [
        "https://example.com/",
        "https://en.wikipedia.org/wiki/Starling",
        "https://www.iana.org/",
        "https://creativecommons.org/",
        "https://news.ycombinator.com/",
        "https://www.rfc-editor.org/rfc/rfc9110.html",
    ]
    private static let secondsPerTurn = 24.0

    private let faces: [CubeFace]

    /// The sides take `urls` in turn and repeat them. An empty list selects six default pages.
    init(urls: [String]) throws {
        let urls = urls.isEmpty ? CubeViewController.defaultURLs : urls
        faces = try (0..<6).map { try CubeFace(url: urls[$0 % urls.count]) }
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func loadView() {
        let box = SCNBox(width: 1, height: 1, length: 1, chamferRadius: 0)
        box.materials = faces.map(\.material)
        let cube = SCNNode(geometry: box)
        // Unequal turns about two axes bring all six sides to the front.
        cube.runAction(.repeatForever(.rotateBy(
            x: 2 * .pi, y: 4 * .pi, z: 0, duration: 2 * CubeViewController.secondsPerTurn)))

        let camera = SCNNode()
        camera.camera = SCNCamera()
        camera.position = SCNVector3(0, 0, 2.6)

        let scene = SCNScene()
        scene.rootNode.addChildNode(cube)
        scene.rootNode.addChildNode(camera)

        let sceneView = SCNView()
        sceneView.scene = scene
        sceneView.backgroundColor = .black
        sceneView.allowsCameraControl = true
        sceneView.antialiasingMode = .multisampling4X
        view = sceneView
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        for face in faces {
            face.start()
        }
    }
}

/// One side of the cube: a page and the material that shows its latest frame.
@MainActor
private final class CubeFace {
    /// CSS pixels on each edge of the square page.
    private static let edge = 400
    private static let deviceScale = 2.0
    private static let frameInterval = Duration.milliseconds(66)

    let material = SCNMaterial()
    private let session: EngineSession
    private let url: String
    private var stepping = false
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
            while !Task.isCancelled {
                self?.stepping = true
                let result = await session.step(inputs)
                inputs = []
                guard let self else {
                    return
                }
                stepping = false
                if case .failed(let message) = result.load {
                    show(failure: message)
                } else if let frame = result.frame {
                    show(frame)
                }
                try? await Task.sleep(for: CubeFace.frameInterval)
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
