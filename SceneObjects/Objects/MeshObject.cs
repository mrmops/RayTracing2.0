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
        public static bool ShowEdges { get; set; } = false;
        public static float EdgeWidth { get; set; } = 0.04f;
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

        // Выгружает все треугольники меша в плоский массив для GPU-рендера (compute-шейдер).
        // Нормали интерполируются по вершинам; если у меша их нет — берётся нормаль грани.
        public void ExportTriangles(List<GpuTriangle> output, int materialIndex)
        {
            var triCount = _indices.Length / 3;
            for (int i = 0; i < triCount; i++)
            {
                int ia = _indices[i * 3 + 0];
                int ib = _indices[i * 3 + 1];
                int ic = _indices[i * 3 + 2];

                var v0 = _vertices[ia];
                var v1 = _vertices[ib];
                var v2 = _vertices[ic];

                var hasNormals = _normals.Length > ia && _normals.Length > ib && _normals.Length > ic
                                 && _normals[ia] != Vector3.Zero;
                var faceNormal = Vector3.Normalize(Vector3.Cross(v1 - v0, v2 - v0));

                var hasUvs = _uvs.Length > ia && _uvs.Length > ib && _uvs.Length > ic;

                output.Add(new GpuTriangle
                {
                    V0 = v0,
                    V1 = v1,
                    V2 = v2,
                    N0 = hasNormals ? _normals[ia] : faceNormal,
                    N1 = hasNormals ? _normals[ib] : faceNormal,
                    N2 = hasNormals ? _normals[ic] : faceNormal,
                    TU0 = hasUvs ? _uvs[ia].X : 0f,
                    TV0 = hasUvs ? _uvs[ia].Y : 0f,
                    TU1 = hasUvs ? _uvs[ib].X : 0f,
                    TV1 = hasUvs ? _uvs[ib].Y : 0f,
                    TU2 = hasUvs ? _uvs[ic].X : 0f,
                    TV2 = hasUvs ? _uvs[ic].Y : 0f,
                    MaterialIndex = materialIndex
                });
            }
        }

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

        // A lane that has hit nothing yet. It has to be a number rather than a null reference:
        // the triangle each lane is closest to travels through the traversal inside a
        // Vector<int>, and only becomes a MeshTriangle once the traversal is over.
        private const int NoTriangle = -1;

        private const float DeterminantEpsilon = 1e-8f;

        // Vector<float>.Count rays down one BVH traversal. Compared with the scalar version
        // above, three things change and nothing else does:
        //
        //  - the box test returns a mask instead of a bool, and a node is skipped only once
        //    every lane has rejected it. One lane still interested drags the whole packet in.
        //  - the shrinking interval is per lane. `intersectionRayLength` is both the running
        //    best hit and the tMax the next box test prunes against, exactly as `t` is in the
        //    scalar loop, only Vector<float>.Count wide.
        //  - the hit is a triangle index, not a reference, until the traversal is over.
        //
        // What this does NOT change is how much work gets done: the lanes share an instruction
        // stream, so a packet costs whatever its least lucky ray costs. That pays for a bundle
        // of neighbouring primary rays, which descend into the same nodes; scattered secondary
        // rays end up walking each other's subtrees and are better off taking the scalar path
        // one at a time.
        public bool TryGetClosestIntersectionWithRaysPacket(
            in RayPacket rays,
            Vector<float> minRayLengthCoefficient,
            Vector<float> maxRayCoefficient,
            out Vector<float> intersectionRayLength,
            Span<IRenderObject?> renderObjects
        )
        {
            intersectionRayLength = maxRayCoefficient;
            renderObjects.Clear();

            if (_bvhRoot == null) return false;

            var hitTriangle = new Vector<int>(NoTriangle);

            var stack = new Stack<BVHNode>();
            stack.Push(_bvhRoot);
            while (stack.Count > 0)
            {
                var node = stack.Pop();

                var alive = node.Bounds.IntersectPacket(rays, minRayLengthCoefficient, intersectionRayLength);
                if (Vector.EqualsAll(alive, Vector<int>.Zero)) continue;

                if (node.TriIndices != null)
                {
                    foreach (var ti in node.TriIndices)
                    {
                        IntersectTrianglePacket(
                            ti,
                            rays,
                            minRayLengthCoefficient,
                            ref intersectionRayLength,
                            ref hitTriangle
                        );
                    }
                }
                else
                {
                    if (node.Left != null) stack.Push(node.Left);
                    if (node.Right != null) stack.Push(node.Right);
                }
            }

            // Lanes that hit nothing keep the maxRayCoefficient they came in with and a null
            // object, which is what the scalar TryGetClosestIntersection leaves behind too.
            var anyHit = false;
            for (var lane = 0; lane < Vector<int>.Count; lane++)
            {
                var ti = hitTriangle[lane];
                if (ti == NoTriangle) continue;

                renderObjects[lane] = _triangleRefs[ti];
                anyHit = true;
            }

            return anyHit;
        }

        // Moller-Trumbore the other way round: one triangle against the whole packet. Its three
        // vertices broadcast into registers once and stay there for every lane.
        //
        // Each `return false` of the scalar test becomes one more AND into an active mask.
        // There is nothing to return early from when the lanes share an instruction stream, and
        // the arithmetic below runs for the dead lanes regardless - masking them off is what
        // keeps their results from being written back. The all-lanes-dead checks are the only
        // genuine early-outs, and they earn their keep because a leaf is _bvhLeafSize triangles
        // deep and the mask only ever shrinks.
        private void IntersectTrianglePacket(
            int triIndex,
            in RayPacket rays,
            Vector<float> tMin,
            ref Vector<float> tBest,
            ref Vector<int> hitTriangle
        )
        {
            var a = _vertices[_indices[triIndex * 3 + 0]];
            var edge1 = _vertices[_indices[triIndex * 3 + 1]] - a;
            var edge2 = _vertices[_indices[triIndex * 3 + 2]] - a;

            var ax = new Vector<float>(a.X);
            var ay = new Vector<float>(a.Y);
            var az = new Vector<float>(a.Z);

            var e1x = new Vector<float>(edge1.X);
            var e1y = new Vector<float>(edge1.Y);
            var e1z = new Vector<float>(edge1.Z);

            var e2x = new Vector<float>(edge2.X);
            var e2y = new Vector<float>(edge2.Y);
            var e2z = new Vector<float>(edge2.Z);

            // pvec = direction x edge2
            var pvecX = rays.DirY * e2z - rays.DirZ * e2y;
            var pvecY = rays.DirZ * e2x - rays.DirX * e2z;
            var pvecZ = rays.DirX * e2y - rays.DirY * e2x;

            var det = e1x * pvecX + e1y * pvecY + e1z * pvecZ;

            var active = Vector.GreaterThanOrEqual(Vector.Abs(det), new Vector<float>(DeterminantEpsilon));
            if (Vector.EqualsAll(active, Vector<int>.Zero)) return;

            // A lane running parallel to the triangle divides by zero here. It is masked out
            // already, but the division still happens in its lane, and the Infinity it yields
            // would come back through the comparisons below as NaN - which compares false
            // against everything, including the checks meant to keep it out. So the dead lanes
            // get a harmless denominator instead of one that poisons the arithmetic.
            var invDet = Vector<float>.One / Vector.ConditionalSelect(active, det, Vector<float>.One);

            var tvecX = rays.OriginX - ax;
            var tvecY = rays.OriginY - ay;
            var tvecZ = rays.OriginZ - az;

            var u = (tvecX * pvecX + tvecY * pvecY + tvecZ * pvecZ) * invDet;
            active &= Vector.GreaterThanOrEqual(u, Vector<float>.Zero) & Vector.LessThanOrEqual(u, Vector<float>.One);
            if (Vector.EqualsAll(active, Vector<int>.Zero)) return;

            // qvec = tvec x edge1
            var qvecX = tvecY * e1z - tvecZ * e1y;
            var qvecY = tvecZ * e1x - tvecX * e1z;
            var qvecZ = tvecX * e1y - tvecY * e1x;

            var v = (rays.DirX * qvecX + rays.DirY * qvecY + rays.DirZ * qvecZ) * invDet;
            active &= Vector.GreaterThanOrEqual(v, Vector<float>.Zero) & Vector.LessThanOrEqual(u + v, Vector<float>.One);
            if (Vector.EqualsAll(active, Vector<int>.Zero)) return;

            var t = (e2x * qvecX + e2y * qvecY + e2z * qvecZ) * invDet;

            // The scalar caller applies this range check after the fact, on the value it got
            // back. Here it has to happen before the write-back: the ConditionalSelect below is
            // the only place left where one lane can be spared and another written.
            active &= Vector.GreaterThan(t, tMin) & Vector.LessThan(t, tBest);
            if (Vector.EqualsAll(active, Vector<int>.Zero)) return;

            tBest = Vector.ConditionalSelect(active, t, tBest);
            hitTriangle = Vector.ConditionalSelect(active, new Vector<int>(triIndex), hitTriangle);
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
                //// edge we are. It goes to 0 on an edge and to 1 on a vertex.
                if (ShowEdges && MathF.Min(alpha, MathF.Min(beta, gamma)) < EdgeWidth)
                {
                    return new MaterialData(EdgeColor, normal, EdgeParameters);
                }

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
