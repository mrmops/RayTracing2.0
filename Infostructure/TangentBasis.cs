using System;
using System.Numerics;

namespace RayTracing2._0.Infostructure;

// The frame a tangent-space normal map is written in: +X along growing U, +Y along growing V,
// +Z out of the surface. Without it a sampled normal cannot be rotated into world space.
public readonly struct TangentBasis
{
    public Vector3 Normal { get; }
    public Vector3 Tangent { get; }
    public Vector3 Bitangent { get; }

    public TangentBasis(Vector3 normal, Vector3 tangent, Vector3 bitangent)
    {
        Normal = normal;
        Tangent = tangent;
        Bitangent = bitangent;
    }

    // Derives the basis from a triangle's edges and the matching UV deltas. `normal` is taken
    // as authoritative - for a mesh it is the interpolated vertex normal, which is smoother
    // than anything the flat triangle could give.
    public static TangentBasis FromTriangle(
        Vector3 normal,
        Vector3 edgeAb,
        Vector3 edgeAc,
        Vector2 uvAb,
        Vector2 uvAc
    )
    {
        var determinant = uvAb.X * uvAc.Y - uvAc.X * uvAb.Y;

        // Degenerate or missing UVs leave the tangent direction undefined. Picking an arbitrary
        // one keeps the normal map merely rotated instead of turning the shading into NaNs.
        if (MathF.Abs(determinant) < 1e-12f)
        {
            var fallbackTangent = ArbitraryPerpendicular(normal);
            return new TangentBasis(normal, fallbackTangent, Vector3.Cross(normal, fallbackTangent));
        }

        var tangent = (edgeAb * uvAc.Y - edgeAc * uvAb.Y) / determinant;

        // Gram-Schmidt against the normal: the UV-derived tangent is generally not perpendicular
        // to it, and a skewed basis tilts every sampled normal.
        tangent -= normal * Vector3.Dot(normal, tangent);
        tangent = tangent.LengthSquared() > 1e-12f
            ? Vector3.Normalize(tangent)
            : ArbitraryPerpendicular(normal);

        var bitangent = Vector3.Cross(normal, tangent);

        // Mirrored UV islands flip the handedness of the frame; without this they would light
        // up as if the surface detail were inverted.
        var uvBitangent = (edgeAc * uvAb.X - edgeAb * uvAc.X) / determinant;
        if (Vector3.Dot(bitangent, uvBitangent) < 0)
        {
            bitangent = -bitangent;
        }

        return new TangentBasis(normal, tangent, bitangent);
    }

    // Basis for surfaces that carry no UV parameterisation of their own.
    public static TangentBasis FromNormal(Vector3 normal)
    {
        var tangent = ArbitraryPerpendicular(normal);
        return new TangentBasis(normal, tangent, Vector3.Cross(normal, tangent));
    }

    private static Vector3 ArbitraryPerpendicular(Vector3 normal)
    {
        var axis = MathF.Abs(normal.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        return Vector3.Normalize(Vector3.Cross(normal, axis));
    }
}
