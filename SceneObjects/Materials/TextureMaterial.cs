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

    // Отсутствующая текстура параметров — это матовый непрозрачный материал, а не белый
    // квадрат: белый читался бы как reflect=1 (чистое зеркало), exponent=512, refractive=2.
    // G кодирует показатель Фонга на отрезке MinSpecularExponent..MaxSpecularExponent,
    // 15/255 — это примерно 32.
    private static readonly Rgba32 DefaultParams = new(0, 15, 0, 255);

    public TextureMaterial(string colorTexture, string normalTexture, string materialParametersTexture, Vector3? colorTint = null)
        : this(colorTexture, normalTexture, _loadTexture(materialParametersTexture, DefaultParams), colorTint)
    {
    }

    // Вариант с уже готовой текстурой параметров (синтезированной, например, из
    // spec-gloss карты — см. GlossinessToParamsImage).
    public TextureMaterial(string colorTexture, string normalTexture, Image<Rgba32> paramsImage, Vector3? colorTint = null)
    {
        _colorTexture = _loadTexture(colorTexture, White);
        _normalTexture = _loadTexture(normalTexture, FlatNormal);
        _materialParametersTexture = paramsImage;

        // diffuseFactor/baseColorFactor из glTF — множитель к карте цвета (у девушки им
        // выкрашены волосы: сама карта белая). Альфу фактора не трогаем: у BLEND-материалов
        // Sketchfab она лжёт (0.04 при видимых волосах), реальная альфа живёт в текстуре.
        if (colorTint is { } tint && (tint.X < 0.999f || tint.Y < 0.999f || tint.Z < 0.999f))
        {
            _colorTexture.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var i = 0; i < row.Length; i++)
                    {
                        row[i].R = (byte)(row[i].R * tint.X);
                        row[i].G = (byte)(row[i].G * tint.Y);
                        row[i].B = (byte)(row[i].B * tint.Z);
                    }
                }
            });
        }
    }

    // Глянец -> показатель Фонга через шероховатость: exponent = 2/r^2 - 2, r = 1 - g,
    // зажато в кодируемый диапазон. g=0 — матовый минимум, g=0.8 — около 50.
    public static float GlossinessToSpecularExponent(float glossiness)
    {
        var roughness = Math.Max(1f - glossiness, 0.02f);
        var exponent = 2f / (roughness * roughness) - 2f;
        return Math.Clamp(exponent, MinSpecularExponent, MaxSpecularExponent);
    }

    // Строит текстуру параметров из карты specularGlossiness (KHR_materials_pbrSpecularGlossiness):
    // глянец живёт в альфа-канале и домножается на glossinessFactor материала. Остальные
    // каналы — нейтральные: без зеркальности, без преломления, полностью непрозрачный.
    // Цвет specular теряем: в нашей модели материала блик всегда белый.
    public static Image<Rgba32> GlossinessToParamsImage(Image<Rgba32> specGloss, float glossinessFactor)
    {
        var result = new Image<Rgba32>(specGloss.Width, specGloss.Height);
        for (var y = 0; y < specGloss.Height; y++)
        {
            for (var x = 0; x < specGloss.Width; x++)
            {
                var glossiness = specGloss[x, y].A / 255f * glossinessFactor;
                result[x, y] = new Rgba32(0, GlossinessByte(glossiness), 0, 255);
            }
        }

        return result;
    }

    // Плоская 1x1 params-текстура для материала, у которого глянец задан только фактором.
    public static Image<Rgba32> FlatParamsImage(float glossiness) =>
        new(1, 1, new Rgba32(0, GlossinessByte(glossiness), 0, 255));

    // Вариант полностью из синтезированных текстур — для материалов, собранных в коде
    // без файлов: сплошной цвет, нормаль плоская (отражения/преломления/глянец живут
    // в params). Сценам-примитивам файловые текстуры не нужны.
    public TextureMaterial(Image<Rgba32> colorImage, Image<Rgba32> paramsImage)
    {
        _colorTexture = colorImage;
        _normalTexture = new Image<Rgba32>(1, 1, FlatNormal);
        _materialParametersTexture = paramsImage;
    }

    private static byte GlossinessByte(float glossiness) =>
        (byte)Math.Clamp(
            (GlossinessToSpecularExponent(glossiness) - MinSpecularExponent)
            / (MaxSpecularExponent - MinSpecularExponent) * 255f,
            0f, 255f);

    // Проверка alpha-cutout по ПЛОЩАДИ треугольника в UV: есть ли внутри него хоть один
    // тексел с альфой >= cutoff. Теста по вершинам недостаточно: у hair-карточек пряди
    // проходят через середину длинных треугольников, а их вершины лежат в прозрачной зоне.
    public bool AnyOpaqueInTriangle(Vector2 uvA, Vector2 uvB, Vector2 uvC, float cutoff)
    {
        var a = _toTexelSpace(uvA);
        var b = _toTexelSpace(uvB);
        var c = _toTexelSpace(uvC);

        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        var maxX = Math.Min(_colorTexture.Width - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        var maxY = Math.Min(_colorTexture.Height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));

        if (minX > maxX || minY > maxY) return false;

        // Огромные треугольники (вся текстура) растеризуем по сетке, чтобы импорт не
        // превратился в перебор мегапикселей на треугольник.
        var area = (long)(maxX - minX + 1) * (maxY - minY + 1);
        var step = area > 4096 ? (int)MathF.Ceiling(MathF.Sqrt(area / 4096f)) : 1;

        var threshold = cutoff * 255f;

        for (var y = minY; y <= maxY; y += step)
        for (var x = minX; x <= maxX; x += step)
        {
            var p = new Vector2(x + 0.5f, y + 0.5f);
            if (!_insideTriangle(p, a, b, c)) continue;
            if (_colorTexture[x, y].A >= threshold) return true;
        }

        return false;
    }

    private Vector2 _toTexelSpace(Vector2 textureCoordinates)
    {
        // Хранимый диапазон -1..1 -> пиксельные координаты (край тексела — целое число).
        return new Vector2(
            (textureCoordinates.X + 1f) * 0.5f * _colorTexture.Width,
            (textureCoordinates.Y + 1f) * 0.5f * _colorTexture.Height
        );
    }

    private static bool _insideTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        var d1 = _cross(p, a, b);
        var d2 = _cross(p, b, c);
        var d3 = _cross(p, c, a);
        var hasNegative = d1 < 0 || d2 < 0 || d3 < 0;
        var hasPositive = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNegative && hasPositive);
    }

    private static float _cross(Vector2 p, Vector2 a, Vector2 b) =>
        (p.X - a.X) * (b.Y - a.Y) - (p.Y - a.Y) * (b.X - a.X);

    private static Image<Rgba32> _loadTexture(string path, Rgba32 fallback)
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

    // Текстуры материала для GPU-рендера: сырые RGBA-пиксели. Карта цвета помечается srgb —
    // под неё создаётся картинка формата R8G8B8A8_SRGB с аппаратным декодированием,
    // остальные читаются сырыми значениями, как в _sampleRaw.
    public GpuTexture ExportGpuColorTexture() => ExportGpuTexture(_colorTexture, srgb: true);
    public GpuTexture ExportGpuNormalTexture() => ExportGpuTexture(_normalTexture, srgb: false);
    public GpuTexture ExportGpuParametersTexture() => ExportGpuTexture(_materialParametersTexture, srgb: false);

    // Порог alpha-теста на GPU: пиксели карты цвета с альфой ниже него не рисуются и не
    // отбрасывают тень (волосы, ресницы). -1 — тест выключен, материал полностью непрозрачен.
    public float AlphaCutoff { get; set; } = -1f;

    // alphaMode BLEND из glTF: альфа дробная — поверхность видна на долю alpha, остаток
    // луча проходит насквозь (GPU-рендер). false — бинарный cutout по AlphaCutoff.
    public bool IsBlend { get; set; }

    private static GpuTexture ExportGpuTexture(Image<Rgba32> image, bool srgb)
    {
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(pixels);
        return new GpuTexture { Width = image.Width, Height = image.Height, Pixels = pixels, Srgb = srgb };
    }

    // Плоское приближение материала для GPU-рендера: средний цвет и средние параметры по
    // редкой сетке сэмплов (используются как фолбэк для текстурных каналов и для
    // отсутствующих текстур). Точность второго знака здесь ничего не решает, а полный
    // проход по текстуре 4096x4096 занял бы секунды.
    // Индексы текстур ссылаются на массив sampler2D в шейдере; -1 — текстуры нет.
    public GpuMaterial ExportApproxGpuMaterial(int colorTexture, int normalTexture, int paramsTexture)
    {
        var color = Vector3.Zero;
        var samples = 0;

        var xStep = Math.Max(1, _colorTexture.Width / 32);
        var yStep = Math.Max(1, _colorTexture.Height / 32);
        for (var y = 0; y < _colorTexture.Height; y += yStep)
        {
            for (var x = 0; x < _colorTexture.Width; x += xStep)
            {
                var texel = _colorTexture[x, y];
                color += new Vector3(
                    VecColor.SrgbToLinear(texel.R),
                    VecColor.SrgbToLinear(texel.G),
                    VecColor.SrgbToLinear(texel.B));
                samples++;
            }
        }

        color /= Math.Max(1, samples);

        float reflect = 0, specular = 0, refractive = 0, absorption = 0;
        samples = 0;

        xStep = Math.Max(1, _materialParametersTexture.Width / 32);
        yStep = Math.Max(1, _materialParametersTexture.Height / 32);
        for (var y = 0; y < _materialParametersTexture.Height; y += yStep)
        {
            for (var x = 0; x < _materialParametersTexture.Width; x += xStep)
            {
                var texel = _materialParametersTexture[x, y];
                reflect += texel.R / 255f;
                specular += MinSpecularExponent + texel.G / 255f * (MaxSpecularExponent - MinSpecularExponent);
                refractive += texel.B / 255f * MaxRefractiveIndex;
                absorption += texel.A / 255f;
                samples++;
            }
        }

        var count = Math.Max(1, samples);
        return new GpuMaterial
        {
            Color = color,
            Reflect = reflect / count,
            Specular = specular / count,
            Refractive = refractive / count,
            Absorption = absorption / count,
            AlphaCutoff = AlphaCutoff,
            Blend = IsBlend ? 1f : 0f,
            ColorTexture = colorTexture,
            NormalTexture = normalTexture,
            ParamsTexture = paramsTexture
        };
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
