#version 450
#extension GL_GOOGLE_include_directive : require
// A glyph's mask per instance, one pixel of the atlas to one of the target.
#include "ui.glsl"

layout(location = 0) flat out int index;

void main()
{
    Glyph glyph = glyphs[gl_InstanceIndex];
    gl_Position = toClip(vec2(glyph.dest.xy) + Corners[gl_VertexIndex] * vec2(glyph.dest.zw));
    index = gl_InstanceIndex;
}
