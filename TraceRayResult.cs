using RayTracing2._0.Infostructure;

namespace RayTracing2._0;

// A readonly struct rather than a class. This is what TraceRay hands back, so one of these was
// allocated for every hit the renderer found - camera rays, reflections, refractions, all of
// them - and discarded as soon as the caller had read a colour out of it. The whole thing is
// eighty-odd bytes of value types; copying it costs less than allocating it and far less than
// collecting it afterwards.
public readonly struct TraceRayResult
{
    public readonly IntersectionResult IntersectionResult;
    public readonly VecColor ResultColor;

    public TraceRayResult(IntersectionResult intersectionResult, VecColor resultColor)
    {
        IntersectionResult = intersectionResult;
        ResultColor = resultColor;
    }
}
