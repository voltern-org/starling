// SPDX-License-Identifier: Apache-2.0
#version 450
layout(push_constant) uniform Scene {
    vec2 scale;
    float angle;
    int hud;
};
layout(location = 0) out vec2 uv;

// Clockwise in framebuffer coordinates. Back-face culling suffices for a convex cube.
const vec2 corners[] = vec2[](
    vec2(0, 0), vec2(1, 0), vec2(1, 1),
    vec2(0, 0), vec2(1, 1), vec2(0, 1));

void main() {
    uv = corners[gl_VertexIndex % 6];
    vec2 p = 2.0 * uv - 1.0;
    if (hud != 0) {
        gl_Position = vec4(p, 0, 1);
        return;
    }

    // +Y points down, +Z toward the camera. Each face shows the whole page.
    vec3 faces[] = vec3[](
        vec3(p.x, p.y, 1), vec3(-p.x, p.y, -1),
        vec3(1, p.y, -p.x), vec3(-1, p.y, p.x),
        vec3(p.x, -1, p.y), vec3(p.x, 1, -p.y));
    vec3 v = faces[gl_VertexIndex / 6];
    float c = cos(angle), s = sin(angle);
    v.xz = mat2(c, -s, s, c) * v.xz;
    const float tilt = 0.32;
    v.yz = mat2(cos(tilt), -sin(tilt), sin(tilt), cos(tilt)) * v.yz;
    gl_Position = vec4(v.xy * scale, 1, 5.0 - v.z);
}
