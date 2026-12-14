// SPDX-License-Identifier: Apache-2.0
import SceneKit
import simd

/// Isometries of hyperbolic 3-space. A point is a vector on the hyperboloid x² + y² + z² − w² = −1 with w > 0,
/// and an isometry is a matrix that keeps that form. The point (x, y, z) / w lies in the unit ball of the
/// Klein model, where hyperbolic lines and planes are straight, so an ordinary camera at the centre draws them.
enum Lorentz {
    /// The reflection in the plane whose nearest point to the centre is `normal * distance` in the Klein model.
    static func reflection(normal: simd_double3, distance: Double) -> simd_double4x4 {
        let plane = simd_double4(normal, distance)
        let dual = simd_double4(normal, -distance)
        let scale = 2 / (1 - distance * distance)
        var matrix = matrix_identity_double4x4
        for column in 0..<4 {
            for row in 0..<4 {
                matrix[column][row] -= scale * plane[row] * dual[column]
            }
        }
        return matrix
    }

    /// The translation by `length` along the line from the centre in the direction `axis`, a unit vector.
    static func translation(along axis: simd_double3, by length: Double) -> simd_double4x4 {
        var matrix = matrix_identity_double4x4
        for column in 0..<3 {
            for row in 0..<3 {
                matrix[column][row] += (cosh(length) - 1) * axis[row] * axis[column]
            }
            matrix[column][3] = sinh(length) * axis[column]
            matrix[3][column] = sinh(length) * axis[column]
        }
        matrix[3][3] = cosh(length)
        return matrix
    }

    static func rotation(_ turn: simd_quatd) -> simd_double4x4 {
        simd_double4x4(turn)
    }

    private static func form(_ a: simd_double4, _ b: simd_double4) -> Double {
        a.x * b.x + a.y * b.y + a.z * b.z - a.w * b.w
    }

    /// The nearest isometry to `matrix`, which removes the error that many small steps add.
    static func normalized(_ matrix: simd_double4x4) -> simd_double4x4 {
        var columns = [matrix[0], matrix[1], matrix[2], matrix[3]]
        columns[3] /= (-form(columns[3], columns[3])).squareRoot()
        for index in 0..<3 {
            columns[index] += form(columns[index], columns[3]) * columns[3]
            for earlier in 0..<index {
                columns[index] -= form(columns[index], columns[earlier]) * columns[earlier]
            }
            columns[index] /= form(columns[index], columns[index]).squareRoot()
        }
        return simd_double4x4(columns[0], columns[1], columns[2], columns[3])
    }

    /// The Klein point that `matrix` sends to the centre.
    static func origin(of matrix: simd_double4x4) -> simd_double3 {
        // The inverse of an isometry is its transpose with the signs of the form.
        simd_double3(-matrix[0][3], -matrix[1][3], -matrix[2][3]) / matrix[3][3]
    }

    /// The point of the hyperboloid over a Klein point.
    static func lift(_ klein: simd_double3) -> simd_double4 {
        simd_double4(klein, 1) / (1 - simd_length_squared(klein)).squareRoot()
    }
}

/// The order-4 dodecahedral honeycomb: right-angled dodecahedra that fill hyperbolic space, eight at each corner.
/// Reflections in the faces of one cell reach every cell exactly once, so one cell's contents define them all.
struct Honeycomb {
    /// The outward unit normals of the central cell's twelve faces. Faces `i` and `i + 6` are opposite.
    let normals: [simd_double3]
    /// The Klein distance from a cell's centre to its faces: the distance at which adjacent faces meet at 90°.
    let faceDistance = pow(5.0, -0.25)

    init() {
        let golden = (1 + 5.0.squareRoot()) / 2
        var half: [simd_double3] = []
        for sign in [1.0, -1.0] {
            half.append(simd_normalize(simd_double3(0, 1, sign * golden)))
            half.append(simd_normalize(simd_double3(sign * golden, 0, 1)))
            half.append(simd_normalize(simd_double3(1, sign * golden, 0)))
        }
        normals = half + half.map { -$0 }
    }

    func reflection(inFace face: Int) -> simd_double4x4 {
        Lorentz.reflection(normal: normals[face], distance: faceDistance)
    }

    /// The face that the Klein point lies beyond by the most. Nil inside the central cell.
    func faceBeyond(_ point: simd_double3) -> Int? {
        let depths = normals.map { simd_dot($0, point) }
        guard let face = depths.indices.max(by: { depths[$0] < depths[$1] }), depths[face] > faceDistance else {
            return nil
        }
        return face
    }

    /// Each cell within `reach` of the centre: the isometry that carries the central cell to it, and whether
    /// that isometry mirrors. `reach` is the cosh of the hyperbolic distance between centres.
    func cells(reach: Double) -> [(placement: simd_double4x4, mirrored: Bool)] {
        var cells = [(placement: matrix_identity_double4x4, mirrored: false)]
        var seen: Set<SIMD3<Int32>> = [SIMD3(0, 0, 0)]
        let reflections = normals.indices.map(reflection(inFace:))
        var next = 0
        while next < cells.count {
            let cell = cells[next]
            next += 1
            for reflection in reflections {
                let placement = cell.placement * reflection
                let centre = placement[3]
                guard centre.w <= reach else {
                    continue
                }
                let key = SIMD3<Int32>(
                    Int32((centre.x * 64).rounded()), Int32((centre.y * 64).rounded()), Int32((centre.z * 64).rounded()))
                if seen.insert(key).inserted {
                    cells.append((placement, !cell.mirrored))
                }
            }
        }
        return cells
    }

    /// The corners of the central cell's edges, in pairs.
    func edges() -> [(simd_double3, simd_double3)] {
        var corners: [(point: simd_double3, faces: Set<Int>)] = []
        let adjacent = 1 / 5.0.squareRoot()
        for a in 0..<12 {
            for b in (a + 1)..<12 where abs(simd_dot(normals[a], normals[b]) - adjacent) < 1e-6 {
                for c in (b + 1)..<12
                where abs(simd_dot(normals[a], normals[c]) - adjacent) < 1e-6
                    && abs(simd_dot(normals[b], normals[c]) - adjacent) < 1e-6 {
                    let rows = simd_double3x3(rows: [normals[a], normals[b], normals[c]])
                    corners.append((rows.inverse * simd_double3(repeating: faceDistance), [a, b, c]))
                }
            }
        }
        var edges: [(simd_double3, simd_double3)] = []
        for first in corners.indices {
            for second in (first + 1)..<corners.count
            where corners[first].faces.intersection(corners[second].faces).count == 2 {
                edges.append((corners[first].point, corners[second].point))
            }
        }
        return edges
    }
}

/// The mesh of the honeycomb around the central cell, and the shader that moves it.
enum HyperbolicMesh {
    /// Half the side of a page, in Klein units on a face of the central cell. The page fits in the pentagon.
    private static let pageHalfSide = 0.29
    /// A page sits this share of the way to its face, so the pages of two cells on one wall do not coincide.
    private static let inset = 0.985

    /// Moves a Klein point of the mesh by the isometry `hyperView` and leaves it homogeneous, so the
    /// rasteriser interpolates texture coordinates as the hyperbolic plane requires. A texture coordinate
    /// above 1.5 marks a cell whose placement mirrors. Its page is flipped back, unless `mirror` says the
    /// view itself mirrors. Distant cells fade.
    static let shader = """
        #pragma arguments
        float4x4 hyperView;
        float mirror;
        #pragma body
        float3 kleinPoint = _geometry.position.xyz;
        float lift = 1.0 / sqrt(max(1.0 - dot(kleinPoint, kleinPoint), 1e-9));
        float4 moved = hyperView * float4(kleinPoint * lift, lift);
        _geometry.position = moved;
        float across = _geometry.texcoords[0].x;
        float odd = step(1.5, across);
        across -= 2.0 * odd;
        if (abs(odd - mirror) > 0.5) {
            across = 1.0 - across;
        }
        _geometry.texcoords[0].x = across;
        _geometry.color.rgb = float3(clamp(1.5 * pow(moved.w, -0.6), 0.0, 1.0));
        """

    /// The pages of every cell, as six elements that take one material each, and the cells' edges as lines.
    static func make(_ honeycomb: Honeycomb, reach: Double) -> (pages: SCNGeometry, edges: SCNGeometry) {
        let cells = honeycomb.cells(reach: reach)
        var positions: [SCNVector3] = []
        var texture: [CGPoint] = []
        var colors: [SCNVector3] = []
        var indices = [[Int32]](repeating: [], count: 6)
        var edgePositions: [SCNVector3] = []
        let cellEdges = honeycomb.edges()

        func place(_ klein: simd_double3, in cell: simd_double4x4) -> SCNVector3 {
            let moved = cell * Lorentz.lift(klein)
            return SCNVector3(simd_float3(simd_double3(moved.x, moved.y, moved.z) / moved.w))
        }

        for cell in cells {
            for (face, normal) in honeycomb.normals.enumerated() {
                let centre = normal * honeycomb.faceDistance * inset
                // No face normal is parallel to the y axis, so its part in the face gives the page's up.
                let up = simd_normalize(simd_double3(0, 1, 0) - normal * normal.y)
                // The viewer inside the cell looks along the normal.
                let right = simd_cross(normal, up)
                let first = Int32(positions.count)
                for (across, down) in [(0.0, 0.0), (1.0, 0.0), (0.0, 1.0), (1.0, 1.0)] {
                    let corner = centre
                        + right * ((2 * across - 1) * pageHalfSide) - up * ((2 * down - 1) * pageHalfSide)
                    positions.append(place(corner, in: cell.placement))
                    texture.append(CGPoint(x: across + (cell.mirrored ? 2 : 0), y: down))
                    colors.append(SCNVector3(1, 1, 1))
                }
                indices[face % 6] += [first, first + 2, first + 1, first + 1, first + 2, first + 3]
            }
            for edge in cellEdges {
                edgePositions.append(place(edge.0, in: cell.placement))
                edgePositions.append(place(edge.1, in: cell.placement))
            }
        }

        let pages = SCNGeometry(
            sources: [
                SCNGeometrySource(vertices: positions),
                SCNGeometrySource(textureCoordinates: texture),
                SCNGeometrySource(colors),
            ],
            elements: indices.map { SCNGeometryElement(indices: $0, primitiveType: .triangles) })
        let edges = SCNGeometry(
            sources: [
                SCNGeometrySource(vertices: edgePositions),
                SCNGeometrySource(textureCoordinates: [CGPoint](repeating: .zero, count: edgePositions.count)),
                SCNGeometrySource([SCNVector3](repeating: SCNVector3(1, 1, 1), count: edgePositions.count)),
            ],
            elements: [SCNGeometryElement(indices: Array(0..<Int32(edgePositions.count)), primitiveType: .line)])
        for geometry in [pages, edges] {
            geometry.shaderModifiers = [.geometry: shader]
        }
        return (pages, edges)
    }

    /// Gives both meshes the view isometry and whether it mirrors.
    static func show(_ view: simd_double4x4, mirrored: Bool, in geometries: [SCNGeometry]) {
        let matrix = SCNMatrix4(simd_float4x4(
            simd_float4(view[0]), simd_float4(view[1]), simd_float4(view[2]), simd_float4(view[3])))
        for geometry in geometries {
            geometry.setValue(NSValue(scnMatrix4: matrix), forKey: "hyperView")
            geometry.setValue((mirrored ? 1.0 : 0.0) as Float, forKey: "mirror")
        }
    }
}

private extension SCNGeometrySource {
    /// A colour for each vertex.
    convenience init(_ colors: [SCNVector3]) {
        let data = colors.flatMap { [Float($0.x), Float($0.y), Float($0.z)] }
            .withUnsafeBufferPointer { Data(buffer: $0) }
        self.init(
            data: data, semantic: .color, vectorCount: colors.count, usesFloatComponents: true,
            componentsPerVector: 3, bytesPerComponent: 4, dataOffset: 0, dataStride: 12)
    }
}
