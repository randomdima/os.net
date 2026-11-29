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
    int t = glyph.source.w;
    float cover;
    if (t == 0)
    {
        if (clipped(glyph.clip, gl_FragCoord.xy))
            discard;
        ivec2 texel = glyph.source.xy + ivec2(gl_FragCoord.xy) - glyph.dest.xy;
        cover = texelFetch(atlas, ivec3(texel, glyph.source.z), 0).r;
    }
    else
    {
        // Transformed: the mask sampled bilinearly at the fragment's place in the glyph, nothing outside it.
        if (clipped(transforms[t].outer, gl_FragCoord.xy))
            discard;
        vec2 p = toLocal(transforms[t], gl_FragCoord.xy);
        if (clipped(glyph.clip, p))
            discard;
        vec2 q = p - vec2(glyph.dest.xy) - 0.5;
        ivec2 base = ivec2(floor(q));
        vec2 f = q - vec2(base);
        float c[4];
        for (int i = 0; i < 4; i++)
        {
            ivec2 at = base + ivec2(i & 1, i >> 1);
            bool inside = at.x >= 0 && at.y >= 0 && at.x < glyph.dest.z && at.y < glyph.dest.w;
            c[i] = inside ? texelFetch(atlas, ivec3(glyph.source.xy + at, glyph.source.z), 0).r : 0.0;
        }
        cover = mix(mix(c[0], c[1], f.x), mix(c[2], c[3], f.x), f.y);
    }
    vec4 paint = unpackColour(glyph.paint.x);
    colour = vec4(paint.rgb, paint.a * cover * uintBitsToFloat(glyph.paint.y));
}
