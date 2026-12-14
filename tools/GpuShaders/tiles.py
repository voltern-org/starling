# SPDX-License-Identifier: Apache-2.0
from string import Template


def body(first, second):
    angle = 'atan' if first.startswith('texture(') else 'atan2'
    # Combine the two positive middle cubic weights with hardware linear filtering.
    taps = ' +\n                '.join(
        f'{first}float2(p{i}.x,p{j}.y)) * (w{i}.x * w{j}.y)'
        for i in range(3) for j in range(3))
    return Template('''else if (P5.x < 20.5) {
    float2 maskUv = P7.xy + local * P7.zw;
    if (P2.z < 0.5) {
        maskUv = uv - floor(uv);
        color = ${first}maskUv * P2.xy);
    }
    float4 m = ${second}maskUv);
    m.rgb /= max(m.a, 0.000001);
    float r = m.r <= 0.04045 ? m.r / 12.92 : pow((m.r + 0.055) / 1.055, 2.4);
    float g = m.g <= 0.04045 ? m.g / 12.92 : pow((m.g + 0.055) / 1.055, 2.4);
    float b = m.b <= 0.04045 ? m.b / 12.92 : pow((m.b + 0.055) / 1.055, 2.4);
    float luminance = P2.z > 0.5 ? dot(m.rgb,float3(0.2126,0.7152,0.0722)) : 0.2126 * r + 0.7152 * g + 0.0722 * b;
    color *= m.a * (P2.w > 0.5 ? luminance : 1.0);
} else if (P5.x < 24.5) {
    float2 tile = uv + float2(0.00001, 0.00001);
    if (P7.x > 0.0) {
        tile.x -= floor(tile.x / P7.x) * P7.x;
    }
    if (P7.y > 0.0) {
        tile.y -= floor(tile.y / P7.y) * P7.y;
    }
    float2 tileSize = abs(P7.zw);
    if (tile.x < 0.0 || tile.y < 0.0 || tile.x >= tileSize.x || tile.y >= tileSize.y) {
        coverage = 0.0;
    }
    coverage *= ${second}local).a;
    if (P7.z < 0.0) {
        tile = floor(tile) + 0.5;
    }
    float2 pointInImage = P2.xy + (tile / tileSize) * P2.zw;
    if (P5.x < 21.5) {
        if (P3.z < 0.0) {
            float2 sizePx = -P3.zw;
            float2 pixel = pointInImage * sizePx - 0.5;
            float2 basePx = floor(pixel);
            float2 f = pixel - basePx;
            float2 h = 1.0 - f;
            float2 w0 = -0.5 * f * h * h;
            float2 w2 = -0.5 * h * f * f;
            float2 a = 1.0 + (1.5 * f - 2.5) * f * f;
            float2 b = 1.0 + (1.5 * h - 2.5) * h * h;
            float2 lo = P2.xy * sizePx;
            float2 hi = (P2.xy + P2.zw) * sizePx;
            w0 *= step(lo + 0.5, basePx);
            w2 *= step(basePx + 2.5, hi);
            a *= step(lo - 0.5, basePx);
            b *= step(basePx + 1.5, hi);
            float2 w1 = a + b;
            float2 norm = w0 + w1 + w2;
            float2 p0 = (basePx - 0.5) / sizePx;
            float2 p1 = (basePx + 0.5 + b / max(w1, float2(0.000001,0.000001))) / sizePx;
            float2 p2 = (basePx + 2.5) / sizePx;
            color = $taps;
            color /= max(norm.x * norm.y, 0.000001);
            color /= max(color.a, 1.0);
            color.rgb = min(color.rgb, color.aaa);
        } else {
            color = ${first}clamp(pointInImage, P3.xy, P3.zw));
        }
    } else {
        float t = pointInImage.x + pointInImage.y;
        float arc = 0.0;
        if (P5.x > 23.5) {
            float radiusPx = length(pointInImage);
            t = radiusPx > 0.0 ? ${angle}(pointInImage.x, -pointInImage.y) * 0.159154943 : 0.0;
            t -= P3.z;
            arc = min(1.0, 0.159154943 / max(radiusPx, 0.000001));
        } else if (P5.x > 22.5) {
            t = length(pointInImage);
        }
        float steps = abs(P3.w);
        color = float4(0.0, 0.0, 0.0, 0.0);
        for (int tap = 0; tap < 8; tap++) {
            float turn = t + (float(tap) * 0.125 - 0.4375) * arc;
            if (P5.x > 23.5) {
                turn -= floor(turn);
            }
            float u = P3.y > 0.0 ? (turn - P3.x) / P3.y : (turn < P3.x ? 0.0 : 1.0);
            if (P3.w < 0.0) {
                u -= floor(u);
            }
            float indexInRamp = u < 0.0 ? 0.0 : (u > 1.0 ? steps + 2.0 : floor(u * steps + 0.5) + 1.0);
            color += ${first}float2((indexInRamp + 0.5) / (steps + 3.0), 0.5)) * 0.125;
        }
    }
}''').substitute(first=first, second=second, angle=angle, taps=taps)
