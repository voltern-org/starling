// SPDX-License-Identifier: Apache-2.0
import UIKit

@main
final class AppDelegate: UIResponder, UIApplicationDelegate {
    func application(
        _ application: UIApplication,
        configurationForConnecting connectingSceneSession: UISceneSession,
        options: UIScene.ConnectionOptions
    ) -> UISceneConfiguration {
        let configuration = UISceneConfiguration(name: nil, sessionRole: connectingSceneSession.role)
        configuration.delegateClass = SceneDelegate.self
        return configuration
    }
}

final class SceneDelegate: UIResponder, UIWindowSceneDelegate {
    var window: UIWindow?

    func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options: UIScene.ConnectionOptions) {
        guard let scene = scene as? UIWindowScene else {
            return
        }
        let window = UIWindow(windowScene: scene)
        self.window = window
        do {
            // The page view sends the real viewport and device scale before the first load.
            let arguments = CommandLine.arguments.dropFirst()
            let shape: CubeViewController.Shape? = switch arguments.first {
            case "--cube": .cube
            case "--sphere": .sphere
            default: nil
            }
            if arguments.first == "--hyperbolic" {
                window.rootViewController = try HyperbolicViewController(urls: Array(arguments.dropFirst()))
                window.makeKeyAndVisible()
                return
            }
            if let shape {
                window.rootViewController = try CubeViewController(shape: shape, urls: Array(arguments.dropFirst()))
                window.makeKeyAndVisible()
                return
            }
            let bounds = window.bounds
            let engine = try EngineSession(width: Int(bounds.width), height: Int(bounds.height))
            let browser = BrowserViewController(session: engine)
            window.rootViewController = browser
            window.makeKeyAndVisible()
            if let url = arguments.first {
                browser.open(url)
            } else {
                browser.editAddress()
            }
        } catch {
            FileHandle.standardError.write(Data("starling: \(error)\n".utf8))
            let failure = UIViewController()
            let label = UILabel()
            label.text = "\(error)"
            label.numberOfLines = 0
            label.textAlignment = .center
            label.backgroundColor = .systemBackground
            failure.view = label
            window.rootViewController = failure
            window.makeKeyAndVisible()
        }
    }
}
