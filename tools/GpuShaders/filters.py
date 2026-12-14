# SPDX-License-Identifier: Apache-2.0


def body(first, second):
    pairs = '\n'.join(
        f'    color += ({first}uv - axis * {row}.{offset}) + {first}uv + axis * {row}.{offset})) * {row}.{weight};'
        for row in ('P2', 'P3', 'P7') for offset, weight in ('xy', 'zw'))
    # P2.x follows DisplayList.BlendMode for blends. Replacement uses P2/P3
    # for elliptical corners. P7 and P5.y hold the original clip and radius.
    return '''else if (P5.x < 10.5) {
    color = clamp(float4(dot(color,P2),dot(color,P3),dot(color,P7),color.a),0.0,color.a);
} else if (P5.x < 12.5) {
    float4 src = color;
    color = ''' + second + '''local);
    float mode = P2.x;
    float4 composite = src;
    float2 halfBox = P6.zw * 0.5;
    float2 boxEdge = abs(rel - halfBox) - halfBox;
    coverage = clamp(0.5 - max(boxEdge.x,boxEdge.y),0.0,1.0);
    if (P5.x < 11.5) {
        float2 overlap = clamp(0.5 - boxEdge,0.0,1.0);
        coverage = overlap.x * overlap.y;
        float4 corners = rel.y < halfBox.y ? P2 : P3;
        float2 radii = min(halfBox,rel.x < halfBox.x ? corners.xy : corners.zw);
        float2 arc = boxEdge + radii;
        if (min(arc.x,arc.y) > 0.0 && min(radii.x,radii.y) > 0.0) {
            float2 ellipse = arc / radii;
            float extent = length(ellipse);
            coverage = clamp(0.5 + (1.0-extent)*extent / max(length(ellipse/radii),0.000001),0.0,1.0);
        }
    } else if (mode > 15.5) {
        composite = min(color + src,1.0);
    } else {
        float4 s = clamp(src / max(src.a,0.000001),0.0,1.0);
        float4 b = clamp(color / max(color.a,0.000001),0.0,1.0);
        float4 blend;
        if (mode < 1.5) {
            blend = b * s;
        } else if (mode < 2.5) {
            blend = b + s - b * s;
        } else if (mode < 3.5) {
            blend = lerp(2.0*b*s,1.0-2.0*(1.0-b)*(1.0-s),step(0.5,b));
        } else if (mode < 4.5) {
            blend = min(b,s);
        } else if (mode < 5.5) {
            blend = max(b,s);
        } else if (mode < 6.5) {
            blend = min(b / max(1.0-s,0.000001),1.0);
        } else if (mode < 7.5) {
            blend = 1.0 - min((1.0-b) / max(s,0.000001),1.0);
        } else if (mode < 8.5) {
            blend = lerp(2.0*b*s,1.0-2.0*(1.0-b)*(1.0-s),step(0.5,s));
        } else if (mode < 9.5) {
            float4 curve = lerp(((16.0*b-12.0)*b+4.0)*b,sqrt(b),step(0.25,b));
            blend = b + (2.0*s-1.0)*lerp(b*(1.0-b),curve-b,step(0.5,s));
        } else if (mode < 10.5) {
            blend = abs(b-s);
        } else if (mode < 11.5) {
            blend = b + s - 2.0*b*s;
        } else {
            // Compositing and Blending 1 section 10.2: SetSat, SetLum, ClipColor.
            float4 baseColor = (mode < 12.5 || (mode > 13.5 && mode < 14.5)) ? s : b;
            if (mode < 13.5) {
                float4 other = mode < 12.5 ? b : s;
                float sat = max(other.r,max(other.g,other.b)) - min(other.r,min(other.g,other.b));
                float low = min(baseColor.r,min(baseColor.g,baseColor.b));
                float high = max(baseColor.r,max(baseColor.g,baseColor.b));
                baseColor = (baseColor-low) * (sat / max(high-low,0.000001));
            }
            float4 weights = float4(0.30,0.59,0.11,0.0);
            float lum = dot(mode < 14.5 ? b : s,weights);
            float4 delta = baseColor - dot(baseColor,weights);
            float lowest = min(delta.r,min(delta.g,delta.b));
            float highest = max(delta.r,max(delta.g,delta.b));
            float factor = min(lum / max(-lowest,0.000001),(1.0-lum) / max(highest,0.000001));
            blend = lum + delta * min(factor,1.0);
        }
        blend.a = 1.0;
        composite = src*(1.0-color.a) + color*(1.0-src.a) + blend*(src.a*color.a);
    }
    float2 edge = abs(pos - P7.xy - 0.5*P7.zw) - 0.5*P7.zw + P5.y;
    float clipWeight = clamp(0.5 + P5.y - length(max(edge,float2(0.0,0.0))) - min(max(edge.x,edge.y),0.0),0.0,1.0);
    color = lerp(color,composite,coverage * clipWeight);
    coverage = 1.0;
    clipAlpha = 1.0;
} else if (P5.x < 14.5) {
    float2 axis = P5.x < 13.5 ? float2(1.0/P0.z,0.0) : float2(0.0,1.0/P0.w);
''' + pairs + '''
    color /= 1.0 + 2.0 * (P2.y + P2.w + P3.y + P3.w + P7.y + P7.w);
}'''
