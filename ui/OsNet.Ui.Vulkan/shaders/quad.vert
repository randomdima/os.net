#version 450
#extension GL_GOOGLE_include_directive : require
// A quad per instance, from the vertex index alone.
#include "ui.glsl"

layout(location = 0) flat out int index;

void main()
{
    Quad quad = quads[gl_InstanceIndex];
    gl_Position = toClip(quad.rect.xy + Corners[gl_VertexIndex] * quad.rect.zw);
    index = gl_InstanceIndex;
}
