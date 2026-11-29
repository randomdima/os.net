#version 450
#extension GL_GOOGLE_include_directive : require
// A quad per instance, from the vertex index alone.
#include "ui.glsl"

layout(location = 0) flat out int index;

void main()
{
    Quad quad = quads[gl_InstanceIndex];
    uint t = quad.mode.x >> 8;
    gl_Position = t == 0u ? toClip(quad.rect.xy + Corners[gl_VertexIndex] * quad.rect.zw)
                          : transformedCorner(transforms[t], quad.rect, Corners[gl_VertexIndex]);
    index = gl_InstanceIndex;
}
