using System;
using System.Linq;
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
        // resize if too large to limit memory usage
        const int maxDim = 1024;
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
        var color = _getImageData(_materialParametersTexture, textureCoordinates);

        return new MaterialParameters(
            _colorToUnitRange(color.R),
            color.G,
            _colorToUnitRange(color.B) * MaxRefractiveIndex,
            _colorToUnitRange(color.A)
        );
    }

    private VecColor _getColor(Vector2 textureCoordinates)
    {
        return VecColor.FromRgba(_getImageData(_colorTexture, textureCoordinates));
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
        var normalData = _getImageData(_normalTexture, textureCoordinates);
        var normal = new Vector3(
            _colorToUnitVectorRange(normalData.R),
            _colorToUnitVectorRange(normalData.G),
            _colorToUnitVectorRange(normalData.B)
        );
        return normal;
    }

    private float _colorToUnitVectorRange(int value)
    {
        return (value - 127.5f) / 127.5f;
    }

    private float _colorToUnitRange(int value)
    {
        return value / 255f;
    }

    private Rgba32 _getImageData(Image<Rgba32> texture, Vector2 textureCoordinates)
    {
        var imageX = (int)(texture.Width * (textureCoordinates.X + 1) / 2f);
        var imageY = (int)(texture.Height * (textureCoordinates.Y + 1) / 2f);
        
        // Console.WriteLine($"{imageX}:{imageY} - {texture.Width}:{texture.Height}");

        return texture[
            _validateRange(imageX, texture.Width),
            _validateRange(imageY, texture.Height)
        ];
    }

    private static int _validateRange(int actual, int originSize)
    {
        // originSize is length; valid indices are 0..originSize-1
        if (originSize <= 0) return 0;
        return Math.Max(0, Math.Min(actual, originSize - 1));
    }
}