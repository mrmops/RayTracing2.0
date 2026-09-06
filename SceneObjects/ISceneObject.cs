using System;
using System.Collections.Generic;
using System.Numerics;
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

    // The packet counterpart of TryGetClosestIntersection: Vector<float>.Count rays share one
    // traversal. `intersectionRayLength` carries the hit distance of every lane and keeps that
    // lane's maxRayCoefficient where it missed; `renderObjects` takes what each lane hit and a
    // null where it missed, and has to be exactly Vector<float>.Count long.
    //
    // The hits cannot ride home in a Vector<T> the way the distances do - a SIMD register holds
    // numbers, not object references - which is the reason for the span. Objects that vectorise
    // this keep the reference out of the traversal entirely and carry an index instead.
    //
    // The default here is a lane-by-lane walk over the scalar path. It is no faster than
    // calling that path directly; it exists so that only the objects actually worth
    // vectorising - a mesh with a BVH and a triangle count to match - have to write the real one.
    bool TryGetClosestIntersectionWithRaysPacket(
        in RayPacket rays,
        Vector<float> minRayLengthCoefficient,
        Vector<float> maxRayCoefficient,
        out Vector<float> intersectionRayLength,
        Span<IRenderObject?> renderObjects
    )
    {
        Span<float> lengths = stackalloc float[Vector<float>.Count];
        var anyHit = false;

        for (var lane = 0; lane < Vector<float>.Count; lane++)
        {
            anyHit |= TryGetClosestIntersection(
                rays.GetRay(lane),
                minRayLengthCoefficient[lane],
                maxRayCoefficient[lane],
                out var length,
                out var hit
            );

            lengths[lane] = length;
            renderObjects[lane] = hit;
        }

        intersectionRayLength = new Vector<float>(lengths);
        return anyHit;
    }
}
