using System.Numerics;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.Lights;

public class DirectionLight : Light
{
    public Vector3 Direction;

    public DirectionLight(Vector3 direction, VecColor color, double intensity, float radius = 0.03f)
        : base(color, intensity, radius)
    {
        Direction = direction;
    }

    public override SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint)
    {
        return new SearchParameters(new Ray(crossPoint, Direction));
    }

    public override SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint, Vector3 jitter)
    {
        // A light with no position has no surface to sample across, so Radius is read as an
        // angular size instead - the sun subtends about half a degree, which is why its
        // shadows have an edge at all. Scaling the offset by the direction's own length keeps
        // that angle independent of however long the direction vector happens to be.
        var spread = Direction.Length() * Radius;
        return new SearchParameters(new Ray(crossPoint, Direction + jitter * spread));
    }

    public override Vector3 GetDirection(Vector3 point)
    {
        return Direction;
    }
}
