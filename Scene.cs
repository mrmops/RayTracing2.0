using RayTracing2._0.SceneObjects;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using RayTracing2._0.Infostructure;
using RayTracing2._0.Lights;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Materials.Models;
using RayTracing2._0.SceneObjects.Objects;
using RayTracing2._0.SceneObjects.Objects.Spheres;
using RayTracing2._0.Utils.Extensions;
using System.Runtime.Versioning; // added for SupportedOSPlatform

namespace RayTracing2._0;

public class Scene
{
    private readonly IReadOnlyCollection<ISceneObject> _sceneObjects = new List<ISceneObject> {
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
        new Lens(
            new Glass(
                VecColor.FromColor(Color.White),
                100,
                0.05
            ),
            new Vector3(0, 0, 7),
            1
        ),

        new Sphere(
            new Vector3(-2, 0, 4),
            1,
            new Glass(
                VecColor.FromColor(Color.Red),
                50,
                0.02
            )
        ),

        new Cube(
            new TextureMaterial(
                "Textures/colors.tga",
                "Textures/normals.tga",
                "Textures/parameters2.tga"
            ),
            // new Glass(
            //     VecColor.FromColor(Color.SlateGray),
            //     100,
            //     0.05
            // ),
            1,
            new Vector3(0f, 0.5f, 0)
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
    public int RayDepth { get; set; } = 4;

    private readonly IReadOnlyCollection<Light> _lights = new List<Light> {
        new PointLight(new Vector3(1, 2, 6), VecColor.FromColor(Color.White), 0.6),
        new DirectionLight(new Vector3(0, 4, -7), VecColor.FromColor(Color.Red), 0.2),
        new DirectionLight(new Vector3(9, 4, -7), VecColor.FromColor(Color.White), 0.6),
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
                    var copyStart = Stopwatch.GetTimestamp();
                    Marshal.Copy(packedBuffer, 0, data.Scan0, packedBuffer.Length);
                    Interlocked.Add(ref _copyTicks, Stopwatch.GetTimestamp() - copyStart);
                }
                else
                {
                    // copy line by line respecting stride (copy counts are in ints)
                    var copyStart = Stopwatch.GetTimestamp();
                    for (int row = 0; row < canvasHeight; row++)
                    {
                        var srcIndex = row * canvasWidth;
                        var dstPtr = IntPtr.Add(data.Scan0, row * stride);
                        Marshal.Copy(packedBuffer, srcIndex, dstPtr, canvasWidth);
                    }
                    Interlocked.Add(ref _copyTicks, Stopwatch.GetTimestamp() - copyStart);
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

        var start = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _traceRayCalls);

        iterationsLeft--;

        var searchParameters = new SearchParameters(ray, minRayCoefficient, maxRayCoefficient);

        var intersectionResult = TryGetTheClosestIntersectionWithTheScene(searchParameters);

        if (intersectionResult == null)
        {
            Interlocked.Add(ref _traceRayTicks, Stopwatch.GetTimestamp() - start);
            return null;
        }

        // record a hit
        Interlocked.Increment(ref _hitCount);

        var shadingStart = Stopwatch.GetTimestamp();
        var resultColor = CalculateResultColor(ray.Direction, iterationsLeft, intersectionResult.Value);
        Interlocked.Add(ref _shadingTicks, Stopwatch.GetTimestamp() - shadingStart);

        Interlocked.Add(ref _traceRayTicks, Stopwatch.GetTimestamp() - start);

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
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (Math.Abs(intersectionResult.MaterialData.Parameters.ReflectCoefficient - 1) < 0.00000000000000000001)
            {
                return FindReflectLight(
                    intersectionResult.IntersectedPoint,
                    intersectionResult.MaterialData.Normal,
                    direction,
                    iterationsLeft
                );
            }

            var reflection = intersectionResult.MaterialData.Parameters.ReflectCoefficient;

            var reflectedLight = reflection > 0
                ? FindReflectLight(
                    intersectionResult.IntersectedPoint,
                    intersectionResult.MaterialData.Normal,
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
                    intersectionResult.MaterialData.Normal,
                    iterationsLeft
                )
                : (VecColor.Empty, VecColor.Empty);


            var directLight = diffusedLight + primaryLight + GlobalLightningParameters.BackgroundLight;

            var calculateResultColor = reflectedLight
                                       + (directLight * absorptionCoefficient + refractedLight) * (1 - reflection);

            return calculateResultColor;
        }
        finally
        {
            Interlocked.Add(ref _shadingTicks, Stopwatch.GetTimestamp() - start);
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

        var par = (Math.Sqrt(
                       (refraction * refraction - 1)
                       / dotProduct * dotProduct + 1
                   )
                   - 1) * dotProduct;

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
        var start = Stopwatch.GetTimestamp();
        (IRenderObject, float)? result = null;
        var localMaximum = parameters.MaxRayCoefficient;

        foreach (var obj in _sceneObjects)
        {
            foreach (var (intersectionRayLength, renderObject) in obj.FindIntersectedRayCoefficients(parameters.Ray))
            {
                if (IsValidLength(parameters.MinRayLengthCoefficient, localMaximum, intersectionRayLength))
                {
                    localMaximum = intersectionRayLength;
                    result = new(renderObject, localMaximum);
                }
            }
        }

        Interlocked.Add(ref _intersectionTicks, Stopwatch.GetTimestamp() - start);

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
        int iterationsLeft
    )
    {
        var resultDiffused = VecColor.Empty;
        var resultPrimary = VecColor.Empty;

        foreach (var light in _lights)
        {
            var direction = light.GetDirection(pointToObject);
            var unitDirection = Vector3.Normalize(direction);

            var cos = Vector3.Dot(normalUnitVectorToPoint, unitDirection);

            if (cos <= 0)
            {
                continue;
            }

            var traceResult = TraceRay(new(pointToObject, direction), iterationsLeft, maxRayCoefficient: 1);
            VecColor lightColor;

            if (traceResult != null)
            {
                lightColor = traceResult.ResultColor;
            }
            else
            {
                lightColor = light.Color * light.Intensity;
                resultPrimary += lightColor * Math.Pow(cos, materialData.Parameters.SpecularCoefficient);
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
        return (VecColor.Intersection(resultDiffused, materialData.Color), resultPrimary);
    }
}
