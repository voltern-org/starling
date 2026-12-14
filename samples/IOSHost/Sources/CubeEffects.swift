// SPDX-License-Identifier: Apache-2.0
import SceneKit
import UIKit

/// The mesh of the solid: a grid on each side, so a vertex shader can bend it.
enum CubeMesh {
    private static let steps = 24

    /// The surface has six elements that take the materials of an `SCNBox` in order, each with its page upright.
    /// The edges are the points on the borders of the six sides, where the flames start.
    /// The sphere's radius puts the middle of each patch edge where the cube has the middle of a face edge,
    /// so a held patch has the cube face's width in the view.
    static func make(_ shape: CubeViewController.Shape) -> (surface: SCNGeometry, edges: SCNGeometry) {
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
        var borders: [SCNVector3] = []
        for side in sides {
            let first = Int32(positions.count)
            for row in 0...steps {
                for column in 0...steps {
                    let u = Float(column) / Float(steps)
                    let v = Float(row) / Float(steps)
                    let position: simd_float3
                    let normal: simd_float3
                    switch shape {
                    case .cube:
                        position = (side.normal + side.right * (2 * u - 1) - side.up * (2 * v - 1)) * 0.5
                        normal = side.normal
                    case .sphere:
                        // Equal steps of angle, not of distance on the cube face, keep the page's scale even.
                        let across = tan((u - 0.5) * .pi / 2)
                        let down = tan((v - 0.5) * .pi / 2)
                        normal = simd_normalize(side.normal + side.right * across - side.up * down)
                        position = normal * radius
                    }
                    positions.append(SCNVector3(position))
                    normals.append(SCNVector3(normal))
                    texture.append(CGPoint(x: CGFloat(u), y: CGFloat(v)))
                    if row == 0 || row == steps || column == 0 || column == steps {
                        borders.append(SCNVector3(position))
                    }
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
        let surface = SCNGeometry(
            sources: [
                SCNGeometrySource(vertices: positions),
                SCNGeometrySource(normals: normals),
                SCNGeometrySource(textureCoordinates: texture),
            ],
            elements: elements)
        let edges = SCNGeometry(
            sources: [SCNGeometrySource(vertices: borders)],
            elements: [SCNGeometryElement(indices: Array(0..<Int32(borders.count)), primitiveType: .point)])
        return (surface, edges)
    }
}

/// A damped spring that follows the solid's rate of turn. The distance it trails by bends the mesh,
/// so a throw or a stop makes the corners lag, overshoot and settle.
struct Jelly {
    private static let stiffness: Float = 140
    private static let damping: Float = 5
    /// Radians of bend at a cube corner for each radian per second that the spring trails by.
    private static let bend: Float = 0.07

    /// Bends the mesh about the model-space vector `lag`. Points far from the centre bend most.
    static let shader = """
        #pragma arguments
        float3 lag;
        #pragma body
        float3 jellyPoint = _geometry.position.xyz;
        _geometry.position.xyz = jellyPoint + cross(lag, jellyPoint) * dot(jellyPoint, jellyPoint) * 1.3333;
        """

    private var follower = simd_float3.zero
    private var speed = simd_float3.zero

    /// Advances the spring toward `turnRate`, radians per second about a world axis.
    /// Returns the bend about a world axis, in radians at a cube corner.
    mutating func step(turnRate: simd_float3, seconds: Double) -> simd_float3 {
        // A long frame would make the explicit step unstable.
        let step = Float(min(seconds, 1.0 / 30))
        speed += ((turnRate - follower) * Jelly.stiffness - speed * Jelly.damping) * step
        follower += speed * step
        return (follower - turnRate) * Jelly.bend
    }

    /// Pushes the spring, as a tap on the solid does.
    mutating func kick(_ push: simd_float3) {
        speed += push
    }
}

enum Fire {
    /// Flames that start on the borders of the sides and rise in the world, whatever way the solid turns.
    static func flames(from edges: SCNGeometry) -> SCNParticleSystem {
        let fire = SCNParticleSystem()
        fire.emitterShape = edges
        fire.birthLocation = .vertex
        fire.birthDirection = .random
        fire.birthRate = freeRate
        fire.particleLifeSpan = 0.9
        fire.particleLifeSpanVariation = 0.3
        fire.particleVelocity = 0.08
        fire.particleVelocityVariation = 0.06
        fire.acceleration = SCNVector3(0, 1.1, 0)
        fire.particleSize = 0.15
        fire.particleSizeVariation = 0.06
        fire.particleImage = ember
        fire.blendMode = .additive
        fire.isLightingEnabled = false
        fire.isLocal = false

        let colors = CAKeyframeAnimation()
        colors.values = [
            UIColor(red: 1, green: 0.9, blue: 0.5, alpha: 0.9),
            UIColor(red: 1, green: 0.5, blue: 0.1, alpha: 0.7),
            UIColor(red: 0.8, green: 0.1, blue: 0, alpha: 0.4),
            UIColor(red: 0.2, green: 0, blue: 0, alpha: 0),
        ]
        let sizes = CAKeyframeAnimation()
        sizes.values = [0.16, 0.12, 0.04]
        fire.propertyControllers = [
            .color: SCNParticlePropertyController(animation: colors),
            .size: SCNParticlePropertyController(animation: sizes),
        ]
        return fire
    }

    /// Particles per second while the solid turns, and while a held page must stay readable.
    static let freeRate: CGFloat = 2200
    static let heldRate: CGFloat = 250

    private static let ember: UIImage = {
        let size = CGSize(width: 32, height: 32)
        return UIGraphicsImageRenderer(size: size).image { context in
            let colors = [UIColor.white.cgColor, UIColor.white.withAlphaComponent(0).cgColor] as CFArray
            let gradient = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: colors, locations: [0.2, 1])!
            let centre = CGPoint(x: 16, y: 16)
            context.cgContext.drawRadialGradient(
                gradient, startCenter: centre, startRadius: 0, endCenter: centre, endRadius: 16, options: [])
        }
    }()

    /// Burns a page away from the bottom along a noise pattern, with a glowing edge and a charred margin.
    /// `burn` runs from 0, the whole page, to 1, nothing left.
    // SceneKit compiles helper functions only when they come before the arguments.
    static let burnShader = """
        float burnHash(float2 p) {
            p = fract(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return fract(p.x * p.y);
        }

        float burnNoise(float2 p) {
            float2 cell = floor(p);
            float2 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            float a = burnHash(cell);
            float b = burnHash(cell + float2(1.0, 0.0));
            float c = burnHash(cell + float2(0.0, 1.0));
            float d = burnHash(cell + float2(1.0, 1.0));
            return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
        }

        #pragma arguments
        float burn;
        #pragma body
        if (burn > 0.001) {
            float2 uv = _surface.diffuseTexcoord;
            float grain = 0.6 * burnNoise(uv * 5.0) + 0.3 * burnNoise(uv * 13.0) + 0.1 * burnNoise(uv * 31.0);
            float level = grain * 0.55 + (1.0 - uv.y) * 0.45;
            float edge = burn * 1.2 - level;
            if (edge > 0.07) {
                discard_fragment();
            } else if (edge > 0.0) {
                _output.color.rgb = mix(float3(1.0, 0.9, 0.4), float3(0.9, 0.15, 0.0), edge / 0.07);
            } else if (edge > -0.08) {
                _output.color.rgb = mix(float3(0.08, 0.03, 0.0), _output.color.rgb, -edge / 0.08);
            }
        }
        """
}
