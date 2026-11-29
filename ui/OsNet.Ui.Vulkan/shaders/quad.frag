#version 450
#extension GL_GOOGLE_include_directive : require
// Fills and border rings of rounded rectangles, their coverage computed from signed distances (UI-Engine-Plan.md §4.9):
// a pixel's coverage is its centre's distance inside the edge plus half a pixel, so straight edges on pixel boundaries
// cover whole pixels, and corners are anti-aliased.
#include "ui.glsl"

layout(location = 0) flat in int index;
layout(location = 0) out vec4 colour;

/// The distance from p to an ellipse of radii r about the origin (negative inside), to first order.
float ellipse(vec2 p, vec2 r)
{
    vec2 q = p / r;
    float f = length(q);
    vec2 gradient = q / (r * max(f, 1e-6));
    return (f - 1.0) / max(length(gradient), 1e-6);
}

/// The signed distance from p to the rounded rectangle (x0, y0, x1, y1) with per-corner radii.
float roundedBox(vec2 p, vec4 box, vec4 rx, vec4 ry)
{
    if (rx.x > 0.0 && ry.x > 0.0 && p.x < box.x + rx.x && p.y < box.y + ry.x)
        return ellipse(p - vec2(box.x + rx.x, box.y + ry.x), vec2(rx.x, ry.x));
    if (rx.y > 0.0 && ry.y > 0.0 && p.x > box.z - rx.y && p.y < box.y + ry.y)
        return ellipse(p - vec2(box.z - rx.y, box.y + ry.y), vec2(rx.y, ry.y));
    if (rx.z > 0.0 && ry.z > 0.0 && p.x > box.z - rx.z && p.y > box.w - ry.z)
        return ellipse(p - vec2(box.z - rx.z, box.w - ry.z), vec2(rx.z, ry.z));
    if (rx.w > 0.0 && ry.w > 0.0 && p.x < box.x + rx.w && p.y > box.w - ry.w)
        return ellipse(p - vec2(box.x + rx.w, box.w - ry.w), vec2(rx.w, ry.w));
    return max(max(box.x - p.x, p.x - box.z), max(box.y - p.y, p.y - box.w));
}

float coverage(float distance)
{
    return clamp(0.5 - distance, 0.0, 1.0);
}

vec4 gradient(Quad quad, vec2 p)
{
    vec2 axis = quad.line.zw - quad.line.xy;
    float t = clamp(dot(p - quad.line.xy, axis) / max(dot(axis, axis), 1e-6), 0.0, 1.0);
    uint first = quad.mode.y, count = quad.mode.z;
    vec4 result = unpackColour(stops[first].y);
    for (uint i = 1u; i < count; i++)
    {
        float from = uintBitsToFloat(stops[first + i - 1u].x), to = uintBitsToFloat(stops[first + i].x);
        if (t <= from)
            break;
        vec4 a = unpackColour(stops[first + i - 1u].y), b = unpackColour(stops[first + i].y);
        result = t >= to ? b : mix(a, b, (t - from) / max(to - from, 1e-6));
    }
    return result;
}

void main()
{
    Quad quad = quads[index];
    uint kind = quad.mode.x & 0xFFu, t = quad.mode.x >> 8;
    // A transformed quad is drawn in its own coordinates: distances there scaled by the transform's scale are pixels.
    vec2 p = gl_FragCoord.xy;
    float scale = 1.0;
    if (t != 0u)
    {
        if (clipped(transforms[t].outer, p))
            discard;
        p = toLocal(transforms[t], p);
        scale = transforms[t].offset.z;
    }
    if (clipped(quad.clip, p))
        discard;
    vec4 box = vec4(quad.rect.xy, quad.rect.xy + quad.rect.zw);
    float cover = coverage(roundedBox(p, box, quad.radiiX, quad.radiiY) * scale);
    vec4 paint;
    if (kind == 0u)
        paint = unpackColour(quad.colours.x);
    else if (kind == 1u)
        paint = gradient(quad, p);
    else
    {
        vec4 w = quad.widths;   // top, right, bottom, left
        vec4 inner = vec4(box.x + w.w, box.y + w.x, box.z - w.y, box.w - w.z);
        vec4 innerX = max(quad.radiiX - vec4(w.w, w.y, w.y, w.w), 0.0);
        vec4 innerY = max(quad.radiiY - vec4(w.x, w.x, w.z, w.z), 0.0);
        float inside = inner.z > inner.x && inner.w > inner.y ? coverage(roundedBox(p, inner, innerX, innerY) * scale) : 0.0;
        cover *= 1.0 - inside;
        // The side whose edge is nearest, relative to its width: corners split along the line between the outer and inner corner.
        const float far = 1e9;
        float top = w.x > 0.0 ? (p.y - box.y) / w.x : far, right = w.y > 0.0 ? (box.z - p.x) / w.y : far;
        float bottom = w.z > 0.0 ? (box.w - p.y) / w.z : far, left = w.w > 0.0 ? (p.x - box.x) / w.w : far;
        float nearest = min(min(top, right), min(bottom, left));
        uint side = nearest == top ? quad.colours.x : nearest == right ? quad.colours.y : nearest == bottom ? quad.colours.z : quad.colours.w;
        paint = unpackColour(side);
    }
    colour = vec4(paint.rgb, paint.a * cover * uintBitsToFloat(quad.mode.w));
}
