using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Collections.Generic;
using Assimp;
using System.IO;
using RayTracing2._0.SceneObjects.Objects.Models;
using RayTracing2._0.SceneObjects.Objects;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Materials.Models;
using RayTracing2._0.SceneObjects;

namespace RayTracing2._0.Utils
{
    public static class ModelImporter
    {
        // Import model via Assimp and convert to ISceneObject (MeshObject)
        public static IEnumerable<ISceneObject> Import(string path)
        {
            var ctx = new AssimpContext();
            var post = PostProcessSteps.Triangulate | PostProcessSteps.GenerateSmoothNormals | PostProcessSteps.JoinIdenticalVertices;
            var scene = ctx.ImportFile(path, post);
            var textures = scene.Textures;
            var dir = Path.GetDirectoryName(path) ?? string.Empty;
            var result = new List<ISceneObject>();

            foreach (var mesh in scene.Meshes)
            {
                // try get diffuse texture from material
                var mat = scene.Materials[mesh.MaterialIndex];

                // Base color / albedo
                var colorTex = ResolveTexture(mat, dir, TextureType.Diffuse, TextureType.BaseColor);

                // Normal map
                var normalTex = ResolveTexture(mat, dir, TextureType.Normals, TextureType.Height);

                // Material parameters (reflect / specular / refract / absorption).
                // In glTF it lives in the metallicRoughnessTexture slot, which the Assimp 5.0
                // glTF2 importer exposes as TextureType.Unknown.
                var paramsTex = ResolveTexture(mat, dir, TextureType.Unknown, TextureType.Metalness, TextureType.Roughness);

                var textureMaterial = new TextureMaterial(colorTex, normalTex, paramsTex);

                // Build arrays
                var vertexCount = mesh.VertexCount;
                var vertices = new Vector3[vertexCount];
                var uvs = new Vector2[vertexCount];
                var normals = new Vector3[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    vertices[i] = ToVec(mesh.Vertices[i]);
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

                var indices = new List<int>();
                foreach (var face in mesh.Faces)
                {
                    if (face.IndexCount < 3) continue;
                    // assume triangulated
                    indices.Add(face.Indices[0]);
                    indices.Add(face.Indices[1]);
                    indices.Add(face.Indices[2]);
                }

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

        private static Vector3 ToVec(Assimp.Vector3D v) => new Vector3(v.X, v.Z, v.Y);
    }
}
