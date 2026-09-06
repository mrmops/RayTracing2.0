using System.Numerics;

namespace RayTracing2._0.Infostructure;

public struct SearchParametersPacket
{
    public RayPacket Rays { get; }

    public Vector<float> MinRayLengthCoefficient { get; }
    public Vector<float> MaxRayCoefficient { get; }

    public SearchParametersPacket(RayPacket rays, Vector<float> minRayLengthCoefficient, Vector<float> maxRayCoefficient)
    {
        Rays = rays;
        MinRayLengthCoefficient = minRayLengthCoefficient;
        MaxRayCoefficient = maxRayCoefficient;
    }
}