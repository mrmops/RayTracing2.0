using System.Collections.Generic;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.SceneObjects;

public interface ISceneObject
{
    IEnumerable<(float, IRenderObject)> FindIntersectedRayCoefficients(Ray ray);
    // Axis-aligned bounding box of the object in world coordinates
    RayTracing2._0.Infostructure.Bounds GetBounds();

    // Closest hit strictly inside (tMin, tMax). Objects carrying their own acceleration
    // structure override this to prune against tMax while they traverse; the default just
    // filters the full enumeration, which is all a handful of primitives needs.
    bool TryGetClosestIntersection(Ray ray, float tMin, float tMax, out float t, out IRenderObject? hit)
    {
        t = tMax;
        hit = null;

        foreach (var (length, renderObject) in FindIntersectedRayCoefficients(ray))
        {
            if (length > tMin && length < t)
            {
                t = length;
                hit = renderObject;
            }
        }

        return hit != null;
    }

    // Whether anything at all blocks the segment - shadow rays never need the nearest hit,
    // so implementations are free to bail out on the first one they find.
    bool IsIntersected(Ray ray, float tMin, float tMax) =>
        TryGetClosestIntersection(ray, tMin, tMax, out _, out _);
}
