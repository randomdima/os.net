#version 450
// 4-apps/graphics/raster/Cubes: a unit cube turned about its own centre, then placed, sized and coloured per instance (CubesScene.cs keeps
// the vertex layouts and the push constants).

layout(location = 0) in vec3 position;
layout(location = 1) in vec3 normal;
layout(location = 2) in vec4 placement;     // xyz: centre, w: half the edge
layout(location = 3) in vec3 colour;
layout(location = 0) out vec3 shade;

layout(push_constant) uniform Frame
{
    mat4 viewProjection;
    float angle;    // radians about the vertical axis
    float tilt;     // radians about the horizontal axis, after the turn
} frame;

const vec3 Light = vec3(-0.37, 0.74, 0.56);

void main()
{
    float c = cos(frame.angle), s = sin(frame.angle), ct = cos(frame.tilt), st = sin(frame.tilt);
    mat3 turn = mat3(1, 0, 0, 0, ct, st, 0, -st, ct) * mat3(c, 0, -s, 0, 1, 0, s, 0, c);
    vec3 world = placement.xyz + turn * position * placement.w;
    gl_Position = frame.viewProjection * vec4(world, 1.0);
    shade = colour * (0.3 + 0.7 * max(dot(turn * normal, Light), 0.0));
}
