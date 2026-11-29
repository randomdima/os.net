// The UI renderer's instances (UiRenderer.cs keeps the same layouts): positions in target pixels, colours as
// 0xRRGGBBAA, clips as pixel rectangles (x0, y0, x1, y1) that a fragment's centre must lie in.

struct Quad
{
    vec4 rect;      // x, y, width, height
    vec4 radiiX;    // top left, top right, bottom right, bottom left
    vec4 radiiY;
    vec4 widths;    // a border's top, right, bottom, left
    uvec4 colours;  // a fill's colour in x; a border's sides
    ivec4 clip;
    uvec4 mode;     // kind (0 fill, 1 gradient, 2 border), first stop, stop count, opacity (float bits)
    vec4 line;      // a gradient's start and end points
};

struct Glyph
{
    ivec4 dest;     // x, y, width, height
    ivec4 source;   // x, y in the page; page
    uvec4 paint;    // colour, opacity (float bits)
    ivec4 clip;
};

layout(std430, set = 0, binding = 0) readonly buffer Quads { Quad quads[]; };
layout(std430, set = 0, binding = 1) readonly buffer Stops { uvec2 stops[]; };     // offset (float bits), colour
struct Picture
{
    vec4 dest;      // x, y, width, height
    ivec4 clip;
    vec4 paint;     // opacity
};

layout(std430, set = 0, binding = 2) readonly buffer Glyphs { Glyph glyphs[]; };
layout(std430, set = 0, binding = 4) readonly buffer Pictures { Picture pictures[]; };

layout(push_constant) uniform Frame { vec2 size; } frame;

const vec2 Corners[6] = vec2[](vec2(0, 0), vec2(1, 0), vec2(1, 1), vec2(0, 0), vec2(1, 1), vec2(0, 1));

vec4 unpackColour(uint rgba)
{
    return vec4(float(rgba >> 24), float((rgba >> 16) & 0xFFu), float((rgba >> 8) & 0xFFu), float(rgba & 0xFFu)) / 255.0;
}

vec4 toClip(vec2 pixel)
{
    return vec4(pixel / frame.size * 2.0 - 1.0, 0.0, 1.0);
}

bool clipped(ivec4 clip, vec2 p)
{
    return p.x < float(clip.x) || p.y < float(clip.y) || p.x >= float(clip.z) || p.y >= float(clip.w);
}
