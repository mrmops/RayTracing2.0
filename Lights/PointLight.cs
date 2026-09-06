using System;
using System.Numerics;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.Lights;

public class PointLight : Light
{
    public Vector3 Location;

    public PointLight(Vector3 location, VecColor color, double intensity, float radius = 0.12f)
        : base(color, intensity, radius)
    {
        Location = location;
    }

    public override SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint)
    {
        return new SearchParameters(new Ray(crossPoint, Location - crossPoint), 0.001f, 1);
    }

    public override SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint, Vector3 jitter)
    {
        // The ray still ends at t = 1, so the target has to move rather than the length: a
        // blocker past the light must not count, whichever point on the light is being aimed at.
        var target = Location + jitter * Radius;
        return new SearchParameters(new Ray(crossPoint, target - crossPoint), 0.001f, 1);
    }

    public override Vector3 GetDirection(Vector3 point)
    {
        return Location - point;
    }

    // The same power spread over a sphere that grows with the square of its radius. Without
    // this a lamp lit the far wall of the room exactly as hard as the surface next to it, and
    // the scene lost every cue about how big it is.
    public override double GetAttenuation(Vector3 point)
    {
        var distanceSquared = (Location - point).LengthSquared();

        // A surface that has ended up practically inside the light would otherwise divide by
        // something near zero and blow up to infinity, taking the tone mapper with it.
        return 1.0 / Math.Max(distanceSquared, 1e-3f);
    }
}
