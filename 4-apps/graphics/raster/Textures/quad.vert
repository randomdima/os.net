#version 450
// 4-apps/graphics/raster/Textures: one quad per draw from the vertex index alone, placed and given texture coordinates by the push
// constants (TexturesScene.cs keeps their layout and uses the same mapping in its check).

layout(push_constant) uniform Quad
{
    vec4 rect;          // x0, y0, x1, y1 in normalised device coordinates
    vec2 uvScale;
    vec2 uvOffset;
    int source;         // quad.frag's texture
} quad;

layout(location = 0) out vec2 uv;

const vec2 Corners[6] = vec2[](vec2(0, 0), vec2(1, 0), vec2(1, 1), vec2(0, 0), vec2(1, 1), vec2(0, 1));

void main()
{
    vec2 corner = Corners[gl_VertexIndex];
    gl_Position = vec4(mix(quad.rect.xy, quad.rect.zw, corner), 0.0, 1.0);
    uv = corner * quad.uvScale + quad.uvOffset;
}
