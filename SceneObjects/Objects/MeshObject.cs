using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Numerics;
using RayTracing2._0.Infostructure;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Objects.Spheres;
using RayTracing2._0.SceneObjects.Objects.Models;
using RayTracing2._0.SceneObjects.Materials.Models;

namespace RayTracing2._0.SceneObjects.Objects
{
    // MeshObject acts as an ISceneObject composed of many IRenderObject triangles
    public class MeshObject : ISceneObject
    {
        private readonly Vector3[] _vertices;
        private readonly Vector2[] _uvs;
        private readonly Vector3[] _normals;
        private readonly int[] _indices; // 3 indices per triangle
        private readonly TextureMaterial _material;
        private readonly MeshTriangle[] _triangleRefs;
        // per-mesh BVH
        private class BVHNode { public Bounds Bounds; public BVHNode? Left; public BVHNode? Right; public int[]? TriIndices; }
        private BVHNode? _bvhRoot;
        private int _bvhLeafSize = 8;

        // Wireframe overlay: points lying close to a triangle edge get a flat highlight
        // colour instead of the mesh texture. The width is a fraction of the triangle's
        // height (0..0.5), not a world distance, so the lines stay visible whatever the
        // triangles are sized like.
        public static bool ShowEdges { get; set; } = true;
        public static float EdgeWidth { get; set; } = 0.08f;
        public static VecColor EdgeColor { get; set; } = VecColor.FromColor(Color.Magenta);
        // Flat and opaque, so the highlight reads as a line and not as part of the surface.
        private static readonly MaterialParameters EdgeParameters = new(0, 500, 0, 1);

        public MeshObject(Vector3[] vertices, Vector2[] uvs, Vector3[] normals, int[] indices, TextureMaterial material)
        {
            _vertices = vertices;
            _uvs = uvs ?? new Vector2[vertices.Length];
            _normals = normals ?? new Vector3[vertices.Length];
            _indices = indices;
            _material = material;

            var triCount = _indices.Length / 3;
            _triangleRefs = new MeshTriangle[triCount];
            for (int i = 0; i < triCount; i++) _triangleRefs[i] = new MeshTriangle(this, i);
            BuildBVH();
        }

        public int GetTriangleCount() => _indices.Length / 3;
        public int GetVertexCount() => _vertices.Length;
        public TextureMaterial GetTextureMaterial() => _material;

        private const float MinRayLength = 0.0001f;

        public IEnumerable<(float, IRenderObject)> FindIntersectedRayCoefficients(Ray ray)
        {
            if (_bvhRoot == null)
            {
                yield break;
            }
            var stack = new Stack<BVHNode>();
            stack.Push(_bvhRoot);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!node.Bounds.Intersect(ray, MinRayLength, float.PositiveInfinity)) continue;
                if (node.TriIndices != null)
                {
                    foreach (var ti in node.TriIndices)
                    {
                        if (TryIntersectTriangle(ti, ray, out var t))
                        {
                            yield return (t, _triangleRefs[ti]);
                        }
                    }
                }
                else
                {
                    if (node.Left != null) stack.Push(node.Left);
                    if (node.Right != null) stack.Push(node.Right);
                }
            }
        }

        // Closest hit, shrinking the search interval as it goes: any node whose box lies past
        // the best hit so far is dropped outright. That pruning is what the enumerating version
        // above cannot do - it has no tMax to prune against - and it is what makes a mesh of
        // this size affordable.
        public bool TryGetClosestIntersection(Ray ray, float tMin, float tMax, out float t, out IRenderObject? hit)
        {
            t = tMax;
            hit = null;

            if (_bvhRoot == null) return false;

            var stack = new Stack<BVHNode>();
            stack.Push(_bvhRoot);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!node.Bounds.Intersect(ray, tMin, t)) continue;

                if (node.TriIndices != null)
                {
                    foreach (var ti in node.TriIndices)
                    {
                        if (TryIntersectTriangle(ti, ray, out var hitLength) && hitLength > tMin && hitLength < t)
                        {
                            t = hitLength;
                            hit = _triangleRefs[ti];
                        }
                    }
                }
                else
                {
                    if (node.Left != null) stack.Push(node.Left);
                    if (node.Right != null) stack.Push(node.Right);
                }
            }

            return hit != null;
        }

        // The same traversal, except a shadow ray only asks whether anything is in the way,
        // so the first hit ends it and there is no interval to shrink.
        public bool IsIntersected(Ray ray, float tMin, float tMax)
        {
            if (_bvhRoot == null) return false;

            var stack = new Stack<BVHNode>();
            stack.Push(_bvhRoot);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!node.Bounds.Intersect(ray, tMin, tMax)) continue;

                if (node.TriIndices != null)
                {
                    foreach (var ti in node.TriIndices)
                    {
                        if (TryIntersectTriangle(ti, ray, out var t) && t > tMin && t < tMax) return true;
                    }
                }
                else
                {
                    if (node.Left != null) stack.Push(node.Left);
                    if (node.Right != null) stack.Push(node.Right);
                }
            }

            return false;
        }

        // Moller-Trumbore
        private bool TryIntersectTriangle(int triIndex, Ray ray, out float t)
        {
            t = 0f;

            int ia = _indices[triIndex * 3 + 0];
            int ib = _indices[triIndex * 3 + 1];
            int ic = _indices[triIndex * 3 + 2];

            var a = _vertices[ia];
            var edge1 = _vertices[ib] - a;
            var edge2 = _vertices[ic] - a;

            var pvec = Vector3.Cross(ray.Direction, edge2);
            var det = Vector3.Dot(edge1, pvec);
            if (det > -1e-8f && det < 1e-8f) return false;

            var invDet = 1.0f / det;
            var tvec = ray.StartPoint - a;
            var u = Vector3.Dot(tvec, pvec) * invDet;
            if (u < 0 || u > 1) return false;

            var qvec = Vector3.Cross(tvec, edge1);
            var v = Vector3.Dot(ray.Direction, qvec) * invDet;
            if (v < 0 || u + v > 1) return false;

            t = Vector3.Dot(edge2, qvec) * invDet;
            return true;
        }

        public Bounds GetBounds()
        {
            if (_vertices.Length == 0) return new Bounds(new Vector3(0), new Vector3(0));
            Vector3 min = _vertices[0];
            Vector3 max = _vertices[0];
            foreach (var v in _vertices)
            {
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
            return new Bounds(min, max);
        }

        private void BuildBVH()
        {
            int triCount = _indices.Length / 3;
            if (triCount == 0) { _bvhRoot = null; return; }
            var triBounds = new Bounds[triCount];
            var centroids = new Vector3[triCount];
            for (int i = 0; i < triCount; i++)
            {
                int ia = _indices[i * 3 + 0];
                int ib = _indices[i * 3 + 1];
                int ic = _indices[i * 3 + 2];

                var a = _vertices[ia];
                var b = _vertices[ib];
                var c = _vertices[ic];

                var min = Vector3.Min(a, Vector3.Min(b, c));
                var max = Vector3.Max(a, Vector3.Max(b, c));
                triBounds[i] = new Bounds(min, max);
                centroids[i] = (min + max) * 0.5f;
            }

            int[] inds = Enumerable.Range(0, triCount).ToArray();

            BVHNode Build(int[] cur)
            {
                var node = new BVHNode();
                var b = triBounds[cur[0]];
                for (int j = 1; j < cur.Length; j++)
                {
                    b = Bounds.Union(b, triBounds[cur[j]]);
                }

                node.Bounds = b;
                if (cur.Length <= _bvhLeafSize)
                {
                    node.TriIndices = cur;
                    return node;
                }
                var cmin = new Vector3(float.MaxValue);
                var cmax = new Vector3(float.MinValue);
                for (int j = 0; j < cur.Length; j++) { var cc = centroids[cur[j]]; cmin = Vector3.Min(cmin, cc); cmax = Vector3.Max(cmax, cc); }
                var extent = cmax - cmin;
                int axis = 0; if (extent.Y > extent.X && extent.Y >= extent.Z) axis = 1; else if (extent.Z > extent.X && extent.Z > extent.Y) axis = 2;
                var pairs = cur.Select(idx => (idx, key: axis == 0 ? centroids[idx].X : axis == 1 ? centroids[idx].Y : centroids[idx].Z)).ToArray();
                System.Array.Sort(pairs, (p1, p2) => p1.key.CompareTo(p2.key));
                var sorted = pairs.Select(p => p.idx).ToArray();
                int mid = sorted.Length / 2;
                node.Left = Build(sorted.Take(mid).ToArray());
                node.Right = Build(sorted.Skip(mid).ToArray());
                return node;
            }

            _bvhRoot = Build(inds);
        }

        public void Translate(Vector3 offset)
        {
            for (int i = 0; i < _vertices.Length; i++) _vertices[i] += offset;
            // rebuild BVH bounds
            BuildBVH();
        }

        // Lightweight triangle wrapper to provide material lookup
        private class MeshTriangle : IRenderObject
        {
            private readonly MeshObject _mesh;
            private readonly int _triIndex;
            public MeshTriangle(MeshObject mesh, int triIndex)
            {
                _mesh = mesh;
                _triIndex = triIndex;
            }

            public MaterialData GetMaterialByIntersection(Vector3 intersectionPoint)
            {
                int ia = _mesh._indices[_triIndex * 3 + 0];
                int ib = _mesh._indices[_triIndex * 3 + 1];
                int ic = _mesh._indices[_triIndex * 3 + 2];

                var a = _mesh._vertices[ia];
                var b = _mesh._vertices[ib];
                var c = _mesh._vertices[ic];

                // barycentric
                var area = 0.5f * Vector3.Cross(b - a, c - a).Length();
                var areaPbc = 0.5f * Vector3.Cross(b - intersectionPoint, c - intersectionPoint).Length();
                var areaPca = 0.5f * Vector3.Cross(c - intersectionPoint, a - intersectionPoint).Length();
                var alpha = areaPbc / area;
                var beta = areaPca / area;
                var gamma = 1f - alpha - beta;

                var na = _mesh._normals.Length > ia ? _mesh._normals[ia] : Vector3.Zero;
                var nb = _mesh._normals.Length > ib ? _mesh._normals[ib] : Vector3.Zero;
                var nc = _mesh._normals.Length > ic ? _mesh._normals[ic] : Vector3.Zero;
                var normal = Vector3.Normalize(alpha * na + beta * nb + gamma * nc);

                // Each barycentric weight is the point's normalised distance to the edge
                // opposite its vertex, so the smallest of the three tells how close to any
                // edge we are. It goes to 0 on an edge and to 1 on a vertex.
                //if (ShowEdges && MathF.Min(alpha, MathF.Min(beta, gamma)) < EdgeWidth)
                //{
                //    return new MaterialData(EdgeColor, normal, EdgeParameters);
                //}

                var ta = _mesh._uvs[ia];
                var tb = _mesh._uvs[ib];
                var tc = _mesh._uvs[ic];
                var uv = alpha * ta + beta * tb + gamma * tc;

                // Derived per hit rather than cached: at ~10^6 triangles a stored basis would
                // cost more memory than the vertex data itself, and this is only reached once
                // per ray, on the surface that was actually shaded.
                var basis = TangentBasis.FromTriangle(normal, b - a, c - a, tb - ta, tc - ta);

                return _mesh._material.GetMaterialData(uv, basis);
            }
        }
    }
}
