# SPDX-License-Identifier: Apache-2.0


def body(first, second):
    return f'''else if (P5.x < 9.5) {{
    float2 rasterSize = ceil(P6.zw);
    float2 pixel;
    if (dot(P3,P3) > 0.0) {{
        pixel = float2(dot(P3.xy,rel),dot(P3.zw,rel));
        float2 footprint = max(float2(length(P3.xy),length(P3.zw)),float2(0.000001,0.000001));
        if (P5.w > 0.0) {{
            footprint = P5.ww;
            rasterSize = ceil(P6.zw / P5.w) * P5.w;
        }}
        float2 amount = clamp(0.5 + min(pixel,P6.zw-pixel) / footprint,0.0,1.0);
        coverage = amount.x * amount.y;
    }} else {{
        // The canvas repeats the resized raster under the fractional destination edges.
        pixel = floor(pos) - floor(P6.xy) + 0.5;
        pixel -= floor(pixel / rasterSize) * rasterSize;
    }}
    float2 texel = P7.xy + clamp(pixel * P7.zw / rasterSize - 0.5,float2(0.0,0.0),P7.zw - 1.0);
    if (P2.x == P2.z && P2.y == P2.w) {{
        color = {first}(texel + 0.5) / P2.xy);
    }} else {{
        // DocumentImage maps each raster pixel to its viewport pixel before filtering.
        float2 low = floor(texel);
        float2 high = min(low + 1.0,P7.xy + P7.zw - 1.0);
        float2 a = (floor(low * P2.xy / P2.zw) + 0.5) / P2.xy;
        float2 b = (floor(high * P2.xy / P2.zw) + 0.5) / P2.xy;
        float2 weight = texel - low;
        color = lerp(lerp({first}a),{first}float2(b.x,a.y)),weight.x),
                     lerp({first}float2(a.x,b.y)),{first}b),weight.x),weight.y);
    }}
}}'''
