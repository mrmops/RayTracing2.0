using RayTracing2._0.Infostructure;
using RayTracing2._0.Lights;
using RayTracing2._0.SceneObjects;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Materials.Models;
using RayTracing2._0.SceneObjects.Objects;
using RayTracing2._0.SceneObjects.Objects.Spheres;
using RayTracing2._0.Utils.Extensions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning; // added for SupportedOSPlatform
using System.Threading;
using System.Threading.Tasks;

namespace RayTracing2._0;

public class Scene
{
    public Scene()
    {
        BuildBVH();
    }
    // BVH uses Infostructure.Bounds (AABB) from Infostructure/Bounds.cs

    private class BVHNode
    {
        public global::RayTracing2._0.Infostructure.Bounds Bounds;
        public BVHNode? Left;
        public BVHNode? Right;
        public int[]? ObjectIndices; // leaf
    }

    private BVHNode? _bvhRoot;
    // BVH tuning
    public int BVHLeafSize { get; set; } = 8;
    private ISceneObject[]? _sceneObjectArray;

    private void BuildBVH()
    {
        var objs = _sceneObjects.ToArray();
        _sceneObjectArray = objs;
        var n = objs.Length;
        if (n == 0) { _bvhRoot = null; return; }

        var bounds = new Bounds[n];
        for (int i = 0; i < n; i++)
        {
            bounds[i] = objs[i].GetBounds();
        }

        int[] indices = Enumerable.Range(0, n).ToArray();

        BVHNode BuildNode(int[] inds)
        {
            var node = new BVHNode();
            if (inds.Length == 0) return node;

            // compute bounds
            var b = bounds[inds[0]];
            for (int i = 1; i < inds.Length; i++) b = Bounds.Union(b, bounds[inds[i]]);
            node.Bounds = b;

            if (inds.Length <= BVHLeafSize)
            {
                node.ObjectIndices = inds;
                return node;
            }

            // compute centroids and choose split axis
            var centroidMin = new Vector3(float.MaxValue);
            var centroidMax = new Vector3(float.MinValue);
            var centroids = new float[inds.Length];
            for (int i = 0; i < inds.Length; i++)
            {
                var ib = bounds[inds[i]];
                var c = (ib.Min + ib.Max) * 0.5f;
                centroidMin = Vector3.Min(centroidMin, c);
                centroidMax = Vector3.Max(centroidMax, c);
                // store temporarily X; will pick axis later
                centroids[i] = c.X;
            }

            var extent = centroidMax - centroidMin;
            int axis = 0;
            if (extent.Y > extent.X && extent.Y >= extent.Z) axis = 1;
            else if (extent.Z > extent.X && extent.Z > extent.Y) axis = 2;

            // prepare sortable pairs
            var pairs = new (int idx, float key)[inds.Length];
            for (int i = 0; i < inds.Length; i++)
            {
                var ib = bounds[inds[i]];
                var c = (ib.Min + ib.Max) * 0.5f;
                float key = axis == 0 ? c.X : (axis == 1 ? c.Y : c.Z);
                pairs[i] = (inds[i], key);
            }
            Array.Sort(pairs, (p1, p2) => p1.key.CompareTo(p2.key));
            var sorted = pairs.Select(p => p.idx).ToArray();
            int mid = sorted.Length / 2;
            var leftIdx = sorted.Take(mid).ToArray();
            var rightIdx = sorted.Skip(mid).ToArray();

            node.Left = BuildNode(leftIdx);
            node.Right = BuildNode(rightIdx);

            return node;
        }

        _bvhRoot = BuildNode(indices);
    }

    // Load model file and add imported scene objects into current scene
    public void LoadModel(string path)
    {
        try
        {
            var imported = Utils.ModelImporter.Import(path)?.ToList();
            if (imported == null || imported.Count == 0)
            {
                Console.WriteLine($"ModelImporter: no objects imported from {path}");
                return;
            }

            // add into scene object list
            _sceneObjects.AddRange(imported);

            // translate imported objects away from camera to avoid immediate overlap
            var offset = new Vector3(0, 0, 5f);
            foreach (var obj in imported)
            {
                if (obj is SceneObjects.Objects.MeshObject mo)
                {
                    mo.Translate(offset);
                }
            }

            // rebuild BVH to include new objects
            BuildBVH();

            Console.WriteLine($"ModelImporter: added {imported.Count} objects from {path}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"ModelImporter failed: {e.Message}");
        }
    }

    public void DumpStats()
    {
        int totalMeshes = _sceneObjects.Count;
        long totalTriangles = 0;
        long totalVertices = 0;
        long totalTextureBytes = 0;

        foreach (var obj in _sceneObjects)
        {
            if (obj is SceneObjects.Objects.MeshObject mo)
            {
                var tris = mo.GetTriangleCount();
                var verts = mo.GetVertexCount();
                totalTriangles += tris;
                totalVertices += verts;
                var mat = mo.GetTextureMaterial();
                if (mat != null) totalTextureBytes += mat.GetApproxMemoryBytes();
            }
        }

        Console.WriteLine($"Scene stats: meshes={totalMeshes}, triangles={totalTriangles}, vertices={totalVertices}, textureBytes={totalTextureBytes / 1024} KB");
    }
    private readonly List<ISceneObject> _sceneObjects = new List<ISceneObject> {
        new Sphere(
            new Vector3(0, -1, 2),
            1,
            new CustomMaterial(
                VecColor.FromColor(Color.Blue),
                0.3,
                500,
                2.5,
                0.5
            )
        ),
        //new Lens(
        //    new Glass(
        //        VecColor.FromColor(Color.White),
        //        100,
        //        0.05
        //    ),
        //    new Vector3(0, 0, 7),
        //    1
        //),

        //new Sphere(
        //    new Vector3(-2, 0, 4),
        //    1,
        //    new Glass(
        //        VecColor.FromColor(Color.Red),
        //        50,
        //        0.02
        //    )
        //),

         //cube removed to reduce initial scene complexity while testing imported model
         new Cube(
             new TextureMaterial(
                 "Textures/colors.tga",
                 "Textures/normals.tga",
                 "Textures/parameters3.tga"
             ),
             20,
             new Vector3(0f, 0f, 5f)
         ),

        // new Prism(
        //     2,
        //     new CustomMaterial(
        //         VecColor.FromColor(Color.Blue),
        //         0,
        //         100,
        //         0,
        //         1
        //     )
        // ),

        new Sphere(
            new Vector3(2, 0, 4),
            1,
            new CustomMaterial(
                VecColor.FromColor(Color.Green),
                1,
                500,
                0,
                1
            )
        ),

        new Sphere(
            new Vector3(0, -5001, 0),
            5000,
            new CustomMaterial(
                VecColor.FromColor(Color.Yellow),
                0,
                100,
                0,
                1
            )
        ),
    };

    // reusable packed pixel buffer to avoid per-frame allocations
    private int[] _packedBuffer = Array.Empty<int>();
    // tile size (rows per task) for partitioning; tunable for benchmarks
    public int TileSize { get; set; } = 16;

    // Measuring costs six QueryPerformanceCounter calls and five atomic increments per ray,
    // all hammering the same few cache lines from every worker thread - enough to dominate the
    // frame on its own. Benchmarks turn it on; normal rendering leaves it off.
    public bool EnableTelemetry { get; set; }

    private long TelemetryStart() => EnableTelemetry ? Stopwatch.GetTimestamp() : 0L;

    private void TelemetryAdd(ref long counter, long start)
    {
        if (EnableTelemetry) Interlocked.Add(ref counter, Stopwatch.GetTimestamp() - start);
    }

    private void TelemetryIncrement(ref long counter)
    {
        if (EnableTelemetry) Interlocked.Increment(ref counter);
    }

    // Telemetry counters (ticks measured with Stopwatch.GetTimestamp)
    private long _traceRayCalls;
    private long _traceRayTicks;
    private long _intersectionTicks;
    private long _shadingTicks;
    private long _copyTicks;
    private long _hitCount;

    public Vector3 CameraPosition = new(0, 0, 0);
    public Matrix4x4 RotationMatrix = Matrix4x4.Identity;
    private readonly float _lenghtToNearBorder = 1;

    // maximum recursion depth for rays (can be tuned)
    public int RayDepth { get; set; } = 30;

    private readonly IReadOnlyCollection<Light> _lights = new List<Light> {
        // Inside the cube, which spans X,Y in [-1, 1] and Z in [4, 6]. The imported mesh sits
        // in there too - X +-0.37, Y +-0.5, Z 4.53..5.47 - so these go in the gap between it
        // and the walls: one in front and to the right, one filling from the left, one behind.
        //new PointLight(new Vector3(0.7f, 0.7f, 4.4f), VecColor.FromColor(Color.Orange), 0.6),
        //new PointLight(new Vector3(-0.5f, 0.5f, 5), VecColor.FromColor(Color.White), 0.6),
        //new PointLight(new Vector3(0.5f, -0.6f, 5.5f), VecColor.FromColor(Color.White), 0.6),
        new PointLight(new Vector3(1.99f, 1.17f, 6.37f), VecColor.FromColor(Color.White), 0.6),
        // All four of these point along -Z, so every one of them lit the cube's front face at
        // once: the diffuse sum reached (310, 266, 266) against a ceiling of 255, and the normal
        // map had no headroom left to show up in. One was a duplicate of the other; the
        // remaining two are dimmed to keep the sum inside the range the shading can resolve.
        //new DirectionLight(new Vector3(0, 4, -7), VecColor.FromColor(Color.White), 0.2),
        //new DirectionLight(new Vector3(9, 4, -7), VecColor.FromColor(Color.White), 0.6),
        new DirectionLight(new Vector3(-9, 4, -7), VecColor.FromColor(Color.White), 0.6),
    };

    [SupportedOSPlatform("windows")]
    public async IAsyncEnumerable<Bitmap> StartRenderFrames(Size frameSize, Bitmap targetBitmap)
    {
        while (true)
        {
            yield return await _getFrame(frameSize, targetBitmap);
        }
    }

    // Render a single frame into the provided target bitmap.
    // Use this from the UI loop to control resizing and double-buffer swaps.
    [SupportedOSPlatform("windows")]
    public Task<Bitmap> RenderFrameAsync(Size frameSize, Bitmap targetBitmap) => _getFrame(frameSize, targetBitmap);

    [SupportedOSPlatform("windows")]
    private Task<Bitmap> _getFrame(Size frameSize, Bitmap targetBitmap)
    {
        return Task.Run(() =>
        {
            var stopWatch = new Stopwatch();
            stopWatch.Start();
            var rotationMatrix = RotationMatrix;
            var camera = CameraPosition; // simplified from new Vector3(...)

            var canvasHeight = frameSize.Height;
            var canvasWidth = frameSize.Width;

            var stepToPixel = (1f / canvasHeight);

            // ensure reusable packed buffer has required size
            var pixelCount = canvasWidth * canvasHeight;
            if (_packedBuffer.Length != pixelCount)
            {
                _packedBuffer = new int[pixelCount];
            }
            var packedBuffer = _packedBuffer;

            // fill background (SkyBlue) so pixels without hits have a background color
            var bg = Color.SkyBlue;
            int bgPacked = (bg.A << 24) | (bg.R << 16) | (bg.G << 8) | bg.B; // ARGB packed into int
            Array.Fill(packedBuffer, bgPacked);

            // tile height for partitioning (rows per task)
            var tileSize = TileSize;

            // Precompute rotated basis contributions to avoid Matrix.Transform per pixel
            var rotatedX = new Vector3[canvasWidth];
            var rotatedY = new Vector3[canvasHeight];
            var zPart = new Vector3(0, 0, _lenghtToNearBorder);
            var rotatedZ = Vector3.Transform(zPart, rotationMatrix);

            for (int px = 0; px < canvasWidth; px++)
            {
                var x = px - canvasWidth / 2;
                var vx = new Vector3(x * stepToPixel, 0f, 0f);
                rotatedX[px] = Vector3.Transform(vx, rotationMatrix);
            }
            for (int py = 0; py < canvasHeight; py++)
            {
                var y = -(py - canvasHeight / 2);
                var vy = new Vector3(0f, y * stepToPixel, 0f);
                rotatedY[py] = Vector3.Transform(vy, rotationMatrix);
            }

            var partitioner = Partitioner.Create(0, canvasHeight, tileSize);
            Parallel.ForEach(partitioner, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, range =>
            {
                for (int py = range.Item1; py < range.Item2; py++)
                {
                    var baseIndex = py * canvasWidth;
                    for (int px = 0; px < canvasWidth; px++)
                    {
                        // combine pre-rotated components instead of transforming per-pixel
                        var pixelDirectionRotated = rotatedX[px] + rotatedY[py] + rotatedZ;

                        var result = TraceRay(new(camera, pixelDirectionRotated), RayDepth);
                        if (result != null)
                        {
                            // avoid creating Color; use packed ARGB directly
                            int packed = result.ResultColor.ToPackedArgb();
                            packedBuffer[baseIndex + px] = packed;
                        }
                    }
                }
            });

            stopWatch.Stop();
            var ms = stopWatch.Elapsed.TotalMilliseconds;
            var pixelsPerSecond = (canvasWidth * (double)canvasHeight) / Math.Max(1e-6, stopWatch.Elapsed.TotalSeconds);
            Console.WriteLine($"Frame: {ms:F1} ms, {pixelsPerSecond:N0} px/s");

            // write directly into provided bitmap
            if (targetBitmap.Width != canvasWidth || targetBitmap.Height != canvasHeight)
                throw new ArgumentException("Target bitmap size does not match frame size.");

            if (targetBitmap.PixelFormat != PixelFormat.Format32bppArgb)
                throw new ArgumentException("Target bitmap must be Format32bppArgb.");

            var data = targetBitmap.LockBits(new Rectangle(0, 0, canvasWidth, canvasHeight), ImageLockMode.WriteOnly, targetBitmap.PixelFormat);
            try
            {
                var stride = data.Stride;
                // If stride equals width*4 we can copy directly
                if (stride == canvasWidth * 4)
                {
                    var copyStart = TelemetryStart();
                    Marshal.Copy(packedBuffer, 0, data.Scan0, packedBuffer.Length);
                    TelemetryAdd(ref _copyTicks, copyStart);
                }
                else
                {
                    // copy line by line respecting stride (copy counts are in ints)
                    var copyStart = TelemetryStart();
                    for (int row = 0; row < canvasHeight; row++)
                    {
                        var srcIndex = row * canvasWidth;
                        var dstPtr = IntPtr.Add(data.Scan0, row * stride);
                        Marshal.Copy(packedBuffer, srcIndex, dstPtr, canvasWidth);
                    }
                    TelemetryAdd(ref _copyTicks, copyStart);
                }
            }
            finally
            {
                targetBitmap.UnlockBits(data);
            }

            return targetBitmap;
        });
    }


    private Vector3 _calculateDirectionFromViewportCoordinates(int x, int y, float stepToPixel) =>
        new(
            x * stepToPixel,
            y * stepToPixel,
            _lenghtToNearBorder
        );

    private TraceRayResult? TraceRay(
        Ray ray,
        int iterationsLeft,
        float minRayCoefficient = 0.001f,
        float maxRayCoefficient = float.PositiveInfinity
    )
    {
        if (iterationsLeft == 0)
        {
            return null;
        }

        var start = TelemetryStart();
        TelemetryIncrement(ref _traceRayCalls);

        iterationsLeft--;

        var searchParameters = new SearchParameters(ray, minRayCoefficient, maxRayCoefficient);

        var intersectionResult = TryGetTheClosestIntersectionWithTheScene(searchParameters);

        if (intersectionResult == null)
        {
            TelemetryAdd(ref _traceRayTicks, start);
            return null;
        }

        // record a hit
        TelemetryIncrement(ref _hitCount);

        // CalculateResultColor times itself into _shadingTicks, so timing it again here would
        // double-count the shading and cost another pair of timestamps.
        var resultColor = CalculateResultColor(ray.Direction, iterationsLeft, intersectionResult.Value);

        TelemetryAdd(ref _traceRayTicks, start);

        return new TraceRayResult(
            intersectionResult.Value,
            resultColor
        );
    }

    private VecColor CalculateResultColor(
        Vector3 direction,
        int iterationsLeft,
        IntersectionResult intersectionResult
    )
    {
        var start = TelemetryStart();
        try
        {
            // The normal a surface is shaded with has to face the ray that hit it. Normals are
            // authored outward - the cube the whole scene sits inside hands out (-1,0,0) for
            // its left wall, and so on - so every back face had its normal pointing away from
            // the camera and from every light in the room: dot(N, L) came out negative for all
            // of them, the loop skipped each one, and the surface fell through to black.
            // Refraction keeps the unflipped normal, which is how it tells a ray entering the
            // surface from one leaving it.
            var geometricNormal = intersectionResult.MaterialData.Normal;
            var shadingNormal = Vector3.Dot(geometricNormal, direction) > 0
                ? -geometricNormal
                : geometricNormal;

            if (Math.Abs(intersectionResult.MaterialData.Parameters.ReflectCoefficient - 1) < 0.00000000000000000001)
            {
                return FindReflectLight(
                    intersectionResult.IntersectedPoint,
                    shadingNormal,
                    direction,
                    iterationsLeft
                );
            }

            var reflection = intersectionResult.MaterialData.Parameters.ReflectCoefficient;

            var reflectedLight = reflection > 0
                ? FindReflectLight(
                    intersectionResult.IntersectedPoint,
                    shadingNormal,
                    direction,
                    iterationsLeft
                ) * reflection
                : VecColor.Empty;

            var absorptionCoefficient = intersectionResult.MaterialData.Parameters.AbsorptionCoefficient;

            var refractedLight = intersectionResult.MaterialData.Parameters.AbsorptionCoefficient < 1
                ? FindRefractedLight(
                    intersectionResult.MaterialData,
                    intersectionResult.IntersectedPoint,
                    Vector3.Normalize(direction),
                    iterationsLeft
                ) * (1 - absorptionCoefficient)
                : VecColor.Empty;

            var (diffusedLight, primaryLight) = absorptionCoefficient > 0
                ? FindDiffusedAndPrimaryLight(
                    intersectionResult.MaterialData,
                    intersectionResult.IntersectedPoint,
                    shadingNormal,
                    direction
                )
                : (VecColor.Empty, VecColor.Empty);


            var directLight = diffusedLight + primaryLight + GlobalLightningParameters.BackgroundLight;

            var calculateResultColor = reflectedLight
                                       + (directLight * absorptionCoefficient + refractedLight) * (1 - reflection);

            return calculateResultColor;
        }
        finally
        {
            TelemetryAdd(ref _shadingTicks, start);
        }
    }

    private VecColor FindRefractedLight(
        MaterialData materialData,
        Vector3 intersectedPoint,
        Vector3 rayDirection,
        int iterationsLeft
    )
    {
        var refraction = materialData.Parameters.RefractiveCoefficient;
        var dotProduct = Vector3.Dot(rayDirection, materialData.Normal);

        if (dotProduct > 0)
        {
            refraction = 1.0 / refraction;
        }

        // Refracted direction as rayDirection + par * normal, keeping the tangential part
        // intact: par = (sqrt((n^2 - 1) / cos^2 + 1) - 1) * cos follows from Snell's law.
        var cosSquared = dotProduct * dotProduct;

        // A grazing ray has no usable cosine, and past the critical angle the radicand goes
        // negative - there is no refracted ray in either case, the surface acts as a mirror.
        var radicand = cosSquared > 0
            ? (refraction * refraction - 1) / cosSquared + 1
            : -1;

        if (radicand < 0)
        {
            return FindReflectLight(intersectedPoint, materialData.Normal, rayDirection, iterationsLeft);
        }

        var par = (Math.Sqrt(radicand) - 1) * dotProduct;

        var vector3 = (float)par * materialData.Normal;

        var refractiveDirection = rayDirection + vector3;

        var traceRayResult = TraceRay(new(intersectedPoint, refractiveDirection), iterationsLeft);

        var lenghtToIntersectPoint = traceRayResult != null
            ? (intersectedPoint - traceRayResult.IntersectionResult.IntersectedPoint).Length()
            : 0;

        return VecColor.Intersection(
                   traceRayResult?.ResultColor ?? VecColor.FromColor(Color.SkyBlue),
                   materialData.Color
               )
               * Math.Pow(Math.E, -1 * materialData.Parameters.AbsorptionCoefficient * lenghtToIntersectPoint);
    }

    private VecColor FindReflectLight(
        Vector3 intersectedPoint,
        Vector3 normalUnitVector,
        Vector3 rayDirectionVector,
        int iterationsLeft
    )
    {
        var negativeRayDirection = -1 * rayDirectionVector;
        var reflectDirection = 2 * normalUnitVector * Vector3.Dot(normalUnitVector, negativeRayDirection) -
                               negativeRayDirection;
        var rayTraceResult = TraceRay(new(intersectedPoint, reflectDirection), iterationsLeft);

        if (rayTraceResult != null)
        {
            var lenghtToIntersect =
                (intersectedPoint - rayTraceResult.IntersectionResult.IntersectedPoint).Length();
            return rayTraceResult.ResultColor * Math.Pow(Math.E, -0.01 * lenghtToIntersect);
        }

        return rayTraceResult?.ResultColor ?? VecColor.FromColor(Color.SkyBlue);
    }

    private IntersectionResult? TryGetTheClosestIntersectionWithTheScene(SearchParameters parameters)
    {
        var start = TelemetryStart();
        (IRenderObject, float)? result = null;
        var localMaximum = parameters.MaxRayCoefficient;

        // Traverse BVH
        if (_bvhRoot != null)
        {
            var stack = new Stack<BVHNode>();
            stack.Push(_bvhRoot);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!node.Bounds.Intersect(parameters.Ray, (float)parameters.MinRayLengthCoefficient, (float)localMaximum))
                    continue;

                if (node.ObjectIndices != null)
                {
                    foreach (var idx in node.ObjectIndices)
                    {
                        var obj = _sceneObjectArray![idx];

                        // Handing the object the interval found so far lets it prune its own
                        // acceleration structure against it, instead of enumerating every hit
                        // it has and letting us throw most of them away.
                        if (obj.TryGetClosestIntersection(
                                parameters.Ray,
                                parameters.MinRayLengthCoefficient,
                                localMaximum,
                                out var intersectionRayLength,
                                out var renderObject
                            ))
                        {
                            localMaximum = intersectionRayLength;
                            result = new(renderObject!, localMaximum);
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

        TelemetryAdd(ref _intersectionTicks, start);

        return result?.Let(
            value =>
            {
                var renderObject = value.Item1;
                var intersectionPoint = parameters.Ray.GetPointFromCoefficient(value.Item2);
                var materialData = renderObject.GetMaterialByIntersection(intersectionPoint);
                return new IntersectionResult(intersectionPoint, materialData);
            }
        );
    }

    private static bool IsValidLength(double tMin, double tMax, double t)
    {
        return t > tMin && t < tMax;
    }

    // Occlusion test for shadow rays. Unlike TryGetTheClosestIntersectionWithTheScene it stops
    // at the first blocker it meets - no nearest-hit search, no material lookup, and above all
    // no recursive shading of whatever happens to be in the way.
    private bool IsOccluded(Ray ray, float tMin, float tMax)
    {
        if (_bvhRoot == null) return false;

        var stack = new Stack<BVHNode>();
        stack.Push(_bvhRoot);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.Bounds.Intersect(ray, tMin, tMax)) continue;

            if (node.ObjectIndices != null)
            {
                foreach (var idx in node.ObjectIndices)
                {
                    if (_sceneObjectArray![idx].IsIntersected(ray, tMin, tMax)) return true;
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

    public TelemetrySnapshot CollectAndResetTelemetry(double frameMs, int pixelCount)
    {
        // Read and reset counters atomically
        var traceCalls = Interlocked.Exchange(ref _traceRayCalls, 0);
        var traceTicks = Interlocked.Exchange(ref _traceRayTicks, 0);
        var intersectionTicks = Interlocked.Exchange(ref _intersectionTicks, 0);
        var shadingTicks = Interlocked.Exchange(ref _shadingTicks, 0);
        var copyTicks = Interlocked.Exchange(ref _copyTicks, 0);
        var hitCount = Interlocked.Exchange(ref _hitCount, 0);

        double toMs = 1000.0 / Stopwatch.Frequency;

        return new TelemetrySnapshot
        {
            TimestampUtc = DateTime.UtcNow,
            FrameMs = frameMs,
            PixelCount = pixelCount,
            TraceRayCalls = traceCalls,
            TraceRayMs = traceTicks * toMs,
            IntersectionMs = intersectionTicks * toMs,
            ShadingMs = shadingTicks * toMs,
            CopyMs = copyTicks * toMs,
            HitCount = hitCount
        };
    }

    public record TelemetrySnapshot
    {
        public DateTime TimestampUtc { get; init; }
        public double FrameMs { get; init; }
        public int PixelCount { get; init; }
        public long TraceRayCalls { get; init; }
        public double TraceRayMs { get; init; }
        public double IntersectionMs { get; init; }
        public double ShadingMs { get; init; }
        public double CopyMs { get; init; }
        public long HitCount { get; init; }
    }

    private (VecColor, VecColor) FindDiffusedAndPrimaryLight(
        MaterialData materialData,
        Vector3 pointToObject,
        Vector3 normalUnitVectorToPoint,
        Vector3 rayDirection
    )
    {
        var resultDiffused = VecColor.Empty;
        var resultPrimary = VecColor.Empty;

        // Towards the camera, which is where a Phong highlight is measured from.
        var toViewer = -Vector3.Normalize(rayDirection);

        foreach (var light in _lights)
        {
            var direction = light.GetDirection(pointToObject);
            var unitDirection = Vector3.Normalize(direction);

            var cos = Vector3.Dot(normalUnitVectorToPoint, unitDirection);

            if (cos <= 0)
            {
                continue;
            }

            // A shadow ray only has to answer "is the light blocked?". It used to run a full
            // TraceRay, which shaded the blocker recursively - reflections, refractions and the
            // blocker's own shadow rays - once per light, per hit.
            //
            // How far along the ray a blocker still counts is the light's own business, and
            // each one already answers it: a point light stops at t = 1, where it sits, while a
            // directional light has no position to stop at and has to run to infinity. The
            // hardcoded t = 1 here was the point light's answer given to both, so a directional
            // light only cast shadows within one (unnormalised) direction vector of the surface.
            var shadowSearch = light.GetSearchParametersForEclipsingObjects(pointToObject);

            if (IsOccluded(
                    shadowSearch.Ray,
                    shadowSearch.MinRayLengthCoefficient,
                    shadowSearch.MaxRayCoefficient
                ))
            {
                continue;
            }

            var lightColor = light.Color * light.Intensity;

            // Phong measures the highlight between the mirror direction of the light and the
            // viewer. Raising dot(N, L) to the exponent instead - which is what this did - is
            // not a highlight at all: it peaks wherever the surface faces the light rather than
            // where it mirrors it towards the camera, so it moved the specular lobe onto the
            // diffuse term and made it a second, viewer-independent copy of it.
            var mirrorDirection = 2 * cos * normalUnitVectorToPoint - unitDirection;
            var specularCos = Vector3.Dot(mirrorDirection, toViewer);

            if (specularCos > 0)
            {
                resultPrimary += lightColor * Math.Pow(specularCos, materialData.Parameters.SpecularCoefficient);
            }

            resultDiffused += lightColor * cos;
        }

        /*foreach (var o in _sceneObjects)
        {
            var traceRayResult = TraceRay(pointToObject, (o.Location - pointToObject).Normalized(), iterationsLeft,
                maxRayCoefficient: 5);
            if(traceRayResult.Success)
            {
                var lenghtToIntersect = (traceRayResult.IntersectedPoint - traceRayResult.IntersectedPoint).Lenght;
                resultDiffused += traceRayResult.ResultColor * Math.Pow(Math.E, -0.01 * lenghtToIntersect);
            }
        }*/
        // The surface colour is a filter on the incoming light, not a ceiling on it. Taking the
        // per-channel minimum let a bright albedo pass light through untouched and clipped a
        // dark one to a flat plateau, so an unlit surface and a surface facing the light head
        // on came out the same shade as soon as the light exceeded the albedo.
        return (VecColor.Modulate(resultDiffused, materialData.Color), resultPrimary);
    }
}
