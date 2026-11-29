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
    if (clipped(picture.clip, gl_FragCoord.xy))
        discard;
    vec4 texel = texture(image, (gl_FragCoord.xy - picture.dest.xy) / picture.dest.zw);
    colour = texel * picture.paint.x;
}
