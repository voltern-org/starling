# SPDX-License-Identifier: Apache-2.0


def body(first, second):
    # Boundary, first split and later split correspond to PlaneEdge values 0, 1 and 2.
    edges = ''.join(f'''
    float d{i} = dot(P{i}.xyz, float3(floor(rel)+0.5,1.0));
    if (P{i}.w < 0.5) {{
        coverage *= step(0.0,d{i});
    }} else if (P{i}.w < 1.5) {{
        coverage *= step(opaque ? -0.5 : 0.0,d{i});
    }} else {{
        coverage *= opaque ? clamp(0.5+d{i},0.0,1.0) : 1.0-step(d{i},0.0);
    }}''' for i in (2, 3, 7))

    # LinearClamp supplies the bilinear weights within each level. Outside it,
    # multiply by the weights of the texels that were not transparent black.
    return f'''if (P5.x < 40.5) {{
    float2 boxCenter = 2.0 * floor(pos) + 1.0;
    float2 weight = clamp(0.5 + 0.5*(P2.xy-boxCenter),0.0,1.0);
    color = {first}boxCenter/P2.xy) * (weight.x * weight.y);
}} else if (P5.x < 41.5) {{
    bool opaque = {second}uv).a >= 1.0 - 0.5/255.0;{edges}
}} else {{
    float3 pointOnTarget = float3(floor(rel)+0.5,1.0);
    float w = dot(P7.xyz,pointOnTarget);
    float2 size = float2(P2.w,P3.w);
    float2 p = float2(dot(P2.xyz,pointOnTarget),dot(P3.xyz,pointOnTarget)) / max(w,1.0e-20);
    color = float4(0.0,0.0,0.0,0.0);
    if (w > 0.0 && p.x > -0.5 && p.y > -0.5 && p.x < size.x + 0.5 && p.y < size.y + 0.5) {{
        float2 axisX = (float2(P2.x,P3.x) - p * P7.x) / w;
        float2 axisY = (float2(P2.y,P3.y) - p * P7.y) / w;
        float lenX = length(axisX);
        float lenY = length(axisY);
        float major = max(lenX,lenY);
        float minor = max(min(lenX,lenY),1.0e-9);
        float taps = major > 1.0 ? min(ceil(major/minor),8.0) : 1.0;
        float factor = abs(P7.w);
        float footprint = max(major/taps,1.0) / factor;
        if (footprint >= 1.0 && (P7.w < 0.0 || footprint < 2.0)) {{
            float blend = clamp(log2(footprint),0.0,1.0);
            float2 delta = (lenX >= lenY ? axisX : axisY) / taps;
            float2 start = p - delta * (0.5 * (taps - 1.0));
            float4 scales = float4(1.0,1.0,0.5,0.5) / factor;
            float4 sizes = ceil(size.xyxy * scales);
            for (int i = 0; i < 8; ++i) {{
                if (float(i) < taps) {{
                    float2 tap = start + float(i) * delta;
                    float4 texel = tap.xyxy * scales;
                    float4 fade = clamp(0.5 + min(texel,sizes-texel),0.0,1.0);
                    float4 st = texel / sizes;
                    float4 fine = {first}st.xy) * (fade.x * fade.y);
                    float4 coarse = {second}st.zw) * (fade.z * fade.w);
                    color += lerp(fine,coarse,blend);
                }}
            }}
            color /= taps;
        }}
    }}
    coverage = 1.0;
}}'''
