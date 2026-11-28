#version 450
#extension GL_GOOGLE_include_directive : require
// A glyph's coverage from its atlas page, in its colour.
#include "ui.glsl"

layout(set = 0, binding = 3) uniform sampler2DArray atlas;

layout(location = 0) flat in int index;
layout(location = 0) out vec4 colour;

void main()
{
    Glyph glyph = glyphs[index];
    if (clipped(glyph.clip, gl_FragCoord.xy))
        discard;
    ivec2 texel = glyph.source.xy + ivec2(gl_FragCoord.xy) - glyph.dest.xy;
    float cover = texelFetch(atlas, ivec3(texel, glyph.source.z), 0).r;
    vec4 paint = unpackColour(glyph.paint.x);
    colour = vec4(paint.rgb, paint.a * cover * uintBitsToFloat(glyph.paint.y));
}
