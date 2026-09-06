using System.Numerics;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.SceneObjects.Materials.Models;

public record struct MaterialData(
    VecColor Color,
    Vector3 Normal,
    MaterialParameters Parameters
) {
    public static MaterialData FromMaterial(IMaterial material, Vector3 normal, VecColor? color = null) {
        return new MaterialData(
            color ?? material.Color,
            normal,
            // IMaterial keeps its doubles: those are authored by hand and read once, so the
            // narrowing happens here rather than through the shading loop.
            new MaterialParameters(
                (float)material.ReflectCoef,
                (float)material.SpecularCoef,
                (float)material.RefractiveCoef,
                (float)material.AbsorptionCoefficient
            )
        );
    }
}
