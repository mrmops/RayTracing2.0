using System;
using System.Drawing;
using SixLabors.ImageSharp.PixelFormats;

namespace RayTracing2._0.Infostructure;

// Linear radiance, not display bytes. Everything between a texture fetch and the frame buffer
// works in this space: 1.0 is "as bright as a white surface lit head on", and values above it
// are ordinary rather than an error - a highlight or a light seen directly runs well past 1.
//
// The renderer used to carry 0..255 all the way through and clamp at the end, which cost it
// two separate things. Multiplying two sRGB values is not the same operation as multiplying
// the light they stand for, so every albedo-times-light product came out wrong, dark
// mid-tones worst of all. And the clamp turned everything brighter than white into flat white
// with no gradation left, which is why the scene had to have lights switched off to be
// readable at all: the comment in Scene about the diffuse sum reaching 310 against a ceiling
// of 255 is exactly this.
public struct VecColor
{
    // float components for SIMD-friendly arithmetic
    private float _r;
    private float _g;
    private float _b;

    public VecColor(float r, float g, float b)
    {
        _r = r;
        _g = g;
        _b = b;
    }

    public static VecColor Empty => new(0f, 0f, 0f);

    // Линейные компоненты — для выгрузки материалов в GPU-структуры (см. Scene.ExportGpuSpheres).
    public float R => _r;
    public float G => _g;
    public float B => _b;

    // Linear white: the radiance of a perfectly reflecting surface under a unit light.
    public static VecColor Full => new(1f, 1f, 1f);

    // sRGB is not a gamma curve with one exponent - it is a short linear ramp near black
    // joined to a 2.4 power curve - and the difference shows up exactly in the shadow detail
    // an approximation of 2.2 is supposed to preserve. 256 entries covers every byte a
    // texture can hold, so the transfer function is never evaluated at render time.
    private static readonly float[] SrgbToLinearTable = BuildSrgbToLinearTable();

    private static float[] BuildSrgbToLinearTable()
    {
        var table = new float[256];
        for (var i = 0; i < table.Length; i++)
        {
            var c = i / 255f;
            table[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        return table;
    }

    public static float SrgbToLinear(byte value) => SrgbToLinearTable[value];

    private static float LinearToSrgb(float value)
    {
        if (value <= 0f) return 0f;
        return value <= 0.0031308f
            ? value * 12.92f
            : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
    }

    // The ACES filmic curve as fitted by Krzysztof Narkowicz. Its job is to take an unbounded
    // radiance and land it in 0..1 while keeping the ordering: two highlights that differ by a
    // stop still differ after the curve, where a clamp would have made both of them white.
    // The toe also keeps the curve from crushing the darks that the ambient term now fills in.
    private static float ToneMap(float value)
    {
        const float a = 2.51f;
        const float b = 0.03f;
        const float c = 2.43f;
        const float d = 0.59f;
        const float e = 0.14f;

        var mapped = value * (a * value + b) / (value * (c * value + d) + e);
        return Math.Clamp(mapped, 0f, 1f);
    }

    // The tone curve always lands in 0..1, so the sRGB encode that follows it only ever sees
    // that range and can be tabulated over it. That takes three MathF.Pow calls per pixel out
    // of the frame - about one and a half million at 800x600 - and puts an array read in their
    // place. 4096 steps is sixteen table entries per output level, so the rounding is finer
    // than the byte it produces.
    private const int DisplayTableSize = 4096;

    private static readonly byte[] DisplayTable = BuildDisplayTable();

    private static byte[] BuildDisplayTable()
    {
        // One extra entry so that a tone-mapped value of exactly 1 has somewhere to land.
        var table = new byte[DisplayTableSize + 1];

        for (var i = 0; i < table.Length; i++)
        {
            var display = LinearToSrgb((float)i / DisplayTableSize);
            table[i] = (byte)Math.Clamp((int)MathF.Round(display * 255f), 0, 255);
        }

        return table;
    }

    private static int ToByte(float linear, float exposure)
    {
        var mapped = ToneMap(MathF.Max(0f, linear) * exposure);
        return DisplayTable[(int)(mapped * DisplayTableSize + 0.5f)];
    }

    public Color ToColor(float exposure = 1f) =>
        Color.FromArgb(255, ToByte(_r, exposure), ToByte(_g, exposure), ToByte(_b, exposure));

    public int ToPackedArgb(float exposure = 1f) =>
        (255 << 24) | (ToByte(_r, exposure) << 16) | (ToByte(_g, exposure) << 8) | ToByte(_b, exposure);

    // Values already in linear space - a filtered texture fetch, say - go through unchanged.
    public static VecColor FromLinear(float r, float g, float b) => new(r, g, b);

    // Byte colours are authored in sRGB, whether they come from a texture or from a
    // System.Drawing name, so they all decode on the way in.
    public static VecColor FromRgba(Rgba32 color) =>
        new(SrgbToLinearTable[color.R], SrgbToLinearTable[color.G], SrgbToLinearTable[color.B]);

    public static VecColor FromColor(Color color) =>
        new(SrgbToLinearTable[color.R], SrgbToLinearTable[color.G], SrgbToLinearTable[color.B]);

    // Per-component arithmetic with floats (SIMD friendly)
    public static VecColor operator +(VecColor c1, VecColor c2) => new(c1._r + c2._r, c1._g + c2._g, c1._b + c2._b);
    public static VecColor operator -(VecColor c1, VecColor c2) => new(c1._r - c2._r, c1._g - c2._g, c1._b - c2._b);
    public static VecColor operator *(VecColor c1, VecColor c2) => new(c1._r * c2._r, c1._g * c2._g, c1._b * c2._b);

    // Float overloads alongside the double ones. The shading path is float throughout, and
    // without these every scale by a coefficient widened three components to double and
    // narrowed them straight back. Overload resolution prefers these wherever the argument is
    // a float or narrower, and falls through to the double versions for anything wider.
    public static VecColor operator *(VecColor c1, float coef) => new(c1._r * coef, c1._g * coef, c1._b * coef);
    public static VecColor operator /(VecColor c1, float coef) => new(c1._r / coef, c1._g / coef, c1._b / coef);
    public static VecColor operator *(float coef, VecColor c1) => c1 * coef;

    public static VecColor operator *(VecColor c1, double coef) => new((float)(c1._r * coef), (float)(c1._g * coef), (float)(c1._b * coef));
    public static VecColor operator +(VecColor c1, double coef) => new((float)(c1._r + coef), (float)(c1._g + coef), (float)(c1._b + coef));
    public static VecColor operator /(VecColor c1, double coef) => new((float)(c1._r / coef), (float)(c1._g / coef), (float)(c1._b / coef));
    public static VecColor operator *(double coef, VecColor c1) => c1 * coef;
    public static VecColor operator +(double coef, VecColor c1) => c1 + coef;

    // A surface colour is a filter on the light that reaches it: an albedo channel of 1 lets
    // that channel through untouched, 0 swallows it. In linear space that is a plain product -
    // the /255 this used to carry was an artefact of both operands being byte magnitudes.
    public static VecColor Modulate(VecColor light, VecColor albedo) =>
        new(light._r * albedo._r, light._g * albedo._g, light._b * albedo._b);
}
