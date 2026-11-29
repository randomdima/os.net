#version 450
#extension GL_GOOGLE_include_directive : require
// An image's destination rectangle per instance.
#include "ui.glsl"

layout(location = 0) flat out int index;

void main()
{
    Picture picture = pictures[gl_InstanceIndex];
    gl_Position = toClip(picture.dest.xy + Corners[gl_VertexIndex] * picture.dest.zw);
    index = gl_InstanceIndex;
}
