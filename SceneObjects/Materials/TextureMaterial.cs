using System;
using System.Numerics;
using RayTracing2._0.Infostructure;
using RayTracing2._0.SceneObjects.Materials.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace RayTracing2._0.SceneObjects.Materials;

public class TextureMaterial
{
    // A refractive index has to reach past 1 - glass sits at ~1.57 - so the blue channel is
    // decoded over 0..MaxRefractiveIndex rather than the plain 0..1 the other channels use.
    private const float MaxRefractiveIndex = 2f;

    // The green channel is a Phong exponent, and an exponent is not a 0..1 quantity: the
    // materials written by hand in Scene use 100 and 500. The raw byte used to be handed
    // straight over, which made a channel of 0 mean an exponent of 0 - and x^0 is 1 at every
    // angle, so the "no highlight" end of the range painted the surface uniformly white
    // instead of leaving it matte. The byte now spans a usable range of exponents, and its
    // low end is a broad lobe rather than a degenerate one.
    private const float MinSpecularExponent = 2f;
    private const float MaxSpecularExponent = 512f;

    private Image<Rgba32> _colorTexture;
    private Image<Rgba32> _normalTexture;
    private Image<Rgba32> _materialParametersTexture;

    // A missing normal map has to fall back to the neutral tangent-space normal, not to white:
    // white decodes to (1, 1, 1) and skews the shading of every surface using it.
    private static readonly Rgba32 FlatNormal = new(128, 128, 255, 255);
    private static readonly Rgba32 White = new(255, 255, 255, 255);

    public TextureMaterial(string colorTexture, string normalTexture, string materialParametersTexture)
    {
        _colorTexture = _loadTexture(colorTexture, White);
        _normalTexture = _loadTexture(normalTexture, FlatNormal);
        _materialParametersTexture = _loadTexture(materialParametersTexture, White);
    }

    private Image<Rgba32> _loadTexture(string path, Rgba32 fallback)
    {
        Image<Rgba32> img;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            // create a 1x1 fallback texture
            img = new Image<Rgba32>(1, 1);
            img[0, 0] = fallback;
            return img;
        }

        img = Image.Load<Rgba32>(path);

        // The old cap of 1024 threw the detail away exactly when a textured surface fills much
        // of the screen, which is when it is being looked at. Four times that is 16x the bytes
        // per texture and still only a few tens of megabytes.
        const int maxDim = 4096;
        if (img.Width > maxDim || img.Height > maxDim)
        {
            var w = img.Width;
            var h = img.Height;
            var scale = Math.Min((float)maxDim / w, (float)maxDim / h);
            var newW = Math.Max(1, (int)(w * scale));
            var newH = Math.Max(1, (int)(h * scale));
            // Use ImageSharp processing extension
            img.Mutate(ctx => ctx.Resize(newW, newH));
        }
        return img;
    }

    public long GetApproxMemoryBytes()
    {
        long sum = 0;
        if (_colorTexture != null) sum += (long)_colorTexture.Width * _colorTexture.Height * 4;
        if (_normalTexture != null) sum += (long)_normalTexture.Width * _normalTexture.Height * 4;
        if (_materialParametersTexture != null) sum += (long)_materialParametersTexture.Width * _materialParametersTexture.Height * 4;
        return sum;
    }

    public MaterialData GetMaterialData(Vector2 textureCoordinates, TangentBasis basis)
    {
        var normalResult = _applyNormalMap(textureCoordinates, basis);
        var color = _getColor(textureCoordinates);
        var parameters = _getMaterialParameters(textureCoordinates);

        return new MaterialData(
            color,
            normalResult,
            parameters
        );
    }

    private MaterialParameters _getMaterialParameters(Vector2 textureCoordinates)
    {
        var texel = _sampleRaw(_materialParametersTexture, textureCoordinates);

        return new MaterialParameters(
            texel.X / 255f,
            MinSpecularExponent + texel.Y / 255f * (MaxSpecularExponent - MinSpecularExponent),
            texel.Z / 255f * MaxRefractiveIndex,
            texel.W / 255f
        );
    }

    private VecColor _getColor(Vector2 textureCoordinates)
    {
        var texel = _sampleLinear(_colorTexture, textureCoordinates);
        return VecColor.FromLinear(texel.X, texel.Y, texel.Z);
    }

    // The map stores its vectors in tangent space, where +Z always points out of the surface,
    // so they have to be rotated through the TBN frame. Adding the sample straight to the world
    // normal only lands correctly on surfaces that already face +Z - every other orientation
    // comes out tilted, and a face pointing at -Z cancels out into a NaN.
    private Vector3 _applyNormalMap(Vector2 textureCoordinates, TangentBasis basis)
    {
        var sample = _getNormal(textureCoordinates);

        var perturbed = basis.Tangent * sample.X
                        + basis.Bitangent * sample.Y
                        + basis.Normal * sample.Z;

        return perturbed.LengthSquared() > 1e-12f ? Vector3.Normalize(perturbed) : basis.Normal;
    }

    private Vector3 _getNormal(Vector2 textureCoordinates)
    {
        var normalData = _sampleRaw(_normalTexture, textureCoordinates);
        return new Vector3(
            _colorToUnitVectorRange(normalData.X),
            _colorToUnitVectorRange(normalData.Y),
            _colorToUnitVectorRange(normalData.Z)
        );
    }

    private float _colorToUnitVectorRange(float value)
    {
        return (value - 127.5f) / 127.5f;
    }

    // Bilinear fetch, in the texture's own 0..255 byte range. Nearest neighbour - which is
    // what this used to do - hands one texel back for a whole neighbourhood of surface, so a
    // texture seen up close comes out in blocks, and one seen at a distance crawls: the sample
    // point drifts over a texel boundary and the colour jumps.
    private Vector4 _sampleRaw(Image<Rgba32> texture, Vector2 textureCoordinates)
    {
        _resolveTexels(texture, textureCoordinates, out var x0, out var y0, out var fx, out var fy);

        var top = Vector4.Lerp(_texelRaw(texture, x0, y0), _texelRaw(texture, x0 + 1, y0), fx);
        var bottom = Vector4.Lerp(_texelRaw(texture, x0, y0 + 1), _texelRaw(texture, x0 + 1, y0 + 1), fx);

        return Vector4.Lerp(top, bottom, fy);
    }

    // The same fetch for a colour map, except each texel is decoded out of sRGB before it is
    // blended. Averaging the encoded bytes and decoding afterwards gives a different number:
    // the transfer curve is not linear, so the blend lands at the wrong brightness, most
    // visibly across a hard edge between a light texel and a dark one.
    private Vector4 _sampleLinear(Image<Rgba32> texture, Vector2 textureCoordinates)
    {
        _resolveTexels(texture, textureCoordinates, out var x0, out var y0, out var fx, out var fy);

        var top = Vector4.Lerp(_texelLinear(texture, x0, y0), _texelLinear(texture, x0 + 1, y0), fx);
        var bottom = Vector4.Lerp(_texelLinear(texture, x0, y0 + 1), _texelLinear(texture, x0 + 1, y0 + 1), fx);

        return Vector4.Lerp(top, bottom, fy);
    }

    private static void _resolveTexels(
        Image<Rgba32> texture,
        Vector2 textureCoordinates,
        out int x0,
        out int y0,
        out float fx,
        out float fy
    )
    {
        // The importer remaps UVs into -1..1; the texture itself is addressed over 0..1.
        var u = (textureCoordinates.X + 1f) * 0.5f;
        var v = (textureCoordinates.Y + 1f) * 0.5f;

        // Texel centres sit at half-integer positions, so this half-texel shift is what makes
        // the four weights come out symmetric around the sample point. Without it the image
        // slides by half a texel and the weights stop summing the way they should.
        var x = u * texture.Width - 0.5f;
        var y = v * texture.Height - 0.5f;

        x0 = (int)MathF.Floor(x);
        y0 = (int)MathF.Floor(y);
        fx = x - x0;
        fy = y - y0;
    }

    private static Vector4 _texelRaw(Image<Rgba32> texture, int x, int y)
    {
        var texel = texture[_validateRange(x, texture.Width), _validateRange(y, texture.Height)];
        return new Vector4(texel.R, texel.G, texel.B, texel.A);
    }

    private static Vector4 _texelLinear(Image<Rgba32> texture, int x, int y)
    {
        var texel = texture[_validateRange(x, texture.Width), _validateRange(y, texture.Height)];
        return new Vector4(
            VecColor.SrgbToLinear(texel.R),
            VecColor.SrgbToLinear(texel.G),
            VecColor.SrgbToLinear(texel.B),
            texel.A / 255f
        );
    }

    private static int _validateRange(int actual, int originSize)
    {
        // originSize is length; valid indices are 0..originSize-1
        if (originSize <= 0) return 0;
        return Math.Max(0, Math.Min(actual, originSize - 1));
    }
}
