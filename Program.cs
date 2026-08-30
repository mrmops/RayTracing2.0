using Assimp;
using RayTracing2._0.SceneObjects;
using RayTracing2._0.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RayTracing2._0;

static class Program
{
    // Colour of the UV wireframe, as packed ARGB. Opaque magenta reads well on any background.
    private const int UvEdgeColor = unchecked((int)0xFFFF00FF);

    // Fallback canvas size used when a mesh has no diffuse texture to take the size from.
    private const int UvFallbackSize = 2048;

    /// <summary>
    /// The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        // If started with --bench, run Benchmarker and exit
        if (args != null && args.Length > 0 && args[0] == "--bench")
        {
            AllocConsole();
            Console.WriteLine("Running benchmarks...");
            // default frame size and tile sizes
            var frameSize = new System.Drawing.Size(800, 600);
            var tileSizes = new int[] { 8, 16, 32 };
            // quick depth sweep: 1,2,4
            var rayDepths = new int[] { 1, 2, 4 };
            Benchmarker.RunAsync(frameSize, tileSizes, rayDepths, iterations: 3).GetAwaiter().GetResult();
            Console.WriteLine("Benchmarks completed.");
            return;
        }

        // If started with --textureTest, dump the UV layout of the bundled models and exit
        if (args != null && args.Length > 0 && args[0] == "--textureTest")
        {
            AllocConsole();

            var modelDir = Path.Combine(AppContext.BaseDirectory, "3dobj", "friren");
            if (!Directory.Exists(modelDir))
            {
                Console.WriteLine($"Model directory not found: {modelDir}");
                return;
            }

            var files = new List<string>();
            files.AddRange(Directory.EnumerateFiles(modelDir, "*.glb"));
            files.AddRange(Directory.EnumerateFiles(modelDir, "*.gltf"));

            foreach (var file in files)
            {
                ExportUvLayout(file);
            }

            if (!Console.IsInputRedirected)
            {
                Console.WriteLine("Done. Press any key to exit.");
                Console.ReadKey();
            }
            return;
        }

        // var scene = new Scene();
        // var frameSize = new Size(7680, 4320);
        // var fragmentsCount = 10;
        // var result = await scene.GetFrame(frameSize, fragmentsCount);
        // var canvas = new Bitmap(frameSize.Width, frameSize.Height);
        // var columnsPerFragment = canvas.Width / fragmentsCount + 1;
        // foreach (var imageFragment in result)
        // {
        //     var colors = imageFragment.Colors;
        //     var fragmentShift = imageFragment.FragmentIndex * columnsPerFragment;
        //     for (var x = 0; x < colors.GetLength(0); x++)
        //     {
        //         var dx = x + fragmentShift;
        //         if(dx >= canvas.Width)
        //             break;
        //         for (var y = 0; y < colors.GetLength(1); y++)
        //         {
        //
        //             canvas.SetPixel(dx, y, colors[x, y]);
        //         }
        //     }
        // }
        // canvas.Save("8k.png", ImageFormat.Png);
        AllocConsole();
        Application.EnableVisualStyles();
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Form1());

        /*
        var scene = new Scene();
        var stopWatch = new Stopwatch();
        var newCanvasSize = new Size(600, 600);
        var sum = 0L;
        var fragmentsCount = 7;
        var count = 10;
        for (int i = 0; i < count; i++)
        {
            stopWatch.Reset();
            stopWatch.Start();
            var result = await scene.GetFrame(newCanvasSize, fragmentsCount);
            //UpdateFrame();
            // var canvas = new Bitmap(newCanvasSize.Width, newCanvasSize.Height);
            // var fragments = task.Result;
            // var columnsPerFragment = canvas.Width / fragmentsCount + 1;
            // foreach (var imageFragment in fragments)
            // {
            //     var colors = imageFragment.Colors;
            //     var fragmentShift = imageFragment.FragmentIndex * columnsPerFragment;
            //     for (var x = 0; x < colors.GetLength(0); x++)
            //     {
            //         var dx = x + fragmentShift;
            //         if (dx >= canvas.Width)
            //             break;
            //         for (var y = 0; y < colors.GetLength(1); y++)
            //         {
            //             canvas.SetPixel(dx, y, colors[x, y]);
            //         }
            //     }
            // }

            stopWatch.Stop();
            var stopWatchElapsedMilliseconds = stopWatch.ElapsedMilliseconds;
            sum += stopWatchElapsedMilliseconds;
            Console.Write($"{sum}     ");
            Console.WriteLine(stopWatchElapsedMilliseconds);

        }

        Console.Write($"{sum * 1d / count}");
        Console.ReadKey();*/
    }

    // Renders the model's UV layout: triangle edges in texture space, everything else transparent.
    // Meshes sharing a texture share its atlas, so they are drawn onto one image, saved next to
    // the texture as <textureName>_uv.png at the texture's own resolution.
    private static void ExportUvLayout(string modelPath)
    {
        var ctx = new AssimpContext();
        var post = PostProcessSteps.Triangulate | PostProcessSteps.JoinIdenticalVertices;
        var scene = ctx.ImportFile(modelPath, post);
        var dir = Path.GetDirectoryName(modelPath) ?? string.Empty;

        var meshesByTexture = new Dictionary<string, List<Assimp.Mesh>>();
        foreach (var mesh in scene.Meshes)
        {
            if (!mesh.HasTextureCoords(0))
            {
                Console.WriteLine($"Mesh '{mesh.Name}' has no UV channel, skipped.");
                continue;
            }

            var material = scene.Materials[mesh.MaterialIndex];
            var texture = ModelImporter.ResolveTexture(material, dir, TextureType.Diffuse, TextureType.BaseColor);

            if (!meshesByTexture.TryGetValue(texture, out var group))
            {
                meshesByTexture[texture] = group = new List<Assimp.Mesh>();
            }
            group.Add(mesh);
        }

        foreach (var (texture, meshes) in meshesByTexture)
        {
            var hasTexture = !string.IsNullOrEmpty(texture) && File.Exists(texture);

            int width = UvFallbackSize;
            int height = UvFallbackSize;
            if (hasTexture)
            {
                // Only the dimensions are needed - the atlas itself is never drawn.
                using var source = System.Drawing.Image.FromFile(texture);
                width = source.Width;
                height = source.Height;
            }

            var pixels = new int[width * height]; // zeroed, i.e. fully transparent
            var triangles = 0;

            foreach (var mesh in meshes)
            {
                var uvChannel = mesh.TextureCoordinateChannels[0];

                foreach (var face in mesh.Faces)
                {
                    if (face.IndexCount < 3) continue;

                    for (var i = 0; i < 3; i++)
                    {
                        var from = uvChannel[face.Indices[i]];
                        var to = uvChannel[face.Indices[(i + 1) % 3]];

                        DrawLine(
                            pixels, width, height,
                            ToPixelX(from.X, width), ToPixelY(from.Y, height),
                            ToPixelX(to.X, width), ToPixelY(to.Y, height)
                        );
                    }
                    triangles++;
                }
            }

            var name = hasTexture ? Path.GetFileNameWithoutExtension(texture) : meshes[0].Name;
            var outputPath = Path.Combine(hasTexture ? Path.GetDirectoryName(texture)! : dir, $"{name}_uv.png");

            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var locked = bitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb
            );
            Marshal.Copy(pixels, 0, locked.Scan0, pixels.Length);
            bitmap.UnlockBits(locked);
            bitmap.Save(outputPath, ImageFormat.Png);

            Console.WriteLine($"{meshes.Count} mesh(es), {triangles} triangles -> {width}x{height} {outputPath}");
        }
    }

    // Clamping keeps out-of-atlas coordinates from producing runaway line spans.
    private static int ToPixelX(float u, int width) => (int)(Math.Clamp(u, 0f, 1f) * (width - 1));

    // Assimp's glTF2 importer flips V on import ("OGL to DX"), so what arrives here grows
    // upwards from the bottom of the atlas. Undo that to land back on the texture's own rows.
    private static int ToPixelY(float v, int height) => (int)((1f - Math.Clamp(v, 0f, 1f)) * (height - 1));

    // Bresenham straight into the pixel buffer - GDI+ DrawLine per edge would mean
    // millions of calls for a mesh this dense.
    private static void DrawLine(int[] pixels, int width, int height, int x0, int y0, int x1, int y1)
    {
        var dx = Math.Abs(x1 - x0);
        var dy = -Math.Abs(y1 - y0);
        var stepX = x0 < x1 ? 1 : -1;
        var stepY = y0 < y1 ? 1 : -1;
        var error = dx + dy;

        while (true)
        {
            if ((uint)x0 < (uint)width && (uint)y0 < (uint)height)
            {
                pixels[y0 * width + x0] = UvEdgeColor;
            }

            if (x0 == x1 && y0 == y1) break;

            var doubleError = 2 * error;
            if (doubleError >= dy)
            {
                error += dy;
                x0 += stepX;
            }
            if (doubleError <= dx)
            {
                error += dx;
                y0 += stepY;
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AllocConsole();
}
