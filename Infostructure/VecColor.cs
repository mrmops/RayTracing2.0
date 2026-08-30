using System;
using System.Drawing;
using SixLabors.ImageSharp.PixelFormats;

namespace RayTracing2._0.Infostructure;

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
    public static VecColor Full => new(255f, 255f, 255f);

    public Color ToColor()
    {
        int ri = Math.Clamp((int)MathF.Round(_r), 0, 255);
        int gi = Math.Clamp((int)MathF.Round(_g), 0, 255);
        int bi = Math.Clamp((int)MathF.Round(_b), 0, 255);
        return Color.FromArgb(255, ri, gi, bi);
    }

    public int ToPackedArgb()
    {
        int ri = Math.Clamp((int)MathF.Round(_r), 0, 255);
        int gi = Math.Clamp((int)MathF.Round(_g), 0, 255);
        int bi = Math.Clamp((int)MathF.Round(_b), 0, 255);
        return (255 << 24) | (ri << 16) | (gi << 8) | bi;
    }

    public static VecColor FromRgba(Rgba32 color)
    {
        return new VecColor(color.R, color.G, color.B);
    }

    public static VecColor FromColor(Color color)
    {
        return new VecColor(color.R, color.G, color.B);
    }

    // Per-component arithmetic with floats (SIMD friendly)
    public static VecColor operator +(VecColor c1, VecColor c2) => new(c1._r + c2._r, c1._g + c2._g, c1._b + c2._b);
    public static VecColor operator -(VecColor c1, VecColor c2) => new(c1._r - c2._r, c1._g - c2._g, c1._b - c2._b);
    public static VecColor operator *(VecColor c1, VecColor c2) => new(c1._r * c2._r, c1._g * c2._g, c1._b * c2._b);

    public static VecColor operator *(VecColor c1, double coef) => new((float)(c1._r * coef), (float)(c1._g * coef), (float)(c1._b * coef));
    public static VecColor operator +(VecColor c1, double coef) => new((float)(c1._r + coef), (float)(c1._g + coef), (float)(c1._b + coef));
    public static VecColor operator /(VecColor c1, double coef) => new((float)(c1._r / coef), (float)(c1._g / coef), (float)(c1._b / coef));
    public static VecColor operator *(double coef, VecColor c1) => c1 * coef;
    public static VecColor operator +(double coef, VecColor c1) => c1 + coef;

    // Component-wise product in the same 0..255 space both operands live in: an albedo
    // channel of 255 lets the light through untouched, 0 swallows it. Plain operator* would
    // multiply the raw byte magnitudes and blow the result up by a factor of 255.
    public static VecColor Modulate(VecColor light, VecColor albedo) =>
        new(light._r * albedo._r / 255f, light._g * albedo._g / 255f, light._b * albedo._b / 255f);

    public static VecColor Intersection(VecColor c1, VecColor c2)
    {
        return new VecColor(MathF.Max(0f, MathF.Min(c1._r, c2._r)), MathF.Max(0f, MathF.Min(c1._g, c2._g)), MathF.Max(0f, MathF.Min(c1._b, c2._b)));
    }
}
