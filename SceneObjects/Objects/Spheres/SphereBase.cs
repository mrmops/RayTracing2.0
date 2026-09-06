using System;
using System.Collections.Generic;
using System.Numerics;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.SceneObjects.Objects.Spheres;

public class SphereBase
{
    public readonly Vector3 Center;
    public readonly double Radius;
    private readonly double _squareRadius;

    public SphereBase(Vector3 center, double radius)
    {
        Center = center;
        Radius = radius;
        _squareRadius = radius * radius;
    }

    public Vector3 GetNormalUnitVector(Vector3 crossPoint)
    {
        var normalPoint = crossPoint - Center;
        return Vector3.Normalize(normalPoint);
    }

    // Both roots at once, ordered, through out parameters. The version this replaces was an
    // iterator handing back one float at a time, and a ray tracer asks this question a few
    // million times per frame: the iterator object alone outweighed the arithmetic inside it.
    //
    // The direction is not normalised, so `a` is its length squared rather than 1 and cannot
    // be dropped - but it is also strictly positive, which is what lets the roots come out in
    // order without a comparison.
    public bool TryGetIntersections(Ray ray, out float near, out float far)
    {
        near = 0f;
        far = 0f;

        var oc = ray.StartPoint - Center;

        var a = ray.DirectionDot;
        var b = 2 * Vector3.Dot(oc, ray.Direction);
        var c = Vector3.Dot(oc, oc) - _squareRadius;

        var discriminant = b * b - 4 * a * c;
        if (discriminant < 0)
        {
            return false;
        }

        var rootOfDiscriminant = Math.Sqrt(discriminant);
        var inverseDoubleA = 1.0 / (2 * a);

        near = (float)((-b - rootOfDiscriminant) * inverseDoubleA);
        far = (float)((-b + rootOfDiscriminant) * inverseDoubleA);

        return true;
    }

    public IEnumerable<float> GetIntersectedRayCoefficients(Ray ray)
    {
        if (!TryGetIntersections(ray, out var near, out var far))
        {
            yield break;
        }

        yield return far;
        yield return near;
    }
}