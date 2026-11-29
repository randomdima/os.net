#version 450
// Blended over what is drawn (source alpha), its colour kept in step with CubesScene.cs.

layout(location = 0) out vec4 colour;

void main()
{
    colour = vec4(1.0, 0.9, 0.4, 0.5);
}
