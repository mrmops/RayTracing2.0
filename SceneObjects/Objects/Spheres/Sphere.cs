using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RayTracing2._0.Infostructure;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Materials.Models;

namespace RayTracing2._0.SceneObjects.Objects.Spheres;

public class Sphere : SphereBase, ISceneObject, IRenderObject
{
    public IMaterial Material { get; }

    public Sphere(Vector3 center, double radius, IMaterial material) : base(center, radius)
    {
        Material = material;
    }

    // Kept because ISceneObject asks for it, but nothing on the hot path goes through it any
    // more: both of the questions the renderer actually asks - nearest hit, and is anything in
    // the way - are answered below without an enumerator.
    public IEnumerable<(float, IRenderObject)> FindIntersectedRayCoefficients(Ray ray)
    {
        if (!TryGetIntersections(ray, out var near, out var far))
        {
            yield break;
        }

        yield return (near, this);
        yield return (far, this);
    }

    // The default implementation on ISceneObject enumerates FindIntersectedRayCoefficients and
    // filters what comes back, which for a sphere meant three heap objects - the iterator, the
    // LINQ Select wrapping it, and the enumerator the foreach pulled out of that - to deliver
    // two floats. Every camera ray, every reflection, every shadow ray and every ambient
    // occlusion ray paid for them.
    public bool TryGetClosestIntersection(Ray ray, float tMin, float tMax, out float t, out IRenderObject? hit)
    {
        t = tMax;
        hit = null;

        if (!TryGetIntersections(ray, out var near, out var far))
        {
            return false;
        }

        // Near first: if it is inside the interval it is the answer, and the far root is the
        // exit wound. Far still counts on its own when the ray started inside the sphere.
        if (near > tMin && near < t)
        {
            t = near;
            hit = this;
        }
        else if (far > tMin && far < t)
        {
            t = far;
            hit = this;
        }

        return hit != null;
    }

    // A shadow or occlusion ray only asks whether the segment is blocked, so there is nothing
    // to order and nothing to shrink - either root landing inside the interval ends it.
    public bool IsIntersected(Ray ray, float tMin, float tMax)
    {
        if (!TryGetIntersections(ray, out var near, out var far))
        {
            return false;
        }

        return (near > tMin && near < tMax) || (far > tMin && far < tMax);
    }

    public Bounds GetBounds()
    {
        return Bounds.FromSphere(Center, (float)Radius);
    }

    public MaterialData GetMaterialByIntersection(Vector3 intersectionPoint)
    {
        return MaterialData.FromMaterial(Material, GetNormalUnitVector(intersectionPoint));
    }
}