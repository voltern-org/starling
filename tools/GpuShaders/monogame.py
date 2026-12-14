# SPDX-License-Identifier: Apache-2.0

import os
from subprocess import run


def compile(obj, src, params, families, body):
    effect = '''sampler2D GroupSampler : register(s0);
texture Mask;
sampler2D MaskSampler : register(s1) = sampler_state { Texture = <Mask>; };
''' + params
    # Keep each ps_3_0 program under the instruction limit. Technique order
    # matches the generated BrowserGpuPipeline enum.
    for family in range(len(families)):
        pixel = body('tex2D(GroupSampler, ', 'tex2D(MaskSampler, ', 'return', family)
        effect += f'''float4 Main{family}(float2 local : TEXCOORD0) : COLOR0 {{
{pixel}}}
technique Quad{family} {{ pass P0 {{ PixelShader = compile ps_3_0 Main{family}(); }} }}
'''

    (obj / 'mg').mkdir(exist_ok=True)
    (obj / 'mg/quad.fx').write_text(effect)
    run([os.environ.get('MGFXC', 'mgfxc'), 'mg/quad.fx', 'quad.mgfxo', '/Profile:OpenGL'],
        cwd=obj, check=True, timeout=40)
    (obj / 'quad.mgfxo').replace(src / 'Starling.Hosting.MonoGame/quad.mgfxo')
