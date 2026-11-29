// The UI renderer's instances (UiRenderer.cs keeps the same layouts): positions in target pixels, colours as
// 0xRRGGBBAA, clips as pixel rectangles (x0, y0, x1, y1) that a fragment's centre must lie in; all in the list's
// coordinates, which the frame's origin places in the target.

struct Quad
{
    vec4 rect;      // x, y, width, height
    vec4 radiiX;    // top left, top right, bottom right, bottom left
    vec4 radiiY;
    vec4 widths;    // a border's top, right, bottom, left
    uvec4 colours;  // a fill's colour in x; a border's sides
    ivec4 clip;
    uvec4 mode;     // kind (0 fill, 1 gradient, 2 border) with its transform above the low byte, first stop, stop count, opacity (float bits)
    vec4 line;      // a gradient's start and end points
};

struct Glyph
{
    ivec4 dest;     // x, y, width, height
    ivec4 source;   // x, y in the page; page; transform
    uvec4 paint;    // colour, opacity (float bits)
    ivec4 clip;
};

layout(std430, set = 0, binding = 0) readonly buffer Quads { Quad quads[]; };
layout(std430, set = 0, binding = 1) readonly buffer Stops { uvec2 stops[]; };     // offset (float bits), colour
struct Picture
{
    vec4 dest;      // x, y, width, height
    ivec4 clip;
    vec4 paint;     // opacity, transform
};


layout(std430, set = 0, binding = 2) readonly buffer Glyphs { Glyph glyphs[]; };
layout(std430, set = 0, binding = 4) readonly buffer Pictures { Picture pictures[]; };

// The target's size, and where the list's origin is in it (a page inside a window's frame).
layout(push_constant) uniform Frame { vec2 size; vec2 origin; } frame;

// A fragment's centre in the list's coordinates (fragment shaders only).
#define LIST_COORD (gl_FragCoord.xy - frame.origin)

const vec2 Corners[6] = vec2[](vec2(0, 0), vec2(1, 0), vec2(1, 1), vec2(0, 0), vec2(1, 1), vec2(0, 1));

vec4 unpackColour(uint rgba)
{
    return vec4(float(rgba >> 24), float((rgba >> 16) & 0xFFu), float((rgba >> 8) & 0xFFu), float(rgba & 0xFFu)) / 255.0;
}

vec4 toClip(vec2 pixel)
{
    return vec4((pixel + frame.origin) / frame.size * 2.0 - 1.0, 0.0, 1.0);
}

bool clipped(ivec4 clip, vec2 p)
{
    return p.x < float(clip.x) || p.y < float(clip.y) || p.x >= float(clip.z) || p.y >= float(clip.w);
}

// A display-list transform (Interaction-Plan.md §4.8): matrix(a, b, c, d, e, f) to the target and its inverse back, how much
// it scales lengths, and the target clip in force where it was pushed. Entry 0 is the identity, drawn as before transforms.
struct Transform
{
    vec4 matrix;    // a, b, c, d
    vec4 offset;    // e, f, scale
    vec4 inverse;   // a, b, c, d
    vec4 inverseOffset;
    ivec4 outer;
};

layout(std430, set = 0, binding = 5) readonly buffer Transforms { Transform transforms[]; };

vec2 toTarget(Transform t, vec2 p)
{
    return vec2(t.matrix.x * p.x + t.matrix.z * p.y + t.offset.x, t.matrix.y * p.x + t.matrix.w * p.y + t.offset.y);
}

vec2 toLocal(Transform t, vec2 p)
{
    return vec2(t.inverse.x * p.x + t.inverse.z * p.y + t.inverseOffset.x, t.inverse.y * p.x + t.inverse.w * p.y + t.inverseOffset.y);
}

/// The corner of a rectangle a transformed instance covers, a pixel larger all round for its anti-aliased edges.
vec4 transformedCorner(Transform t, vec4 rect, vec2 corner)
{
    float margin = 1.0 / max(t.offset.z, 1e-3);
    return toClip(toTarget(t, rect.xy - margin + corner * (rect.zw + 2.0 * margin)));
}
