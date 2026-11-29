#version 450
#extension GL_GOOGLE_include_directive : require
// An image scaled into its rectangle, filtered linearly; at its own size each pixel's centre samples a texel's centre.
// Texels are premultiplied, and so is the output (the pipeline blends One, OneMinusSrcAlpha).
#include "ui.glsl"

layout(set = 1, binding = 0) uniform sampler2D image;

layout(location = 0) flat in int index;
layout(location = 0) out vec4 colour;

void main()
{
    Picture picture = pictures[index];
    int t = int(picture.paint.y);
    vec2 p = gl_FragCoord.xy;
    if (t != 0)
    {
        if (clipped(transforms[t].outer, p))
            discard;
        p = toLocal(transforms[t], p);
        if (p.x < picture.dest.x || p.y < picture.dest.y || p.x >= picture.dest.x + picture.dest.z || p.y >= picture.dest.y + picture.dest.w)
            discard;
    }
    if (clipped(picture.clip, p))
        discard;
    vec4 texel = texture(image, (p - picture.dest.xy) / picture.dest.zw);
    colour = texel * picture.paint.x;
}
