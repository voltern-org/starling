# SPDX-License-Identifier: Apache-2.0


def body(first, second):
    # P3 and P7 hold the top and bottom pairs of elliptical corner radii.
    # Integrate the tangent half-plane over the square pixel. The projected
    # pixel has a trapezoidal density with triangular tails at diagonal edges.
    arcs = '''
    float2 halfSize = 0.5 * P6.zw;
    float4 corners = rel.y < halfSize.y ? P3 : P7;
    float2 radius = min(halfSize, rel.x < halfSize.x ? corners.xy : corners.zw);
    float2 arc = radius - min(rel, P6.zw - rel);
    if (min(arc.x,arc.y) > 0.0 && min(radius.x,radius.y) > 0.0) {
        float2 ellipse = arc / radius;
        float edge = length(ellipse);
        float2 gradient = ellipse / radius;
        float major = max(gradient.x,gradient.y);
        float minor = min(gradient.x,gradient.y);
        float dist = (1.0 - edge) * edge;
        float tail = max(0.5 * (major + minor) - abs(dist),0.0);
        float fraction = tail < minor ? 0.5 * tail * tail / (major * minor) : 0.5 - abs(dist) / major;
        coverage = min(coverage,dist < 0.0 ? fraction : 1.0 - fraction);
    }'''
    # Integrate the pixel width to the right of each edge over the clipped band.
    # Each clamped linear ramp rises from lo to hi at its midpoint on average.
    return 'else if (P5.x < 30.5) {' + arcs + '''
    color = P2;
} else if (P5.x < 31.5) {
    float top = max(rel.y - 0.5,0.0);
    float bottom = min(rel.y + 0.5,P6.w);
    float2 a = rel.x + 0.5 - lerp(P3.xy,P3.zw,top / P6.w);
    float2 b = rel.x + 0.5 - lerp(P3.xy,P3.zw,bottom / P6.w);
    float2 lo = clamp(min(a,b),0.0,1.0);
    float2 hi = clamp(max(a,b),0.0,1.0);
    float2 fraction = (max(a,b) - 0.5 * (lo + hi)) / max(abs(a-b),float2(0.000001,0.000001));
    float2 area = lo + (hi - lo) * fraction;
    coverage = max(area.x - area.y,0.0) * max(bottom - top,0.0);
    color = P2;
} else {
    color = P2 * color.r;
}'''
