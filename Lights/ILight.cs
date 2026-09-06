using System.Numerics;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.Lights;

public interface ILight
{
    SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint);

    // The same shadow ray, aimed at a point offset across the emitter instead of at its
    // centre. `jitter` is a vector in the unit sphere; what the light does with it is its own
    // business - a point light moves its position, a directional light tilts its direction.
    SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint, Vector3 jitter);

    Vector3 GetDirection(Vector3 point);

    // How much of the emitted intensity survives the trip to this point.
    double GetAttenuation(Vector3 point);
}
