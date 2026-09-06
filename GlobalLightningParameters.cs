using RayTracing2._0.Infostructure;

namespace RayTracing2._0;

public static class GlobalLightningParameters
{
    // Stand-in for the light this renderer never simulates: everything that would have reached
    // a surface after bouncing off the rest of the room. It used to be multiplied by an
    // intensity of zero, so a surface facing away from every light came out pure black - which
    // is a thing no room has ever done, and it is what made the shadows read as holes.
    public static double AmbientIntensity = 0.04;

    // A flat ambient term lights a crack in a wall as brightly as an open field. Ambient
    // occlusion is the cheap correction: each shaded point asks how much of the hemisphere
    // above it is actually open, and scales the ambient by the answer. 0 turns the test off
    // and goes back to the flat term.
    //
    // A handful of rays per point is far too few on its own, but each pixel already averages
    // SamplesPerPixelAxis^2 shading results, so the noise is being averaged down by the
    // supersampling that is running anyway.
    public static int AmbientOcclusionSamples = 2;

    // How far an occluder has to be to stop counting, in world units. Too large and every
    // surface in a closed room reads as occluded; too small and only contact shadows survive.
    public static float AmbientOcclusionRadius = 1.5f;

    // Shadow rays per light. One ray can only answer yes or no, which is a hard-edged shadow;
    // several rays aimed at different points across the light's Radius answer with a fraction,
    // and that fraction is the penumbra. Costs nothing on a light whose Radius is 0.
    public static int ShadowSamples = 4;

    // Photographic exposure, applied to linear radiance just before the tone curve. This is
    // the knob to reach for when the whole image is too dark or too bright - the light
    // intensities describe the scene, this describes the camera.
    public static float Exposure = 1.1f;

    public static VecColor AmbientLight => AmbientIntensity * VecColor.Full;
}
