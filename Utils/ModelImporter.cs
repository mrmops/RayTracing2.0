using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Collections.Generic;
using System.Text.Json;
using Assimp;
using RayTracing2._0.SceneObjects.Objects.Models;
using RayTracing2._0.SceneObjects.Objects;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Materials.Models;
using RayTracing2._0.SceneObjects;

namespace RayTracing2._0.Utils
{
    public static class ModelImporter
    {
        // Имя папки с моделью внутри 3dobj — общее для Form1 и для --shot в Program.
        public const string DefaultModelDirectory = "girl";

        // Import model via Assimp and convert to ISceneObject (MeshObject)
        public static IEnumerable<ISceneObject> Import(string path)
        {
            var ctx = new AssimpContext();
            // PreTransformVertices запекает трансформации нод glTF в геометрию (и в нормали):
            // у Sketchfab-моделей корневая нода несёт поворот и масштаб (у girl — поворот и 0.1,
            // сырые вершины лежат на боку и 19 юнитов ростом). Раньше это обходили ручным
            // свапом Y/Z у вершин — причём только у вершин, поэтому нормали не совпадали с
            // геометрией, а модель с другой корневой матрицей вставала боком и в 10 раз больше.
            var post = PostProcessSteps.Triangulate
                       | PostProcessSteps.GenerateSmoothNormals
                       | PostProcessSteps.JoinIdenticalVertices
                       | PostProcessSteps.PreTransformVertices;
            var scene = ctx.ImportFile(path, post);
            var dir = Path.GetDirectoryName(path) ?? string.Empty;

            // Assimp 5.0 не читает KHR_materials_pbrSpecularGlossiness (у girl он в
            // extensionsRequired, то есть весь материал живёт именно там) и не отдаёт
            // alphaMode. Поэтому для .gltf материалы читаем из самого JSON, а слоты Assimp
            // остаются фолбэком для форматов без JSON рядом.
            var gltfMaterials = GltfMaterialInfo.Load(path);

            var result = new List<ISceneObject>();
            var materialCache = new Dictionary<int, TextureMaterial>();

            foreach (var mesh in scene.Meshes)
            {
                var info = gltfMaterials != null && mesh.MaterialIndex < gltfMaterials.Length
                    ? gltfMaterials[mesh.MaterialIndex]
                    : null;
                var mat = scene.Materials[mesh.MaterialIndex];

                // Полностью прозрачные меши без текстуры (ground с alpha 0, глазные оболочки,
                // слёзы) рендерить нечем: альфы у нас нет, непрозрачный чёрный кусок хуже,
                // чем ничего. У текстурных материалов с alpha-фактором ~0.04 (волосы girl)
                // фактор лжёт — реальная альфа в текстуре, такие меши оставляем.
                if (info is { Opacity: <= 0.05f, DiffusePath: null })
                {
                    Console.WriteLine($"  mesh '{mesh.Name}': skipped (fully transparent material)");
                    continue;
                }

                string colorTex;
                string normalTex;
                string paramsTex;
                if (info != null)
                {
                    colorTex = info.DiffusePath ?? string.Empty;
                    normalTex = info.NormalPath ?? string.Empty;
                    // У spec-gloss материалов текстуру specularGlossiness в слот параметров
                    // не кладём: там другой смысл каналов (RGB=specular color, A=glossiness),
                    // наш декодер прочитал бы её как мусор. Отсутствующая params-текстура —
                    // это матовый фолбэк TextureMaterial, а не белое зеркало.
                    paramsTex = info.ParamsPath ?? string.Empty;
                }
                else
                {
                    colorTex = ResolveTexture(mat, dir, TextureType.Diffuse, TextureType.BaseColor);
                    normalTex = ResolveTexture(mat, dir, TextureType.Normals, TextureType.Height);

                    // Material parameters (reflect / specular / refract / absorption).
                    // In glTF it lives in the metallicRoughnessTexture slot, which the Assimp 5.0
                    // glTF2 importer exposes as TextureType.Unknown.
                    paramsTex = ResolveTexture(mat, dir, TextureType.Unknown, TextureType.Metalness, TextureType.Roughness);
                }

                if (!materialCache.TryGetValue(mesh.MaterialIndex, out var textureMaterial))
                {
                    // У spec-gloss материалов нет params-текстуры в нашем формате, но есть
                    // глянец: синтезируем params из него (текстурный или плоский фактор).
                    if (info is { ParamsPath: null, SpecularGlossinessPath: not null }
                        && File.Exists(info.SpecularGlossinessPath))
                    {
                        using var specGloss = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(info.SpecularGlossinessPath);
                        textureMaterial = new TextureMaterial(
                            colorTex, normalTex,
                            TextureMaterial.GlossinessToParamsImage(specGloss, info.GlossinessFactor ?? 1f),
                            info.DiffuseTint);
                    }
                    else if (info is { ParamsPath: null, GlossinessFactor: not null })
                    {
                        textureMaterial = new TextureMaterial(
                            colorTex, normalTex,
                            TextureMaterial.FlatParamsImage(info.GlossinessFactor.Value),
                            info.DiffuseTint);
                    }
                    else
                    {
                        textureMaterial = new TextureMaterial(colorTex, normalTex, paramsTex, info?.DiffuseTint);
                    }

                    // Тот же порог, что в AnyOpaqueInTriangle, но на уровне пикселей:
                    // импорт выкидывает только полностью прозрачные треугольники, а в
                    // частично прозрачных шейдер добивает cutout потексельно.
                    textureMaterial.AlphaCutoff = info?.AlphaTestCutoff > 0 ? info.AlphaTestCutoff : -1f;
                    textureMaterial.IsBlend = info?.IsBlend == true;
                    materialCache[mesh.MaterialIndex] = textureMaterial;
                }

                // Build arrays
                var vertexCount = mesh.VertexCount;
                var vertices = new Vector3[vertexCount];
                var uvs = new Vector2[vertexCount];
                var normals = new Vector3[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    var v = mesh.Vertices[i];
                    vertices[i] = new Vector3(v.X, v.Y, v.Z);
                    if (mesh.HasTextureCoords(0))
                    {
                        var t = mesh.TextureCoordinateChannels[0][i];
                        uvs[i] = new Vector2(t.X * 2f - 1f, (1f - t.Y) * 2f - 1f);
                    }
                    else uvs[i] = Vector2.Zero;

                    if (mesh.HasNormals)
                    {
                        var n = mesh.Normals[i];
                        normals[i] = new Vector3(n.X, n.Y, n.Z);
                    }
                    else normals[i] = Vector3.Zero;
                }

                var indices = new List<int>(mesh.Faces.Count * 3);
                var alphaCutoff = info?.AlphaTestCutoff ?? 0f;
                var droppedTriangles = 0;
                foreach (var face in mesh.Faces)
                {
                    if (face.IndexCount < 3) continue;

                    // Alpha-cutout: треугольник, внутри которого в карте нет ни одного
                    // непрозрачного тексела (волосы, ресницы — это карточки с альфой),
                    // выбрасываем. Иначе карточки рисовались бы сплошными листами.
                    if (alphaCutoff > 0f
                        && !textureMaterial.AnyOpaqueInTriangle(
                            uvs[face.Indices[0]], uvs[face.Indices[1]], uvs[face.Indices[2]],
                            alphaCutoff))
                    {
                        droppedTriangles++;
                        continue;
                    }

                    // assume triangulated
                    indices.Add(face.Indices[0]);
                    indices.Add(face.Indices[1]);
                    indices.Add(face.Indices[2]);
                }

                Console.WriteLine(
                    $"  mesh '{mesh.Name}': {indices.Count / 3} triangles"
                    + (droppedTriangles > 0 ? $" ({droppedTriangles} dropped by alpha)" : string.Empty)
                    + $", color='{Path.GetFileName(colorTex)}', normal='{Path.GetFileName(normalTex)}', params='{Path.GetFileName(paramsTex)}'"
                );

                if (indices.Count > 0)
                {
                    result.Add(new MeshObject(vertices, uvs, normals, indices.ToArray(), textureMaterial));
                }
            }

            return result;
        }

        // Returns the first non-empty texture path among the given slots, resolved against the model directory.
        public static string ResolveTexture(Material mat, string dir, params TextureType[] types)
        {
            foreach (var type in types)
            {
                if (mat.GetMaterialTextureCount(type) == 0) continue;
                if (!mat.GetMaterialTexture(type, 0, out var texSlot)) continue;

                var path = texSlot.FilePath;
                if (string.IsNullOrWhiteSpace(path)) continue;

                return Path.IsPathRooted(path) ? path : Path.Combine(dir, path);
            }

            return string.Empty;
        }

        // Материал из JSON самого .gltf: текстуры (включая слоты из расширения
        // KHR_materials_pbrSpecularGlossiness), непрозрачность и порог альфа-теста.
        private sealed class GltfMaterialInfo
        {
            public string? DiffusePath;
            public string? NormalPath;
            public string? ParamsPath;
            public string? SpecularGlossinessPath;
            public float? GlossinessFactor;
            public float Opacity = 1f;
            public Vector3? DiffuseTint;
            public float AlphaTestCutoff;
            // alphaMode == BLEND: альфа дробная (волосы Sketchfab), а не бинарный cutout.
            public bool IsBlend;

            public static GltfMaterialInfo[]? Load(string modelPath)
            {
                if (!modelPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)) return null;

                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(modelPath));
                    var root = document.RootElement;
                    var dir = Path.GetDirectoryName(modelPath) ?? string.Empty;

                    string? TexturePath(JsonElement textureRef)
                    {
                        if (textureRef.ValueKind != JsonValueKind.Object
                            || !textureRef.TryGetProperty("index", out var indexElement))
                        {
                            return null;
                        }

                        var texture = root.GetProperty("textures")[indexElement.GetInt32()];
                        if (!texture.TryGetProperty("source", out var sourceElement)) return null;

                        var uri = root.GetProperty("images")[sourceElement.GetInt32()].GetProperty("uri").GetString();
                        return string.IsNullOrWhiteSpace(uri) ? null : Path.Combine(dir, uri);
                    }

                    static Vector3 FactorTint(JsonElement factor) => new(
                        factor[0].GetSingle(),
                        factor[1].GetSingle(),
                        factor[2].GetSingle()
                    );

                    var materials = root.GetProperty("materials");
                    var result = new GltfMaterialInfo[materials.GetArrayLength()];

                    for (var i = 0; i < result.Length; i++)
                    {
                        var material = materials[i];
                        var info = new GltfMaterialInfo();

                        if (material.TryGetProperty("extensions", out var extensions)
                            && extensions.TryGetProperty("KHR_materials_pbrSpecularGlossiness", out var specGloss))
                        {
                            if (specGloss.TryGetProperty("diffuseTexture", out var diffuseTexture))
                                info.DiffusePath = TexturePath(diffuseTexture);
                            if (specGloss.TryGetProperty("diffuseFactor", out var diffuseFactor)
                                && diffuseFactor.GetArrayLength() == 4)
                            {
                                info.Opacity = diffuseFactor[3].GetSingle();
                                info.DiffuseTint = FactorTint(diffuseFactor);
                            }
                            if (specGloss.TryGetProperty("specularGlossinessTexture", out var specGlossTexture))
                                info.SpecularGlossinessPath = TexturePath(specGlossTexture);
                            if (specGloss.TryGetProperty("glossinessFactor", out var glossinessFactor))
                                info.GlossinessFactor = glossinessFactor.GetSingle();
                        }
                        else if (material.TryGetProperty("pbrMetallicRoughness", out var metallicRoughness))
                        {
                            if (metallicRoughness.TryGetProperty("baseColorTexture", out var baseColorTexture))
                                info.DiffusePath = TexturePath(baseColorTexture);
                            if (metallicRoughness.TryGetProperty("baseColorFactor", out var baseColorFactor)
                                && baseColorFactor.GetArrayLength() == 4)
                            {
                                info.Opacity = baseColorFactor[3].GetSingle();
                                info.DiffuseTint = FactorTint(baseColorFactor);
                            }
                            if (metallicRoughness.TryGetProperty("metallicRoughnessTexture", out var metallicRoughnessTexture))
                                info.ParamsPath = TexturePath(metallicRoughnessTexture);
                        }

                        if (material.TryGetProperty("normalTexture", out var normalTexture))
                            info.NormalPath = TexturePath(normalTexture);

                        var alphaMode = material.TryGetProperty("alphaMode", out var alphaModeElement)
                            ? alphaModeElement.GetString()
                            : "OPAQUE";
                        if (alphaMode == "MASK")
                        {
                            info.AlphaTestCutoff = material.TryGetProperty("alphaCutoff", out var cutoffElement)
                                ? cutoffElement.GetSingle()
                                : 0.5f;
                        }
                        else if (alphaMode == "BLEND" && info.DiffusePath != null)
                        {
                            // Cutoff остаётся как порог отбраковки пустых треугольников,
                            // но рендер трактует альфу как дробную прозрачность.
                            info.AlphaTestCutoff = 0.5f;
                            info.IsBlend = true;
                        }

                        result[i] = info;
                    }

                    return result;
                }
                catch (Exception e)
                {
                    Console.WriteLine($"ModelImporter: failed to parse gltf materials ({e.Message}), falling back to Assimp slots");
                    return null;
                }
            }
        }
    }
}
