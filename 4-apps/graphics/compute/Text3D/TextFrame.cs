using System.Numerics;
using System.Runtime.InteropServices;

namespace OsNet.Samples.Vulkan;

/// <summary>text3d.comp's push constants (std430: each vec3 shares 16 bytes with the float after it).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct TextFrame
{
    public Vector3 Camera;
    public float Focal;
    public Vector3 Target;
    public float YawRadians;
    public float BobUnits;
    public uint Width;
    public uint Height;

    /// <summary>The pixel <paramref name="world"/> lands on, the way the shader casts its rays.</summary>
    public readonly (int X, int Y) Project(Vector3 world)
    {
        Vector3 forward = Vector3.Normalize(Target - Camera);
        Vector3 right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        Vector3 up = Vector3.Cross(right, forward);
        Vector3 d = world - Camera;
        float depth = Vector3.Dot(d, forward);
        float u = Vector3.Dot(d, right) * Focal / depth, v = -Vector3.Dot(d, up) * Focal / depth;
        return ((int)(u * 0.5f * Height + 0.5f * Width), (int)(v * 0.5f * Height + 0.5f * Height));
    }
}

/// <summary>The glyph layout of text3d.comp, as much as --check needs.</summary>
internal static class TextLayout
{
    public const float WordWidth = 4.155f, HalfDepth = 0.14f;
    public const float RingCentreX = 0.4f, RingCentreY = 0.5f, RingRadius = 0.305f;
    public const uint TextMask = 0xFF;

    /// <summary>A point of the word's front face with the word unturned (glyph x from the word's left edge).</summary>
    public static Vector3 Front(float x, float y) => new(x - WordWidth / 2, y, HalfDepth);
}
