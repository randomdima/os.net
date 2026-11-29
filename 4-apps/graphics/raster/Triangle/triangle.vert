#version 450
// The triangle of 4-apps/graphics/raster/Triangle, turned by the push constants (TriangleFrame.cs keeps the same layout).

layout(location = 0) in vec2 position;
layout(location = 1) in vec3 colour;
layout(location = 0) out vec3 vertexColour;

layout(push_constant) uniform Frame
{
    float angle;    // radians, counter-clockwise on the screen
    float aspect;   // width / height: keeps the triangle's shape on any screen
    float scale;
} frame;

void main()
{
    float c = cos(frame.angle), s = sin(frame.angle);
    vec2 turned = vec2(c * position.x + s * position.y, -s * position.x + c * position.y) * frame.scale;
    gl_Position = vec4(turned.x / frame.aspect, turned.y, 0.0, 1.0);
    vertexColour = colour;
}
