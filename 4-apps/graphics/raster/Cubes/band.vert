#version 450
// 4-apps/graphics/raster/Cubes' translucent band across the lower part of the frame: two triangles from the vertex index alone
// (CubesScene.cs keeps the corners for its check).

const vec2 Corners[6] = vec2[](vec2(-0.9, 0.55), vec2(0.9, 0.55), vec2(0.9, 0.85), vec2(-0.9, 0.55), vec2(0.9, 0.85), vec2(-0.9, 0.85));

void main()
{
    gl_Position = vec4(Corners[gl_VertexIndex], 0.0, 1.0);
}
