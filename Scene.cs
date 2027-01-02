using RayTracing2._0.Infostructure;
using RayTracing2._0.Lights;
using RayTracing2._0.SceneObjects;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Materials.Models;
using RayTracing2._0.SceneObjects.Objects;
using RayTracing2._0.SceneObjects.Objects.Spheres;
using RayTracing2._0.Utils.Extensions;
using SixLabors.ImageSharp.PixelFormats;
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

    // Depth of the deepest node, root counted as 0. A depth-first walk that pops a node and
    // pushes both of its children never holds more than _bvhDepth + 1 of them at once, which
    // is what makes a fixed-size stack enough.
    private int _bvhDepth;

    // Every walk of this tree used to open with `new Stack<BVHNode>()`: one per camera ray,
    // one per reflection and refraction ray, and one per shadow ray per light - millions of
    // allocations a frame, every one of them garbage by the time the walk returned. The tree
    // is built once and its depth is known, so a single array per thread serves every walk
    // that thread will ever run.
    //
    // Sharing one buffer is safe only because these walks never nest. A traversal is over
    // before shading starts, and shading is what spawns the reflection, refraction and shadow
    // rays that walk the tree again; the per-object BVH reached inside a leaf is a different
    // tree with a buffer of its own.
    [ThreadStatic] private static BVHNode[]? _traversalStack;

    private BVHNode[] RentTraversalStack()
    {
        var stack = _traversalStack;
        if (stack == null || stack.Length <= _bvhDepth)
        {
            stack = new BVHNode[_bvhDepth + 1];
            _traversalStack = stack;
        }

        return stack;
    }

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
        _bvhDepth = 0;

        BVHNode BuildNode(int[] inds, int depth)
        {
            if (depth > _bvhDepth) _bvhDepth = depth;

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

            node.Left = BuildNode(leftIdx, depth + 1);
            node.Right = BuildNode(rightIdx, depth + 1);

            return node;
        }

        _bvhRoot = BuildNode(indices, 0);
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
            var offset = new Vector3(0, -1f, 5f);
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
    // Вся сцена для GPU-рейтрейсера: сферы — аналитически, треугольники мешей и куба —
    // плоским массивом с BVH поверх, плюс текстуры и источники света.
    public GpuSceneData ExportGpuScene()
    {
        var spheres = new List<GpuSphere>();
        var materials = new List<GpuMaterial>();
        var materialIndices = new Dictionary<TextureMaterial, int>();
        var triangles = new List<GpuTriangle>();
        var textures = new List<GpuTexture>();
        var lights = new List<GpuLight>();

        // 1x1 — это фолбэк-текстуры, которые TextureMaterial создаёт для отсутствующих
        // файлов: выгружать их нет смысла, материал получит -1 и возьмёт плоское значение.
        int AddTexture(GpuTexture texture)
        {
            if (texture.Width == 1 && texture.Height == 1) return -1;
            textures.Add(texture);
            return textures.Count - 1;
        }

        int MaterialIndexFor(TextureMaterial material)
        {
            if (!materialIndices.TryGetValue(material, out var index))
            {
                index = materials.Count;
                materials.Add(material.ExportApproxGpuMaterial(
                    AddTexture(material.ExportGpuColorTexture()),
                    AddTexture(material.ExportGpuNormalTexture()),
                    AddTexture(material.ExportGpuParametersTexture())));
                materialIndices[material] = index;
            }

            return index;
        }

        foreach (var obj in _sceneObjects)
        {
            switch (obj)
            {
                case Sphere sphere:
                    var sphereMaterial = sphere.Material;
                    spheres.Add(new GpuSphere
                    {
                        Center = sphere.Center,
                        Radius = (float)sphere.Radius,
                        Color = new Vector3(sphereMaterial.Color.R, sphereMaterial.Color.G, sphereMaterial.Color.B),
                        Reflect = (float)sphereMaterial.ReflectCoef,
                        Specular = (float)sphereMaterial.SpecularCoef,
                        Refractive = (float)sphereMaterial.RefractiveCoef,
                        Absorption = (float)sphereMaterial.AbsorptionCoefficient
                    });
                    break;
                case MeshObject mesh:
                    mesh.ExportTriangles(triangles, MaterialIndexFor(mesh.GetTextureMaterial()));
                    break;
                case Cube cube:
                    cube.ExportTriangles(triangles, MaterialIndexFor(cube.Material));
                    break;
            }
        }

        foreach (var light in _lights)
        {
            var color = new Vector3(light.Color.R, light.Color.G, light.Color.B);
            switch (light)
            {
                case PointLight pointLight:
                    lights.Add(new GpuLight
                    {
                        Type = 0,
                        PositionOrDirection = pointLight.Location,
                        Color = color,
                        Intensity = (float)light.Intensity,
                        Radius = light.Radius
                    });
                    break;
                case DirectionLight directionLight:
                    lights.Add(new GpuLight
                    {
                        Type = 1,
                        PositionOrDirection = directionLight.Direction,
                        Color = color,
                        Intensity = (float)light.Intensity,
                        Radius = light.Radius
                    });
                    break;
            }
        }

        var triangleArray = triangles.ToArray();
        var nodes = GpuBvhBuilder.Build(triangleArray, out var bounds);

        Console.WriteLine($"GPU scene: {spheres.Count} spheres, {triangleArray.Length} triangles, {nodes.Length} BVH nodes, {materials.Count} materials, {textures.Count} textures, {lights.Count} lights");

        return new GpuSceneData
        {
            Spheres = spheres.ToArray(),
            Materials = materials.ToArray(),
            Triangles = triangleArray,
            BvhNodes = nodes,
            Bounds = bounds,
            Textures = textures.ToArray(),
            Lights = lights.ToArray()
        };
    }

    private readonly List<ISceneObject> _sceneObjects = new List<ISceneObject> {
        // Тестовые сферы выключены: их роль в витрине играют кубы ниже.
        //new Sphere(
        //    new Vector3(0, -1, 2),
        //    1,
        //    new CustomMaterial(
        //        VecColor.FromColor(Color.Blue),
        //        0.3,
        //        500,
        //        2.5,
        //        0.5
        //    )
        //),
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
        //    new Vector3(2, 0, 4),
        //    1,
        //    new Glass(
        //        VecColor.FromColor(Color.Red),
        //        50,
        //        0.02
        //    )
        //),

        // Комната: вся сцена живёт внутри неё (камера стартует в (0,0,0) — стена в
        // единице позади неё), стены текстурированные, пол — жёлтая сфера-«земля»
        // в конце списка. Размер 8: при большей комнате свет с затуханием 1/d²
        // просто не дотягивался до стен, и они тонули в темноте. Параметры — плоский
        // матовый: у parameters3.tga канал reflect ненулевой, и стены превращались
        // в зеркала с бесконечными повторами сцены.
        // new Cube(
        //     new TextureMaterial(SolidColor(new Rgba32(255, 255, 255)), ParamsImage(255, 0.95f, 0, 255)),
        //     // new TextureMaterial("Textures/colors.tga", "Textures/normals.tga", TextureMaterial.FlatParamsImage(0.1f)),
        //     8,
        //     new Vector3(0, 0, 5)
        // ),
        
        // Зеркальный куб: reflect=1, глянец 0.95 — отражает модель и цветные кубы
        // перед собой (стоит глубже них, иначе в кадре был бы просто белым:
        // отражать ему было бы нечего, кроме пустой передней стены).
        // new Cube(
        //     new TextureMaterial(SolidColor(new Rgba32(255, 255, 255)), ParamsImage(255, 0.95f, 0, 255)),
        //     2,
        //     new Vector3(-2f, 0, 6.5f)
        // ),
        
        // Стеклянный куб напротив: refractive = 200/255*2 ≈ 1.57, absorption = 0.05 —
        // преломление фона, Френель по рёбрам, лёгкое голубое тонирование сквозь него.
        // new Cube(
        //     new TextureMaterial(SolidColor(new Rgba32(220, 240, 255)), ParamsImage(0, 0.9f, 200, 13)),
        //     2,
        //     new Vector3(2f, 0, 6.5f)
        // ),
        
        // Глянцевые цветные кубы на полу: диффузный цвет + белый блик, на них же видны
        // мягкие тени от источника с радиусом.
        // new Cube(
        //     new TextureMaterial(SolidColor(new Rgba32(200, 30, 30)), ParamsImage(0, 0.8f, 0, 255)),
        //     1,
        //     new Vector3(-1f, -0.5f, 4f)
        // ),
        // new Cube(
        //     new TextureMaterial(SolidColor(new Rgba32(30, 170, 60)), ParamsImage(0, 0.8f, 0, 255)),
        //     1,
        //     new Vector3(1f, -0.5f, 4.3f)
        // ),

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

        // new Sphere(
        //     new Vector3(2, 0, 4),
        //     1,
        //     new CustomMaterial(
        //         VecColor.FromColor(Color.Transparent),
        //         1,
        //         500,
        //         0,
        //         1
        //     )
        // ),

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

    // Сплошной цвет 1x1 и params-текстура с ручными каналами (R — reflect, G — глянец,
    // B — refractive = value/255*2, A — absorption = value/255): материалы для
    // примитивов собираются в коде, без файлов.
    private static SixLabors.ImageSharp.Image<Rgba32> SolidColor(Rgba32 color) => new(1, 1, color);

    private static SixLabors.ImageSharp.Image<Rgba32> ParamsImage(byte reflect, float glossiness, byte refractive, byte absorption)
    {
        var image = TextureMaterial.FlatParamsImage(glossiness);
        var pixel = image[0, 0];
        image[0, 0] = new Rgba32(reflect, pixel.G, refractive, absorption);
        return image;
    }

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

    // Стартовая позиция: z=2, чтобы камера оказалась ВНУТРИ комнаты-витрины (стены
    // z ∈ [1, 9]) и сразу смотрела на модель и кубы, а не на внешнюю сторону фасада.
    public Vector3 CameraPosition = new(0, 0, 2);
    public Matrix4x4 RotationMatrix = System.Numerics.Matrix4x4.Identity;
    private readonly float _lenghtToNearBorder = 1;

    // maximum recursion depth for rays (can be tuned)
    public int RayDepth { get; set; } = 7;

    // Samples per pixel along one axis: 1 is the old single ray through the pixel centre, 2 is
    // a 2x2 grid, and so on. Every sample is a full ray tree of its own, so the cost is the
    // square of this - a knob for a still frame, not for flying the camera around.
    public int SamplesPerPixelAxis { get; set; } = 1;

    // Soft shadows and ambient occlusion answer their questions with a handful of random rays,
    // and a handful of random rays is a noisy answer: two occlusion samples can only report 0,
    // a half or 1, and inside a shadow - where the ambient term they scale is the only light
    // there is - that quantisation is the whole of the pixel's brightness. Hence the speckle.
    //
    // Rather than pay for enough samples in one frame, keep adding frames. The camera stands
    // still between one input and the next, so every frame after the first is free real estate:
    // each one draws new random samples, the running mean absorbs them, and the noise falls off
    // as one over the square root of the frame count. Moving the camera invalidates the mean
    // and starts it over, which is why the picture is noisy while flying and settles when you
    // stop. Turn it off and every frame stands alone, noise and all.
    public bool Accumulate { get; set; } = false;

    // How many frames the current mean is over. Resets to 0 whenever the camera moves.
    public int AccumulatedFrames => _accumulatedFrames;

    private VecColor[] _accumulationBuffer = Array.Empty<VecColor>();
    private int _accumulatedFrames;
    private Vector3 _accumulatedCamera;
    private Matrix4x4 _accumulatedRotation;
    private int _accumulatedSamplesPerAxis;

    // An array, not an IReadOnlyCollection. A foreach over an interface has to call
    // GetEnumerator through it, which boxes List's struct enumerator onto the heap - one
    // allocation for every point the renderer shades, and it shades a couple of million of
    // them a frame. Over an array the loop compiles down to an index.
    private readonly Light[] _lights = {
        // Inside the cube, which spans X,Y in [-1, 1] and Z in [4, 6]. The imported mesh sits
        // in there too - X +-0.37, Y +-0.5, Z 4.53..5.47 - so these go in the gap between it
        // and the walls: one in front and to the right, one filling from the left, one behind.
        //new PointLight(new Vector3(0.7f, 0.7f, 4.4f), VecColor.FromColor(Color.Orange), 0.6),
        //new PointLight(new Vector3(-0.5f, 0.5f, 5), VecColor.FromColor(Color.White), 0.6),
        //new PointLight(new Vector3(0.5f, -0.6f, 5.5f), VecColor.FromColor(Color.White), 0.6),
        // Intensity is no longer "how bright this looks" - it is emitted power, and what
        // reaches a surface is that divided by the square of the distance. The scene is a few
        // units across, so the divisor runs from about 4 to about 50 and the number in front
        // of it has to be that much larger than the old one to come out at the same place.
        // The radius is the softness knob. Wider gives a broader penumbra, which needs more
        // shadow rays to stay smooth and reads as a blurred shadow rather than a soft one if
        // it does not get them.
        new PointLight(new Vector3(1.99f, 1.17f, 6.37f), VecColor.FromColor(Color.White), 14, radius: 0.06f),
        // Заливка спереди-слева: основной источник стоит за моделью, и без него лицевая
        // сторона уходила в чистый силуэт. Радиус 0.15 — широкая полутень, витринно.
        new PointLight(new Vector3(-1.5f, 1.5f, 2.8f), VecColor.FromColor(Color.White), 6, radius: 0.15f),
        // All four of these point along -Z, so every one of them lit the cube's front face at
        // once: the diffuse sum reached (310, 266, 266) against a ceiling of 255, and the normal
        // map had no headroom left to show up in. That ceiling is gone - shading runs in
        // unbounded linear radiance and the tone curve is what brings it back down - so the
        // ones that were switched off to stay under it can come back if you want them.
        //new DirectionLight(new Vector3(0, 4, -7), VecColor.FromColor(Color.White), 0.2),
        //new DirectionLight(new Vector3(9, 4, -7), VecColor.FromColor(Color.White), 0.6),
        // Направленный свет в закрытой комнате бесполезен: теневой луч к бесконечности
        // упирается в стену, и весь источник в тени. Оставлен выключенным, иначе просто
        // жжём теневые лучи каждый кадр.
        //new DirectionLight(new Vector3(-9, 4, -7), VecColor.FromColor(Color.White), 0.8, radius: 0.015f),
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

            // A sample that hits nothing has to average in as the background, not be left out.
            // Dropping it would let a pixel straddling a silhouette average only its covered
            // samples and come out at full surface brightness - the same hard edge the
            // supersampling is there to remove, just computed more expensively.
            var backgroundColor = VecColor.FromColor(bg);

            // Shading now produces linear radiance with no ceiling, so the exposure and the
            // tone curve are what turn it into bytes. The prefill has to make the same trip:
            // otherwise an untouched pixel and a pixel whose ray missed come out two
            // different shades of sky.
            var exposure = GlobalLightningParameters.Exposure;
            int bgPacked = backgroundColor.ToPackedArgb(exposure);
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

            // Offsets of the sample grid from the pixel centre, in pixels. An NxN grid puts a
            // sample in the middle of each of the pixel's N^2 sub-cells, which for N = 1 lands
            // back on the centre and reproduces the single-sample image exactly.
            var samplesPerAxis = Math.Max(1, SamplesPerPixelAxis);
            var sampleCount = samplesPerAxis * samplesPerAxis;
            var sampleOffsets = new float[samplesPerAxis];
            for (int s = 0; s < samplesPerAxis; s++)
            {
                sampleOffsets[s] = (s + 0.5f) / samplesPerAxis - 0.5f;
            }

            // A fixed grid asks the same question every frame, so accumulating it would average
            // identical answers and converge on nothing. While accumulating, the sample lands
            // at a random point inside its sub-cell instead of at the centre - still one
            // sample per cell, so the coverage stays even, but a different one each frame. That
            // is what lets the edges keep improving after the noise has settled.
            var accumulate = Accumulate;

            var frameCount = 1;

            if (accumulate)
            {
                // The mean is only valid for the viewpoint it was gathered from. Anything that
                // changes what a pixel is looking at throws it away and starts again.
                var restart = _accumulationBuffer.Length != pixelCount
                              || camera != _accumulatedCamera
                              || rotationMatrix != _accumulatedRotation
                              || samplesPerAxis != _accumulatedSamplesPerAxis;

                if (restart)
                {
                    if (_accumulationBuffer.Length != pixelCount)
                    {
                        _accumulationBuffer = new VecColor[pixelCount];
                    }
                    else
                    {
                        Array.Clear(_accumulationBuffer);
                    }

                    _accumulatedFrames = 0;
                    _accumulatedCamera = camera;
                    _accumulatedRotation = rotationMatrix;
                    _accumulatedSamplesPerAxis = samplesPerAxis;
                }

                frameCount = ++_accumulatedFrames;
            }
            else
            {
                _accumulatedFrames = 0;
            }

            var accumulationBuffer = _accumulationBuffer;

            // Moving a sample off the pixel centre is a step along the rotated screen axes.
            // The rotation is linear, so one rotated unit step per axis scales to any offset
            // and the per-pixel rotations above stay reusable. TransformNormal rather than
            // Transform: these are directions, and a step must not pick up a translation.
            var screenStepX = Vector3.TransformNormal(new Vector3(1f, 0f, 0f), rotationMatrix) * stepToPixel;
            var screenStepY = Vector3.TransformNormal(new Vector3(0f, -1f, 0f), rotationMatrix) * stepToPixel;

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

                        VecColor pixelColor;

                        if (sampleCount == 1 && !accumulate)
                        {
                            var result = TraceRay(new(camera, pixelDirectionRotated), RayDepth);
                            pixelColor = result?.ResultColor ?? backgroundColor;
                        }
                        else
                        {
                            var sampled = VecColor.Empty;

                            for (int sy = 0; sy < samplesPerAxis; sy++)
                            {
                                var offsetY = accumulate
                                    ? (sy + (float)Rng.NextDouble()) / samplesPerAxis - 0.5f
                                    : sampleOffsets[sy];

                                var rowDirection = pixelDirectionRotated + offsetY * screenStepY;

                                for (int sx = 0; sx < samplesPerAxis; sx++)
                                {
                                    var offsetX = accumulate
                                        ? (sx + (float)Rng.NextDouble()) / samplesPerAxis - 0.5f
                                        : sampleOffsets[sx];

                                    var sampleDirection = rowDirection + offsetX * screenStepX;

                                    var sample = TraceRay(new(camera, sampleDirection), RayDepth);
                                    sampled += sample?.ResultColor ?? backgroundColor;
                                }
                            }

                            pixelColor = sampled / sampleCount;
                        }

                        // Averaging happens in linear radiance, before the tone curve. Doing it
                        // the other way round - tone mapping each sample and averaging the
                        // bytes - would let the curve compress the bright sample first and the
                        // edge would come out biased towards the dark side of it. The same
                        // argument applies to the running sum across frames, which is why the
                        // buffer holds radiance rather than pixels.
                        if (accumulate)
                        {
                            var running = accumulationBuffer[baseIndex + px] + pixelColor;
                            accumulationBuffer[baseIndex + px] = running;
                            pixelColor = running / frameCount;
                        }

                        packedBuffer[baseIndex + px] = pixelColor.ToPackedArgb(exposure);
                    }
                }
            });

            stopWatch.Stop();
            var ms = stopWatch.Elapsed.TotalMilliseconds;
            var pixelsPerSecond = (canvasWidth * (double)canvasHeight) / Math.Max(1e-6, stopWatch.Elapsed.TotalSeconds);
            Console.WriteLine(
                $"Frame: {ms:F1} ms, {pixelsPerSecond:N0} px/s, {samplesPerAxis}x{samplesPerAxis} spp"
                + (accumulate ? $", {frameCount} accumulated" : string.Empty)
            );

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

    private List<TraceRayResult?>? TraceFirstRaysPacket(
        RayPacket rayPacket,
        int iterationsLeft,
        float minRayCoefficient = 0.001f,
        float maxRayCoefficient = float.PositiveInfinity
        )
    {
        var start = TelemetryStart();
        TelemetryIncrement(ref _traceRayCalls);

        iterationsLeft--;

        var searchParameters = new SearchParametersPacket(rayPacket, new Vector<float>(minRayCoefficient), new Vector<float>(maxRayCoefficient));

        var intersectionResult = TryGetTheClosestIntersectionWithTheScenePacket(searchParameters);

        if (intersectionResult.All((result) => result == null))
        {
            TelemetryAdd(ref _traceRayTicks, start);
            return null;
        }

        TelemetryIncrement(ref _hitCount);

        var results = new List<TraceRayResult?>();

        for (int i = 0; i < intersectionResult.Count; i++)
        {
            var result = intersectionResult[i];
            if (result == null)
            {
                results.Add(null);
                continue;
            }
            var rayDirection = new Vector3(rayPacket.DirX[i], rayPacket.DirY[i], rayPacket.DirZ[i]);
            var resultColor = CalculateResultColor(rayDirection, iterationsLeft, result.Value);
            results.Add(new TraceRayResult(
                result.Value,
                resultColor
            ));
        }



        return results;

    }

    private List<IntersectionResult?> TryGetTheClosestIntersectionWithTheScenePacket(SearchParametersPacket parameters)
    {
        var start = TelemetryStart();

        var width = Vector<float>.Count;

        // The scalar version keeps one (object, t) pair. Here the two halves have to part ways:
        // the distances stay in a register, because every box test on the way down prunes
        // against them, while the objects cannot live in a Vector<T> at all and sit in a plain
        // array beside it. `localMaximum` is the packet's shrinking interval, one lane each.
        var localMaximum = parameters.MaxRayCoefficient;
        var hits = new IRenderObject?[width];

        if (_bvhRoot != null)
        {
            // Reused across every object in every leaf: the callee clears it before writing.
            var candidates = new IRenderObject?[width];

            var stack = RentTraversalStack();
            var top = 0;
            stack[top++] = _bvhRoot;
            while (top > 0)
            {
                var node = stack[--top];

                // The box test answers per lane and the lanes disagree, so the node is dropped
                // only once every one of them has rejected it - a single lane still reaching
                // the node drags the whole packet inside.
                var alive = node.Bounds.IntersectPacket(
                    parameters.Rays,
                    parameters.MinRayLengthCoefficient,
                    localMaximum
                );

                if (Vector.EqualsAll(alive, Vector<int>.Zero))
                {
                    continue;
                }

                if (node.ObjectIndices != null)
                {
                    foreach (var idx in node.ObjectIndices)
                    {
                        var obj = _sceneObjectArray![idx];

                        // Handing the object the interval found so far lets it prune its own
                        // acceleration structure against it, instead of enumerating every hit
                        // it has and letting us throw most of them away.
                        if (!obj.TryGetClosestIntersectionWithRaysPacket(
                                parameters.Rays,
                                parameters.MinRayLengthCoefficient,
                                localMaximum,
                                out var candidateLength,
                                candidates
                            ))
                        {
                            continue;
                        }

                        // The object was asked to prune against localMaximum, so a lane that
                        // came back with an object came back with something strictly closer,
                        // and a lane that missed returns the tMax it was handed - which is what
                        // makes the Min below a no-op there. The array cannot be updated that
                        // cheaply though: it has to follow the distances lane by lane, or a
                        // lane ends up holding one object's identity at another object's depth.
                        for (var lane = 0; lane < width; lane++)
                        {
                            if (candidates[lane] == null) continue;
                            hits[lane] = candidates[lane];
                        }

                        localMaximum = Vector.Min(localMaximum, candidateLength);
                    }
                }
                else
                {
                    if (node.Left != null) stack[top++] = node.Left;
                    if (node.Right != null) stack[top++] = node.Right;
                }
            }
        }

        TelemetryAdd(ref _intersectionTicks, start);

        // Material lookup is per surface point and stays scalar - there is one texture fetch
        // and one tangent basis per lane and nothing to share between them.
        var results = new List<IntersectionResult?>(width);
        for (var lane = 0; lane < width; lane++)
        {
            var hit = hits[lane];
            if (hit == null)
            {
                results.Add(null);
                continue;
            }

            var intersectionPoint = parameters.Rays.GetRay(lane).GetPointFromCoefficient(localMaximum[lane]);
            var materialData = hit.GetMaterialByIntersection(intersectionPoint);
            results.Add(new IntersectionResult(intersectionPoint, materialData));
        }

        return results;
    }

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

            var reflection = intersectionResult.MaterialData.Parameters.ReflectCoefficient;

            // A pure mirror has nothing else to contribute, and the shortcut saves it a round
            // of lighting it would immediately multiply by zero. The old test for this
            // compared a float against 1 with a tolerance of 1e-20, which is far below what a
            // float can even represent at that magnitude - the branch was unreachable.
            if (reflection >= 1)
            {
                return FindReflectLight(
                    intersectionResult.IntersectedPoint,
                    shadingNormal,
                    direction,
                    iterationsLeft
                );
            }

            var absorptionCoefficient = intersectionResult.MaterialData.Parameters.AbsorptionCoefficient;

            // What is left of the surface once its mirror part is taken out splits between
            // light that goes through it and light that scatters off it. That much was already
            // here; what was missing is that the split between going through and bouncing back
            // depends on the angle. Head on, glass is a window and reflects a few percent; at
            // a grazing angle it is very nearly a mirror. Weighting the two with a constant is
            // what made the glass in this scene read as tinted plastic - a plastic look is
            // precisely what a surface with no Fresnel term has.
            var transmission = 1 - absorptionCoefficient;

            var fresnel = transmission > 0
                ? SchlickReflectance(direction, geometricNormal, intersectionResult.MaterialData.Parameters.RefractiveCoefficient)
                : 0;

            // The three weights are a partition of the surface: they sum to 1 whatever the
            // angle, so no energy is invented and none goes missing. With transmission at 0
            // this collapses back to exactly the split that was here before.
            var reflectWeight = reflection + (1 - reflection) * transmission * fresnel;
            var refractWeight = (1 - reflection) * transmission * (1 - fresnel);
            var directWeight = (1 - reflection) * absorptionCoefficient;

            var reflectedLight = reflectWeight > 0
                ? FindReflectLight(
                    intersectionResult.IntersectedPoint,
                    shadingNormal,
                    direction,
                    iterationsLeft
                ) * reflectWeight
                : VecColor.Empty;

            var refractedLight = refractWeight > 0
                ? FindRefractedLight(
                    intersectionResult.MaterialData,
                    intersectionResult.IntersectedPoint,
                    Vector3.Normalize(direction),
                    iterationsLeft
                ) * refractWeight
                : VecColor.Empty;

            var (diffusedLight, primaryLight) = directWeight > 0
                ? FindDiffusedAndPrimaryLight(
                    intersectionResult.MaterialData,
                    intersectionResult.IntersectedPoint,
                    shadingNormal,
                    direction
                )
                : (VecColor.Empty, VecColor.Empty);

            // The ambient term used to be added here, flat, to every surface alike. It now
            // lives inside the diffuse result, where it can be modulated by the albedo and
            // scaled by how much of the sky the point can actually see.
            return reflectedLight + refractedLight + (diffusedLight + primaryLight) * directWeight;
        }
        finally
        {
            TelemetryAdd(ref _shadingTicks, start);
        }
    }

    // Schlick's approximation of the Fresnel equations: the fraction of light a dielectric
    // reflects rather than transmits, as a function of the angle it arrives at. The exact
    // equations need the full pair of polarisations; this is one power of five and is within a
    // percent of them everywhere outside metals.
    private static float SchlickReflectance(Vector3 direction, Vector3 normal, float refractiveIndex)
    {
        if (refractiveIndex <= 0) return 0;

        var cos = -Vector3.Dot(Vector3.Normalize(direction), normal);

        // The normal is the unflipped geometric one, so its sign is what says whether the ray
        // is entering the surface or leaving it. The reflectance at normal incidence works out
        // the same either way round - ((1-n)/(1+n))^2 and ((n-1)/(n+1))^2 are the same number -
        // so only the angle has to be made positive.
        cos = MathF.Abs(cos);

        var r0 = (1 - refractiveIndex) / (1 + refractiveIndex);
        r0 *= r0;

        // Written out rather than handed to pow. The exponent is the constant 5, and three
        // multiplications beat a general-purpose power function that has to go through a log
        // and an exp to get there.
        var grazing = 1 - cos;
        var grazingSquared = grazing * grazing;

        return r0 + (1 - r0) * grazingSquared * grazingSquared * grazing;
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
            refraction = 1f / refraction;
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

        var par = (MathF.Sqrt(radicand) - 1) * dotProduct;

        var vector3 = par * materialData.Normal;

        var refractiveDirection = rayDirection + vector3;

        var traceRayResult = TraceRay(new(intersectedPoint, refractiveDirection), iterationsLeft);

        var lenghtToIntersectPoint = traceRayResult != null
            ? (intersectedPoint - traceRayResult.Value.IntersectionResult.IntersectedPoint).Length()
            : 0;

        // Tinted glass filters what passes through it - each channel is multiplied by how much
        // of it the material lets by. Taking the per-channel minimum, which is what this used
        // to do, is not a filter: a red pane in front of something dark green handed back the
        // dark green untouched instead of stopping it.
        return VecColor.Modulate(
                   traceRayResult?.ResultColor ?? VecColor.FromColor(Color.SkyBlue),
                   materialData.Color
               )
               // Beer-Lambert. Math.Pow(Math.E, x) is the general power function talking itself
               // into computing exp(x * ln(e)) - a logarithm and a multiply to arrive at the
               // argument it was handed. MathF.Exp is the same value, directly.
               * MathF.Exp(-materialData.Parameters.AbsorptionCoefficient * lenghtToIntersectPoint);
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
                (intersectedPoint - rayTraceResult.Value.IntersectionResult.IntersectedPoint).Length();
            return rayTraceResult.Value.ResultColor * MathF.Exp(-0.01f * lenghtToIntersect);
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
            var stack = RentTraversalStack();
            var top = 0;
            stack[top++] = _bvhRoot;
            while (top > 0)
            {
                var node = stack[--top];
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
                    if (node.Left != null) stack[top++] = node.Left;
                    if (node.Right != null) stack[top++] = node.Right;
                }
            }
        }

        TelemetryAdd(ref _intersectionTicks, start);

        if (result == null)
        {
            return null;
        }

        // This was a `result?.Let(value => ...)`, and the lambda captured `parameters` - so the
        // compiler built a closure object and a delegate for it on every single ray, in the
        // function every ray goes through. The same three lines cost nothing written out.
        var (hitObject, rayLength) = result.Value;
        var intersectionPoint = parameters.Ray.GetPointFromCoefficient(rayLength);

        return new IntersectionResult(intersectionPoint, hitObject.GetMaterialByIntersection(intersectionPoint));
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

        var stack = RentTraversalStack();
        var top = 0;
        stack[top++] = _bvhRoot;
        while (top > 0)
        {
            var node = stack[--top];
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
                if (node.Left != null) stack[top++] = node.Left;
                if (node.Right != null) stack[top++] = node.Right;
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

            var visibility = GetLightVisibility(light, pointToObject);

            if (visibility <= 0)
            {
                continue;
            }

            // Everything the light contributes at this point: its colour and power, thinned by
            // the distance it travelled and by the fraction of the emitter the surface can see.
            var radiance = light.Color * (light.Intensity * light.GetAttenuation(pointToObject) * visibility);

            // Phong measures the highlight between the mirror direction of the light and the
            // viewer. Raising dot(N, L) to the exponent instead - which is what this did - is
            // not a highlight at all: it peaks wherever the surface faces the light rather than
            // where it mirrors it towards the camera, so it moved the specular lobe onto the
            // diffuse term and made it a second, viewer-independent copy of it.
            var mirrorDirection = 2 * cos * normalUnitVectorToPoint - unitDirection;
            var specularCos = Vector3.Dot(mirrorDirection, toViewer);

            if (specularCos > 0)
            {
                var exponent = materialData.Parameters.SpecularCoefficient;

                // A larger exponent makes the lobe narrower. Without a matching factor in
                // front, narrowing it also makes the highlight dimmer - the same peak value
                // spread over less of the hemisphere - so a polished surface came out duller
                // than a rough one. (n + 2) / 2pi is what the Phong lobe integrates to, so
                // the highlight now concentrates the same energy instead of losing it.
                var normalization = (exponent + 2) * (0.5f / MathF.PI);

                // Scaled by cos as well: a highlight is light arriving at the surface first
                // and bouncing second, so it cannot outlive the light reaching it at all.
                resultPrimary += radiance * (cos * normalization * MathF.Pow(specularCos, exponent));
            }

            resultDiffused += radiance * cos;
        }

        // The ambient term - and it is a term, not a light - stands in for everything that
        // would have reached this point after bouncing around the room. Scaling it by how much
        // of the hemisphere is open is what keeps it from lighting the inside of a crevice as
        // brightly as an open floor, which is the giveaway of a flat ambient.
        var ambient = GlobalLightningParameters.AmbientLight
                      * GetAmbientVisibility(pointToObject, normalUnitVectorToPoint);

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
        //
        // The highlight stays out of it: a specular reflection is light bouncing off the
        // surface without entering it, so it takes no colour from the material.
        return (VecColor.Modulate(resultDiffused + ambient, materialData.Color), resultPrimary);
    }

    // One stream per thread, so the sampling below costs no synchronisation. Seeding from the
    // thread id rather than from the clock keeps a given thread's sequence the same from one
    // run to the next, which makes a difference between two renders something to look at
    // rather than something to explain away.
    [ThreadStatic] private static Random? _random;

    private static Random Rng => _random ??= new Random(Environment.CurrentManagedThreadId * 9781 + 1);

    // Rejection sampling: draw in the cube until the point lands inside the sphere. Roughly
    // half the draws are kept, which is cheaper than the trigonometry the direct construction
    // needs, and the result is uniform where scaling a cube point would bunch at the corners.
    private static Vector3 NextInUnitSphere()
    {
        var rng = Rng;

        while (true)
        {
            var candidate = new Vector3(
                (float)rng.NextDouble() * 2f - 1f,
                (float)rng.NextDouble() * 2f - 1f,
                (float)rng.NextDouble() * 2f - 1f
            );

            if (candidate.LengthSquared() <= 1f)
            {
                return candidate;
            }
        }
    }

    // What fraction of the light this point can see. A single ray can only come back with 0 or
    // 1, and that step is the hard shadow edge; several rays spread across the emitter come
    // back with a fraction, and the width of the band where that fraction is neither 0 nor 1
    // grows with the distance to the blocker - which is what a penumbra is.
    private float GetLightVisibility(Light light, Vector3 point)
    {
        var samples = light.Radius > 0 ? Math.Max(1, GlobalLightningParameters.ShadowSamples) : 1;

        if (samples == 1)
        {
            var search = light.GetSearchParametersForEclipsingObjects(point);

            return IsOccluded(search.Ray, search.MinRayLengthCoefficient, search.MaxRayCoefficient)
                ? 0f
                : 1f;
        }

        var reached = 0;

        for (var i = 0; i < samples; i++)
        {
            var search = light.GetSearchParametersForEclipsingObjects(point, NextInUnitSphere());

            if (!IsOccluded(search.Ray, search.MinRayLengthCoefficient, search.MaxRayCoefficient))
            {
                reached++;
            }
        }

        return reached / (float)samples;
    }

    // Ambient occlusion: how much of the hemisphere above the surface is open, sampled by
    // firing short rays into it and counting how many escape. Adding the normal to a point in
    // the unit sphere gives a cosine-weighted direction, which is the distribution the ambient
    // integral is over anyway, so no weight has to be applied afterwards.
    private float GetAmbientVisibility(Vector3 point, Vector3 normal)
    {
        var samples = GlobalLightningParameters.AmbientOcclusionSamples;

        if (samples <= 0)
        {
            return 1f;
        }

        var radius = GlobalLightningParameters.AmbientOcclusionRadius;
        var open = 0;

        for (var i = 0; i < samples; i++)
        {
            var direction = normal + NextInUnitSphere();

            // The draw landed antipodal to the normal and the two cancelled. Rare, and the
            // normal itself is the limit of the distribution there.
            if (direction.LengthSquared() < 1e-8f)
            {
                direction = normal;
            }

            // The direction carries the radius as its length, so a tMax of 1 is exactly
            // `radius` world units: anything further away is not what is shading this point.
            if (!IsOccluded(new Ray(point, Vector3.Normalize(direction) * radius), 0.001f, 1f))
            {
                open++;
            }
        }

        return open / (float)samples;
    }
}
