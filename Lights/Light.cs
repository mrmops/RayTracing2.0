using System.Numerics;
using RayTracing2._0.Infostructure;

namespace RayTracing2._0.Lights;

public abstract class Light : ILight
{
    public VecColor Color { get; protected set; }
    public double Intensity;

    // Size of the emitter. Zero is the mathematical point this renderer used to assume, and it
    // can only ever cast a shadow with a hard edge: one shadow ray, one yes-or-no answer.
    // Anything larger gets sampled at several points, and the fraction of them that reach the
    // surface is the penumbra - the softness scales with how far the blocker is from the
    // surface, which is what makes a soft shadow read as depth rather than as blur.
    public float Radius;

    public Light(VecColor color, double intensity, float radius = 0f)
    {
        Color = color;
        Intensity = intensity;
        Radius = radius;
    }

    public abstract SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint);

    public virtual SearchParameters GetSearchParametersForEclipsingObjects(Vector3 crossPoint, Vector3 jitter) =>
        GetSearchParametersForEclipsingObjects(crossPoint);

    public abstract Vector3 GetDirection(Vector3 point);

    // Nothing by default: a light with no position has no distance to fall off over.
    public virtual double GetAttenuation(Vector3 point) => 1;
}
