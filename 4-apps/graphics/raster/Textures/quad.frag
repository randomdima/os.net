#version 450
// 4-apps/graphics/raster/Textures: the three ways a shader reaches an image, one per quad.

layout(set = 0, binding = 0) uniform sampler2D palette;                // combined image sampler: linear, clamped
layout(set = 0, binding = 1) uniform texture2D paletteImage;           // sampled image ...
layout(set = 0, binding = 2) uniform sampler nearestRepeat;            // ... and a sampler of its own
layout(set = 0, binding = 3) uniform sampler2D pattern;                // the compute shader's storage image, through an immutable sampler

layout(push_constant) uniform Quad
{
    vec4 rect;
    vec2 uvScale;
    vec2 uvOffset;
    int source;
} quad;

layout(location = 0) in vec2 uv;
layout(location = 0) out vec4 colour;

void main()
{
    if (quad.source == 0)
        colour = texture(palette, uv);
    else if (quad.source == 1)
        colour = texture(sampler2D(paletteImage, nearestRepeat), uv);
    else
        colour = texture(pattern, uv);
}
